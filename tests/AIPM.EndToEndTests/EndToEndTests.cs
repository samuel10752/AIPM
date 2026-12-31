using System.Net;
using System.Text;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Gateway;
using AIPM.Infrastructure.Data;
using AIPM.Infrastructure.Repositories;
using AIPM.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AIPM.EndToEndTests;

/// <summary>
/// Cenário E2E: SQLite real + gateway real + adapters stub.
/// Gama (principal) → 429 → SixtySix → SixtySix fora → terceiro → recuperação.
/// </summary>
/// <summary>Adaptador de teste: responde com a fila configurada.</summary>
internal sealed class StubAdapter : IProviderAdapter
{
    public Queue<ProviderResponse> Responses { get; } = new();

    public ProviderProtocol Protocol => ProviderProtocol.OpenAiChatCompletions;
    public AdapterCapabilities Capabilities => new(true, true, true, false, 128_000);

    public bool ValidateEndpoint(string baseUrl, out string error)
    {
        error = string.Empty;
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    }

    public Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
        => Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new ProviderResponse(200, "{}", new Dictionary<string, string>(), null, null));

    public Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(new[] { "modelo-teste" });

    public Task<ProviderResponse> SendAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct = default)
        => Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new ProviderResponse(200, "{}", new Dictionary<string, string>(), null, null));

    public Task SendStreamingAsync(Provider provider, string apiKey, string requestBody, Func<string, CancellationToken, Task> onFrame, CancellationToken ct = default)
        => Task.CompletedTask;
}

public class EndToEndTests : IAsyncLifetime
{
    private string _dbPath = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private StubAdapter _stub = null!;
    private AIPM.Infrastructure.Data.AipmDbContext _db = null!;
    // O mesmo que o app faz: cada operação dos repositórios abre o seu contexto.
    private IDbContextFactory<AipmDbContext> _factory = null!;

    public async Task InitializeAsync()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"aipm-e2e-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options;
        _db = new AipmDbContext(options);
        await _db.Database.MigrateAsync();
        _factory = new PooledDbContextFactory<AipmDbContext>(options);

        _stub = new StubAdapter();
        _app = GatewayApp.Create(services =>
        {
            services.AddSingleton<IProviderRepository>(new EfProviderRepository(_factory));
            services.AddSingleton<ICredentialRepository>(new EfCredentialRepository(_factory, new DpapiCredentialProtector()));
            services.AddSingleton<IHealthTracker>(new EfHealthTracker(_factory));
            services.AddSingleton<IRequestLogRepository>(new EfRequestLogRepository(_factory));
            services.AddSingleton<ISettingsStore>(new EfSettingsStore(_factory));
            services.AddSingleton<IReadOnlyDictionary<ProviderProtocol, IProviderAdapter>>(
                new Dictionary<ProviderProtocol, IProviderAdapter> { [ProviderProtocol.OpenAiChatCompletions] = _stub });
        });
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _db.Dispose();
        // Sem devolver as conexões SQLite ao pool o arquivo continua travado e o
        // Delete falha calado — foi assim que sobraram 26 `aipm-e2e-*.db` no Temp.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private async Task<string> LocalKeyAsync() =>
        await _app.Services.GetRequiredService<GatewayKeyProvider>().GetOrCreateAsync();

    private async Task<Provider> AddProviderAsync(string name, int priority, string key)
    {
        var provider = new Provider
        {
            Name = name,
            BaseUrl = "https://api.exemplo.com/v1",
            Protocol = ProviderProtocol.OpenAiChatCompletions,
            Priority = priority,
            PrimaryModel = "modelo-teste",
            MaxRetries = 0, // sem retry: 500 cai direto para o próximo provedor
            CooldownSeconds = 0, // sem cooldown: o 429 não pula o provedor no próximo passo
        };
        _db.Providers.Add(provider);
        await _db.SaveChangesAsync();
        await new EfCredentialRepository(_factory, new DpapiCredentialProtector()).SetKeyAsync(provider.Id, key);
        return provider;
    }

    private static HttpRequestMessage Post(string path, string body, string key)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        return req;
    }

    [Fact]
    public async Task Fluxo_completo_failover_e_recuperacao()
    {
        var ghost = await AddProviderAsync("Provedor Gama", 1, "sk-gama");
        var sixty = await AddProviderAsync("SixtySix", 2, "sk-sixty");
        var third = await AddProviderAsync("Terceiro", 3, "sk-third");
        var key = await LocalKeyAsync();

        // 1) Gama responde 200.
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":"ghost"}""", new Dictionary<string, string>(), 1, 1));
        var r1 = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));
        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal("""{"ok":"ghost"}""", await r1.Content.ReadAsStringAsync());

        // 2) Gama dá 429 → cai para SixtySix.
        _stub.Responses.Enqueue(new ProviderResponse(429, "rate", new Dictionary<string, string> { ["Retry-After"] = "0" }, null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":"sixty"}""", new Dictionary<string, string>(), 1, 1));
        var r2 = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        Assert.Equal("""{"ok":"sixty"}""", await r2.Content.ReadAsStringAsync());

        // 3) Gama e SixtySix fora (500) → terceiro responde.
        _stub.Responses.Enqueue(new ProviderResponse(500, "down", new Dictionary<string, string>(), null, null));
        _stub.Responses.Enqueue(new ProviderResponse(500, "down", new Dictionary<string, string>(), null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":"third"}""", new Dictionary<string, string>(), 1, 1));
        var r3 = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));
        Assert.Equal(HttpStatusCode.OK, r3.StatusCode);
        Assert.Equal("""{"ok":"third"}""", await r3.Content.ReadAsStringAsync());

        // 4) Histórico registrado (6 tentativas: 1 + 2 do 429 + 3 do failover 500).
        var logs = await new EfRequestLogRepository(_factory).GetRecentAsync(10);
        Assert.Equal(6, logs.Count);
        Assert.Equal(3, logs.Select(l => l.ProviderId).Distinct().Count());

        // 5) Chaves protegidas: blob bruto não contém o texto puro.
        var row = await _db.ProviderCredentials.FirstAsync(c => c.ProviderId == ghost.Id);
        Assert.DoesNotContain("sk-gama", Encoding.UTF8.GetString(row.EncryptedKey));
    }

    [Fact]
    public async Task Reiniciar_preserva_provedores_e_chave_local()
    {
        var provider = await AddProviderAsync("Provedor Gama", 1, "sk-gama");
        var keyBefore = await LocalKeyAsync();

        // Simula reinício: nova instância do gateway sobre o mesmo banco.
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = GatewayApp.Create(services =>
        {
            services.AddSingleton<IProviderRepository>(new EfProviderRepository(_factory));
            services.AddSingleton<ICredentialRepository>(new EfCredentialRepository(_factory, new DpapiCredentialProtector()));
            services.AddSingleton<IHealthTracker>(new EfHealthTracker(_factory));
            services.AddSingleton<IRequestLogRepository>(new EfRequestLogRepository(_factory));
            services.AddSingleton<ISettingsStore>(new EfSettingsStore(_factory));
            services.AddSingleton<IReadOnlyDictionary<ProviderProtocol, IProviderAdapter>>(
                new Dictionary<ProviderProtocol, IProviderAdapter> { [ProviderProtocol.OpenAiChatCompletions] = _stub });
        });
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };

        var keyAfter = await LocalKeyAsync();
        Assert.Equal(keyBefore, keyAfter);
        var providers = await new EfProviderRepository(_factory).GetAllAsync();
        Assert.Single(providers);
        Assert.Equal(provider.Id, providers[0].Id);
    }
}
