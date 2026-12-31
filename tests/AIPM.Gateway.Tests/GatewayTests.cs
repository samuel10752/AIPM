using System.Net;
using System.Text;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Gateway;
using AIPM.ProviderAdapters;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AIPM.Gateway.Tests;

/// <summary>Repositório de provedores em memória.</summary>
internal sealed class InMemoryProviderRepository : IProviderRepository
{
    public List<Provider> Providers { get; } = new();
    public List<ProviderModel> Models { get; } = new();

    public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Providers);
    public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult(Providers.FirstOrDefault(p => p.Id == id));
    public Task<Provider> AddAsync(Provider provider) { Providers.Add(provider); return Task.FromResult(provider); }
    public Task UpdateAsync(Provider provider) => Task.CompletedTask;
    public Task DeleteAsync(Guid id) => Task.CompletedTask;
    public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId) =>
        Task.FromResult<IReadOnlyList<ProviderModel>>(Models.Where(m => m.ProviderId == providerId).ToList());
    public Task AddModelAsync(ProviderModel model) { Models.Add(model); return Task.CompletedTask; }
    public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;
    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds)
    {
        Models.RemoveAll(m => m.ProviderId == providerId);
        foreach (var id in modelIds) Models.Add(new ProviderModel { ProviderId = providerId, ModelId = id, IsEnabled = true });
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryCredentialRepository : ICredentialRepository
{
    public Dictionary<Guid, string> Keys { get; } = new();
    public Task<string?> GetKeyAsync(Guid providerId) => Task.FromResult(Keys.GetValueOrDefault(providerId));
    public Task SetKeyAsync(Guid providerId, string plainTextKey) { Keys[providerId] = plainTextKey; return Task.CompletedTask; }
    public Task DeleteAsync(Guid providerId) { Keys.Remove(providerId); return Task.CompletedTask; }
}

internal sealed class InMemoryHealthTracker : IHealthTracker
{
    public Dictionary<Guid, ProviderHealth> Health { get; } = new();
    private ProviderHealth Get(Guid id) => Health.TryGetValue(id, out var h) ? h : Health[id] = new ProviderHealth { ProviderId = id };

    public Task<ProviderHealth> GetAsync(Guid providerId) => Task.FromResult(Get(providerId));
    public Task RecordSuccessAsync(Guid providerId, long durationMs)
    {
        var h = Get(providerId);
        h.IsAvailable = true; h.ConsecutiveFailures = 0; h.LastSuccessAt = DateTimeOffset.UtcNow;
        h.TotalRequests++; h.AverageLatencyMs = h.AverageLatencyMs is null ? durationMs : (h.AverageLatencyMs + durationMs) / 2;
        return Task.CompletedTask;
    }
    public Task RecordFailureAsync(Guid providerId, long durationMs, int? httpStatus)
    {
        var h = Get(providerId);
        h.IsAvailable = false; h.ConsecutiveFailures++; h.LastFailureAt = DateTimeOffset.UtcNow;
        h.TotalRequests++; h.TotalFailures++;
        return Task.CompletedTask;
    }
    public Task<bool> IsAvailableAsync(Guid providerId) => Task.FromResult(Get(providerId).IsAvailable);
    public Task SetCooldownAsync(Guid providerId, DateTimeOffset until) { Get(providerId).CooldownUntil = until; return Task.CompletedTask; }
}

internal sealed class InMemoryLogRepository : IRequestLogRepository
{
    public List<RequestLog> Logs { get; } = new();
    public Task AddAsync(RequestLog log) { Logs.Add(log); return Task.CompletedTask; }
    public Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100) => Task.FromResult<IReadOnlyList<RequestLog>>(Logs.Take(take).ToList());
    public Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100) =>
        Task.FromResult<IReadOnlyList<RequestLog>>(Logs.Where(l => l.ProviderId == providerId).Take(take).ToList());
    public Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to) => Task.FromResult<UsageStatistic?>(null);
}

internal sealed class InMemorySettingsStore : ISettingsStore
{
    public Dictionary<string, string> Values { get; } = new();
    public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
    public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
    public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
}

/// <summary>Adaptador de teste: responde com a fila configurada e grava as chamadas.</summary>
internal sealed class StubAdapter : IProviderAdapter
{
    public Queue<ProviderResponse> Responses { get; } = new();
    public List<(Provider Provider, string Key, string Body)> Calls { get; } = new();
    public List<string> StreamChunks { get; } = new();

    /// <summary>Status a devolver em cada chamada de streaming (vazio = responde ok).</summary>
    public Queue<int> StreamingStatuses { get; } = new();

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
    {
        Calls.Add((provider, apiKey, requestBody));
        return Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new ProviderResponse(200, "{}", new Dictionary<string, string>(), null, null));
    }

    public async Task SendStreamingAsync(Provider provider, string apiKey, string requestBody, Func<string, CancellationToken, Task> onFrame, CancellationToken ct = default)
    {
        Calls.Add((provider, apiKey, requestBody));
        if (StreamingStatuses.Count > 0)
        {
            var status = StreamingStatuses.Dequeue();
            if (status >= 400) throw new ProviderStreamException(status, """{"error":{"message":"model not found"}}""");
        }
        foreach (var chunk in StreamChunks) await onFrame(chunk, ct);
    }
}

public class GatewayTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private InMemoryProviderRepository _providers = null!;
    private InMemoryCredentialRepository _credentials = null!;
    private InMemoryHealthTracker _health = null!;
    private InMemoryLogRepository _logs = null!;
    private InMemorySettingsStore _settings = null!;
    private StubAdapter _stub = null!;

    public async Task InitializeAsync()
    {
        _providers = new InMemoryProviderRepository();
        _credentials = new InMemoryCredentialRepository();
        _health = new InMemoryHealthTracker();
        _logs = new InMemoryLogRepository();
        _settings = new InMemorySettingsStore();
        _stub = new StubAdapter();

        _app = GatewayApp.Create(services =>
        {
            services.AddSingleton<IProviderRepository>(_providers);
            services.AddSingleton<ICredentialRepository>(_credentials);
            services.AddSingleton<IHealthTracker>(_health);
            services.AddSingleton<IRequestLogRepository>(_logs);
            services.AddSingleton<ISettingsStore>(_settings);
            services.AddSingleton<IReadOnlyDictionary<ProviderProtocol, IProviderAdapter>>(
                new Dictionary<ProviderProtocol, IProviderAdapter> { [ProviderProtocol.OpenAiChatCompletions] = _stub });
        });
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
        // Gera a chave local uma vez (o /health pula o middleware de auth).
        await _app.Services.GetRequiredService<GatewayKeyProvider>().GetOrCreateAsync();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private async Task<string> LocalKeyAsync() =>
        await _settings.GetAsync(GatewayKeyProvider.SettingKey) ?? throw new InvalidOperationException("chave não gerada");

    private static Provider MakeProvider(string name, int priority, string baseUrl = "https://api.exemplo.com/v1") =>
        new() { Name = name, BaseUrl = baseUrl, Protocol = ProviderProtocol.OpenAiChatCompletions, Priority = priority, PrimaryModel = "modelo-teste" };

    private static HttpRequestMessage Post(string path, string body, string? auth = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (auth is not null) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", auth);
        return req;
    }

    [Fact]
    public async Task Health_nao_exige_auth()
    {
        var response = await _http.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Sem_chave_retorna_401()
    {
        var response = await _http.SendAsync(Post("/v1/chat/completions", "{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Chave_errada_retorna_401()
    {
        await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", "{}", "errada"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Chave_certa_repassa_resposta_e_registra_log()
    {
        var provider = MakeProvider("Provedor Gama", 1);
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-gama";
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"id":"chatcmpl-1"}""", new Dictionary<string, string>(), 10, 5));
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste","messages":[]}""", key));
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"id":"chatcmpl-1"}""", body);
        Assert.Single(_logs.Logs);
        Assert.True(_logs.Logs[0].Success);
    }

    [Fact]
    public async Task Failover_429_vai_para_o_segundo_provedor()
    {
        var first = MakeProvider("Provedor Gama", 1);
        var second = MakeProvider("SixtySix", 2);
        _providers.Providers.Add(first);
        _providers.Providers.Add(second);
        _credentials.Keys[first.Id] = "sk-1";
        _credentials.Keys[second.Id] = "sk-2";
        _stub.Responses.Enqueue(new ProviderResponse(429, "rate", new Dictionary<string, string> { ["Retry-After"] = "0" }, null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":true}""", new Dictionary<string, string>(), 1, 1));
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"ok":true}""", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, _stub.Calls.Count);
        Assert.Equal(second.Id, _stub.Calls[1].Provider.Id);
    }

    [Fact]
    public async Task Modo_manual_com_troca_automatica_cai_para_a_reserva()
    {
        // O caso do usuário: modo manual (provedor ativo escolhido) e o ativo estoura
        // o limite — a sessão tem de continuar no próximo, sem ele fazer nada.
        var ativo = MakeProvider("Ativo", 1);
        var reserva = MakeProvider("Reserva", 2, "https://api.reserva.com/v1");
        _providers.Providers.Add(ativo);
        _providers.Providers.Add(reserva);
        _credentials.Keys[ativo.Id] = "sk-ativo";
        _credentials.Keys[reserva.Id] = "sk-reserva";
        _settings.Values["routing:mode"] = "Manual";
        _settings.Values["routing:primaryProviderId"] = ativo.Id.ToString();

        _stub.Responses.Enqueue(new ProviderResponse(429, "limite", new Dictionary<string, string> { ["Retry-After"] = "30" }, null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":true}""", new Dictionary<string, string>(), 1, 1));

        var key = await LocalKeyAsync();
        var started = DateTimeOffset.UtcNow;
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(reserva.Id, _stub.Calls[1].Provider.Id);
        // Retry-After de 30 s: trocar tem de ser imediato, não esperar.
        Assert.True((DateTimeOffset.UtcNow - started).TotalSeconds < 5);
        Assert.Contains(_logs.Logs, l => l.ProviderName == "Ativo" && l.FallbackReason == "rate-limited");
    }

    [Fact]
    public async Task Troca_automatica_desligada_nao_usa_a_reserva()
    {
        var ativo = MakeProvider("Ativo", 1);
        var reserva = MakeProvider("Reserva", 2, "https://api.reserva.com/v1");
        _providers.Providers.Add(ativo);
        _providers.Providers.Add(reserva);
        _credentials.Keys[ativo.Id] = "sk-ativo";
        _credentials.Keys[reserva.Id] = "sk-reserva";
        _settings.Values["routing:mode"] = "Manual";
        _settings.Values["routing:primaryProviderId"] = ativo.Id.ToString();
        _settings.Values["routing:autoFailover"] = "false";

        _stub.Responses.Enqueue(new ProviderResponse(429, "limite", new Dictionary<string, string> { ["Retry-After"] = "0" }, null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":true}""", new Dictionary<string, string>(), 1, 1));

        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Single(_stub.Calls);
    }

    [Fact]
    public async Task Streaming_entrega_chunks_ao_cliente()
    {
        var provider = MakeProvider("Provedor Gama", 1);
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-gama";
        _stub.StreamChunks.AddRange(new[] { "data: {\"delta\":\"ola\"}\n\n", "data: {\"delta\":\" mundo\"}\n\n" });
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste","stream":true}""", key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("data: {\"delta\":\"ola\"}", body);
        Assert.Contains("data: {\"delta\":\" mundo\"}", body);
    }

    /// <summary>
    /// O caso que o usuário viu: trocou a API ativa para a Beta no app, o VS Code
    /// continuou pedindo <c>claude-opus-5-6</c> e o provedor respondeu 404 — a sessão
    /// morria sem tentar nada. Agora o gateway repete com o modelo do cadastro do
    /// provedor, que é o nome que ele conhece.
    /// </summary>
    [Fact]
    public async Task Streaming_repete_com_o_modelo_do_provedor_quando_o_cliente_pede_modelo_inexistente()
    {
        var provider = MakeProvider("Provedor Beta", 1);
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-nex";
        _stub.StreamingStatuses.Enqueue(404); // "esse modelo não existe aqui"
        _stub.StreamChunks.AddRange(new[] { "data: {\"delta\":\"ola\"}\n\n" });

        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(
            Post("/v1/messages", """{"model":"claude-opus-5-6","stream":true}""", key));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _stub.Calls.Count);
        // 1ª tentativa: o nome que o cliente pediu. 2ª: o modelo do cadastro (modelo-teste).
        Assert.Contains("claude-opus-5-6", _stub.Calls[0].Body);
        Assert.Contains("modelo-teste", _stub.Calls[1].Body);
        Assert.DoesNotContain("claude-opus-5-6", _stub.Calls[1].Body);
        Assert.Contains(_logs.Logs, l => l.FallbackReason == "modelo-trocado");
    }

    [Fact]
    public async Task Streaming_sem_modelo_substituto_desiste_do_provedor_e_nao_inventa_modelo()
    {
        var provider = MakeProvider("Provedor Gama", 1);
        provider.PrimaryModel = string.Empty; // cadastro sem modelo: nada a substituir
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-gama";
        _stub.StreamingStatuses.Enqueue(404);

        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(
            Post("/v1/messages", """{"model":"claude-opus-5-6","stream":true}""", key));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Single(_stub.Calls);
        Assert.Contains(_logs.Logs, l => l.FallbackReason == "modelo-indisponivel");
    }

    /// <summary>
    /// O caminho sem stream traduzia o corpo sempre com o modelo do cliente: a "troca"
    /// só existia no log e o provedor recebia de novo o nome que ele não conhece.
    /// </summary>
    [Fact]
    public async Task Sem_stream_repete_com_o_modelo_do_provedor_e_leva_isso_no_corpo()
    {
        var provider = MakeProvider("Provedor Beta", 1);
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-nex";
        _stub.Responses.Enqueue(new ProviderResponse(404, "model not found", new Dictionary<string, string>(), null, null));
        _stub.Responses.Enqueue(new ProviderResponse(200, """{"ok":true}""", new Dictionary<string, string>(), 1, 1));

        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(
            Post("/v1/chat/completions", """{"model":"claude-opus-5-6","messages":[]}""", key));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, _stub.Calls.Count);
        Assert.Contains("claude-opus-5-6", _stub.Calls[0].Body);
        Assert.Contains("modelo-teste", _stub.Calls[1].Body);
        Assert.DoesNotContain("claude-opus-5-6", _stub.Calls[1].Body);
    }

    [Fact]
    public async Task Cliente_anthropic_com_provedor_openai_traduz_ida_e_volta()
    {
        var provider = MakeProvider("Provedor Gama", 1);
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-gama";
        _stub.Responses.Enqueue(new ProviderResponse(200,
            """{"id":"chatcmpl-1","model":"modelo-teste","choices":[{"message":{"role":"assistant","content":"Olá!"},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":3}}""",
            new Dictionary<string, string>(), 7, 3));

        var key = await LocalKeyAsync();
        var anthropicBody = """
            {"model":"claude-sonnet-5-5","max_tokens":64,
             "system":[{"type":"text","text":"Seja breve."}],
             "messages":[{"role":"user","content":[{"type":"text","text":"Oi"}]}]}
            """;

        var response = await _http.SendAsync(Post("/v1/messages", anthropicBody, key));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // Ida: o provedor recebeu um corpo no formato dele (mensagens com string).
        var sent = JsonDocument.Parse(_stub.Calls[0].Body).RootElement;
        Assert.True(sent.TryGetProperty("messages", out var messages));
        Assert.Equal("Oi", messages[0].GetProperty("content").GetString());
        Assert.True(sent.TryGetProperty("max_tokens", out _));

        // Volta: o cliente recebeu uma mensagem Anthropic, não um chat.completion.
        var returned = JsonDocument.Parse(body).RootElement;
        Assert.Equal("message", returned.GetProperty("type").GetString());
        Assert.Equal("Olá!", returned.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Equal("end_turn", returned.GetProperty("stop_reason").GetString());

        // O consumo tem de vir preenchido: o provedor OpenAI usa prompt_tokens /
        // completion_tokens e o cliente Anthropic espera input_tokens / output_tokens.
        var usage = returned.GetProperty("usage");
        Assert.Equal(7, usage.GetProperty("input_tokens").GetInt32());
        Assert.Equal(3, usage.GetProperty("output_tokens").GetInt32());
    }

    [Fact]
    public async Task Count_tokens_responde_no_formato_anthropic()
    {
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/messages/count_tokens", """{"messages":[{"role":"user","content":"oi"}]}""", key));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("input_tokens").GetInt32() > 0);
    }

    [Fact]
    public async Task Models_agrega_modelos_dos_provedores()
    {
        var provider = MakeProvider("Provedor Gama", 1);
        _providers.Providers.Add(provider);
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/v1/models")
        {
            Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key) },
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("modelo-teste", doc.RootElement.GetProperty("data")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Provedor_com_url_invalida_e_pulado()
    {
        var provider = MakeProvider("Quebrado", 1, "ftp://api.exemplo.com");
        _providers.Providers.Add(provider);
        var key = await LocalKeyAsync();
        var response = await _http.SendAsync(Post("/v1/chat/completions", """{"model":"modelo-teste"}""", key));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
