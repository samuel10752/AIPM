using System.Net.Http.Headers;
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

// Teste ao vivo: sobe o gateway real com o provedor informado e faz requisições
// de verdade, nos dois sentidos de tradução.
//
// uso: AipmLive <nome> <baseUrl> <AnthropicMessages|OpenAiChatCompletions> <modelo> <chave> [prompt]

// Modo sonda: fala com o gateway que está RODANDO (127.0.0.1:8765) usando a mesma
// chave local que o app guardou, e mede quanto tempo cada requisição leva até o
// Lista os modelos que o gateway oferece (o que o VS Code vê na escolha de modelo).
// Serve para separar "provedor lento na listagem" de "extensão travada".
// uso: AipmLive models [url]
if (args.ElementAtOrDefault(0) == "models")
{
    var modelsUrl = args.ElementAtOrDefault(1) ?? "http://127.0.0.1:8765";
    var modelsDb = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIPM", "aipm.db");
    var modelsOptions = new DbContextOptionsBuilder<AipmDbContext>()
        .UseSqlite($"Data Source={modelsDb};Mode=ReadOnly").Options;
    var modelsKey = await new GatewayKeyProvider(
        new EfSettingsStore(new PooledDbContextFactory<AipmDbContext>(modelsOptions))).GetOrCreateAsync();

    using var modelsHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
    modelsHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", modelsKey);
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var modelsResponse = await modelsHttp.GetAsync($"{modelsUrl.TrimEnd('/')}/v1/models");
    stopwatch.Stop();
    var modelsBody = await modelsResponse.Content.ReadAsStringAsync();
    Console.WriteLine($"GET /v1/models {(int)modelsResponse.StatusCode} em {stopwatch.ElapsedMilliseconds} ms");
    var lista = JsonDocument.Parse(modelsBody).RootElement.GetProperty("data")
        .EnumerateArray()
        .Select(m => m.GetProperty("id").GetString())
        .ToList();
    Console.WriteLine($"{lista.Count} modelos:");
    foreach (var id in lista) Console.WriteLine("  " + id);
    return 0;
}

// primeiro frame. Serve para separar "gateway lento" de "sessão travada".
// uso: AipmLive probe [url] [modelo]
if (args.ElementAtOrDefault(0) == "probe")
{
    var probeUrl = args.ElementAtOrDefault(1) ?? "http://127.0.0.1:8765";
    var probeModel = args.ElementAtOrDefault(2) ?? "claude-opus-5-6";
    var realDbPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIPM", "aipm.db");
    var probeOptions = new DbContextOptionsBuilder<AipmDbContext>()
        .UseSqlite($"Data Source={realDbPath};Mode=ReadOnly").Options;
    await using var probeDb = new AipmDbContext(probeOptions);
    var probeFactory = new PooledDbContextFactory<AipmDbContext>(probeOptions);
    var probeKey = await new GatewayKeyProvider(new EfSettingsStore(probeFactory)).GetOrCreateAsync();

    using var probeHttp = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    probeHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", probeKey);

    // 3) Cancelamento: desconecta no meio e confere que o gateway registrou a tentativa.
    {
        var cancelPayload = JsonSerializer.Serialize(new
        {
            model = probeModel,
            max_tokens = 1024,
            stream = true,
            messages = new[] { new { role = "user", content = "Conte uma história longa sobre redes neurais." } },
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, probeUrl + "/v1/messages")
            {
                Content = new StringContent(cancelPayload, Encoding.UTF8, "application/json"),
            };
            using var response = await probeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await using var body = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[4096];
            while (await body.ReadAsync(buffer, cts.Token) > 0) { }
            Console.WriteLine($"cancelamento  terminou antes de 700 ms ({watch.ElapsedMilliseconds} ms) — não deu para cancelar");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"cancelamento  abortado após {watch.ElapsedMilliseconds} ms (esperado: o gateway deve gravar HTTP 499)");
        }
    }

    foreach (var (label, stream) in new[] { ("sem stream", false), ("stream", true) })
    {
        var payload = JsonSerializer.Serialize(new
        {
            model = probeModel,
            max_tokens = 256,
            stream,
            system = "Você é um assistente técnico. Responda em português.",
            messages = new[] { new { role = "user", content = "Explique em três frases o que é um gateway de API." } },
        });

        var watch = System.Diagnostics.Stopwatch.StartNew();
        long firstByte = -1;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, probeUrl + "/v1/messages")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using var response = await probeHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[8192];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer)) > 0)
            {
                if (firstByte < 0) firstByte = watch.ElapsedMilliseconds;
                total += read;
            }
            Console.WriteLine($"{label,-11} HTTP {(int)response.StatusCode}  primeiro byte {firstByte} ms  total {watch.ElapsedMilliseconds} ms  {total} bytes");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"{label,-11} FALHOU depois de {watch.ElapsedMilliseconds} ms: {ex.GetType().Name}: {ex.Message}");
        }
    }
    return 0;
}

// Modo ambiente: mostra qual endpoint os processos do Claude Code têm no ambiente.
// uso: AipmLive env [pid]
if (args.ElementAtOrDefault(0) == "env")
{
    var targets = int.TryParse(args.ElementAtOrDefault(1), out var only)
        ? new[] { only }
        : AipmLive.ProcessEnv.FindClaudeProcesses().Select(p => p.Pid).ToArray();

    if (targets.Length == 0)
        Console.WriteLine("nenhum processo claude.exe em execução");

    foreach (var pid in targets)
    {
        Console.WriteLine($"--- pid {pid} ---");
        try
        {
            var env = AipmLive.ProcessEnv.Read(pid);
            string Show(string key) => env.TryGetValue(key, out var value)
                ? $"{key}={value}"
                : $"{key}=(ausente)";

            foreach (var key in new[]
                     {
                         "ANTHROPIC_BASE_URL", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_API_KEY",
                         "OPENAI_BASE_URL", "OPENAI_API_KEY", "CLAUDE_CODE_USE_BEDROCK"
                     })
            {
                var line = Show(key);
                // Não vazar segredo: só o tamanho da chave.
                if (key.EndsWith("TOKEN") || key.EndsWith("API_KEY"))
                {
                    if (env.TryGetValue(key, out var secret))
                        line = $"{key}=({secret.Length} caracteres, começa com \"{secret[..Math.Min(6, secret.Length)]}…\")";
                }
                Console.WriteLine("  " + line);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  falha: {ex.Message}");
        }
    }
    return 0;
}

// Modo semear: grava provedores no banco real do app (%LocalAppData%\AIPM\aipm.db).
// uso: AipmLive seed <nome> <baseUrl> <protocolo> <modelo> <chave> [prioridade]
if (args.ElementAtOrDefault(0) == "seed")
{
    var realDb = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIPM", "aipm.db");
    var seedOptions = new DbContextOptionsBuilder<AipmDbContext>().UseSqlite($"Data Source={realDb}").Options;
    await using var seedDb = new AipmDbContext(seedOptions);
    await seedDb.Database.MigrateAsync();

    var seedName = args[1];
    var seedUrl = args[2];
    var seedProtocol = Enum.Parse<ProviderProtocol>(args[3], ignoreCase: true);
    var seedModel = args[4];
    var seedKey = args[5];
    var seedPriority = int.TryParse(args.ElementAtOrDefault(6), out var prio) ? prio : 100;

    var existing = seedDb.Providers.FirstOrDefault(p => p.Name == seedName);
    if (existing is null)
    {
        existing = new Provider { Name = seedName };
        seedDb.Providers.Add(existing);
    }
    existing.BaseUrl = seedUrl;
    existing.Protocol = seedProtocol;
    existing.PrimaryModel = seedModel;
    existing.Priority = seedPriority;
    existing.IsEnabled = true;
    await seedDb.SaveChangesAsync();
    await new EfCredentialRepository(new PooledDbContextFactory<AipmDbContext>(seedOptions), new DpapiCredentialProtector())
        .SetKeyAsync(existing.Id, seedKey);

    Console.WriteLine($"ok: {seedName} ({seedProtocol}) prioridade {seedPriority} em {realDb}");
    return 0;
}

var name = args.ElementAtOrDefault(0) ?? "Provedor Alpha";
var baseUrl = args.ElementAtOrDefault(1) ?? "https://api.exemplo.com";
var protocolArg = args.ElementAtOrDefault(2) ?? "AnthropicMessages";
var model = args.ElementAtOrDefault(3) ?? "claude-sonnet-5-5";
var apiKey = args.ElementAtOrDefault(4) ?? Environment.GetEnvironmentVariable("AIPM_LIVE_KEY") ?? "";
var prompt = args.ElementAtOrDefault(5) ?? "Responda apenas: funcionou";

if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.WriteLine("ERRO: chave de API não informada.");
    return 2;
}

var protocol = Enum.Parse<ProviderProtocol>(protocolArg, ignoreCase: true);
var dbPath = Path.Combine(Path.GetTempPath(), $"aipm-live-{Guid.NewGuid():N}.db");
var options = new DbContextOptionsBuilder<AipmDbContext>().UseSqlite($"Data Source={dbPath}").Options;
var dbFactory = new PooledDbContextFactory<AipmDbContext>(options);
await using var db = new AipmDbContext(options);
await db.Database.MigrateAsync();

var provider = new Provider
{
    Name = name,
    BaseUrl = baseUrl,
    Protocol = protocol,
    Priority = 1,
    PrimaryModel = model,
    IsEnabled = true,
};
db.Providers.Add(provider);
await db.SaveChangesAsync();
await new EfCredentialRepository(dbFactory, new DpapiCredentialProtector()).SetKeyAsync(provider.Id, apiKey);
await new EfSettingsStore(dbFactory).SetAsync("routing:mode", "Manual");
await new EfSettingsStore(dbFactory).SetAsync("routing:primaryProviderId", provider.Id.ToString());

var app = GatewayApp.Create(services =>
{
    services.AddSingleton<IProviderRepository>(new EfProviderRepository(dbFactory));
    services.AddSingleton<ICredentialRepository>(new EfCredentialRepository(dbFactory, new DpapiCredentialProtector()));
    services.AddSingleton<IHealthTracker>(new EfHealthTracker(dbFactory));
    services.AddSingleton<IRequestLogRepository>(new EfRequestLogRepository(dbFactory));
    services.AddSingleton<ISettingsStore>(new EfSettingsStore(dbFactory));
});
await app.StartAsync();

var localKey = await app.Services.GetRequiredService<GatewayKeyProvider>().GetOrCreateAsync();
using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()), Timeout = TimeSpan.FromSeconds(90) };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", localKey);

Console.WriteLine($"provedor : {name} [{protocol}]");
Console.WriteLine($"base     : {baseUrl}");
Console.WriteLine($"modelo   : {model}");
Console.WriteLine($"gateway  : {app.Urls.First()}");
Console.WriteLine();

// 1) Cliente Anthropic (Claude Code) falando com o provedor.
await RunAsync("/v1/messages", AnthropicBody(prompt, model, stream: false), "Claude Code -> provedor (sem stream)");
await RunAsync("/v1/messages", AnthropicBody(prompt, model, stream: true), "Claude Code -> provedor (stream)");

// 2) Cliente OpenAI (VS Code / Codex) falando com o mesmo provedor.
await RunAsync("/v1/chat/completions", OpenAiBody(prompt, model, stream: false), "VS Code/Codex -> provedor (sem stream)");

await app.StopAsync();
try { File.Delete(dbPath); } catch { }
return 0;

async Task RunAsync(string path, string body, string label)
{
    Console.WriteLine($"--- {label}  [{path}] ---");
    try
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        using var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Console.WriteLine($"HTTP {(int)response.StatusCode}");
        Console.WriteLine(text.Length > 900 ? text[..900] + "…" : text);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"EXCECAO: {ex.GetType().Name}: {ex.Message}");
    }
    Console.WriteLine();
}

static string AnthropicBody(string prompt, string model, bool stream) => JsonSerializer.Serialize(new
{
    model,
    max_tokens = 64,
    stream,
    messages = new[] { new { role = "user", content = prompt } },
});

static string OpenAiBody(string prompt, string model, bool stream) => JsonSerializer.Serialize(new
{
    model,
    max_tokens = 64,
    stream,
    messages = new[] { new { role = "user", content = prompt } },
});
