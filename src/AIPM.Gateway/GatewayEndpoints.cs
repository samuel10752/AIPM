using System.Text.Json;
using System.Text.Json.Nodes;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Protocol;
using AIPM.Core.Routing;
using AIPM.ProviderAdapters;

namespace AIPM.Gateway;

/// <summary>
/// Endpoints do gateway local: roteia, traduz entre protocolos, faz failover e
/// repassa streaming.
///
/// O cliente fala o protocolo da rota (/v1/messages = Anthropic,
/// /v1/chat/completions = OpenAI Chat, /v1/responses = OpenAI Responses) e o
/// provedor escolhido pode falar qualquer outro: <see cref="ProtocolTranslator"/>
/// converte a requisição na ida e a resposta na volta, e
/// <see cref="SseStreamTranslator"/> faz o mesmo frame a frame no streaming.
/// </summary>
public static class GatewayEndpoints
{
    public static void MapGateway(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Json(new { status = "ok" }));

        app.MapPost("/v1/messages", HandleAsync);
        app.MapPost("/v1/chat/completions", HandleAsync);
        app.MapPost("/v1/responses", HandleAsync);

        // O Claude Code pede a contagem antes de enviar prompts grandes; sem
        // esta rota ele recebe 404 e o modo "contagem de tokens" quebra.
        app.MapPost("/v1/messages/count_tokens", HandleCountTokensAsync);

        app.MapGet("/v1/models", async (
            HttpContext http,
            IProviderRepository providers,
            ICredentialRepository credentials,
            AdapterFactory factory,
            ModelCatalogCache cache,
            ISettingsStore settings,
            CancellationToken ct) =>
        {
            // O que está no cadastro é resposta imediata: é o nome que o AIPM já sabe que
            // funciona com aquele provedor. A descoberta nos provedores roda em segundo
            // plano — esperar por ela custava ~14 s e deixava a escolha de modelo do VS
            // Code esperando (ou vazia, quando um provedor estourava o tempo).
            var activeId = Guid.TryParse(await settings.GetAsync("routing:primaryProviderId"), out var parsed)
                ? parsed : Guid.Empty;
            var enabled = (await providers.GetAllAsync())
                .Where(p => p.IsEnabled)
                .OrderByDescending(p => p.Id == activeId)
                .ThenBy(p => p.Priority)
                .ToList();

            var ids = new List<string>(cache.IsFresh ? cache.Models : Array.Empty<string>());
            foreach (var provider in enabled)
            {
                if (!string.IsNullOrWhiteSpace(provider.PrimaryModel) && !ids.Contains(provider.PrimaryModel))
                    ids.Add(provider.PrimaryModel);
                foreach (var known in await providers.GetModelsAsync(provider.Id))
                {
                    if (known.IsEnabled && !ids.Contains(known.ModelId)) ids.Add(known.ModelId);
                }
            }

            if (!cache.IsFresh && cache.TryBeginRefresh())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var discovered = await DiscoverAsync();
                        cache.Store(discovered);
                    }
                    catch { /* descoberta é bônus: nunca derruba a rota */ }
                    finally { cache.EndRefresh(); }
                });
            }

            async Task<IReadOnlyList<string>> DiscoverAsync()
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var listings = await Task.WhenAll(enabled.Select(async provider =>
                {
                    try
                    {
                        var key = await credentials.GetKeyAsync(provider.Id) ?? string.Empty;
                        return await factory.For(provider).ListModelsAsync(provider, key, timeout.Token);
                    }
                    catch
                    {
                        return (IReadOnlyList<string>)Array.Empty<string>(); // sem listagem ou fora do tempo
                    }
                }));

                var all = new List<string>();
                for (var index = 0; index < enabled.Count; index++)
                {
                    var listing = listings[index];
                    // Guarda por provedor: assim o mapa de modelos do Claude Code e o
                    // cadastro param de depender de uma busca manual na tela.
                    if (listing.Count > 0)
                    {
                        try { await providers.ReplaceModelsAsync(enabled[index].Id, listing); }
                        catch { /* guardar é bônus */ }
                    }
                    foreach (var model in listing)
                        if (!all.Contains(model)) all.Add(model);
                }
                return all;
            }

            if (IsAnthropicClient(http.Request))
            {
                return Results.Json(new
                {
                    data = ids.Select(id => new
                    {
                        id,
                        type = "model",
                        display_name = id,
                        created_at = "2026-01-01T00:00:00Z",
                    }),
                    has_more = false,
                    first_id = ids.FirstOrDefault(),
                    last_id = ids.LastOrDefault(),
                });
            }

            return Results.Json(new { @object = "list", data = ids.Select(id => new { id, @object = "model" }) });
        });
    }

    /// <summary>Protocolo que o cliente está falando, inferido pela rota.</summary>
    private static ProviderProtocol ClientProtocol(PathString path) => path.Value switch
    {
        "/v1/chat/completions" => ProviderProtocol.OpenAiChatCompletions,
        "/v1/responses" => ProviderProtocol.OpenAiResponses,
        _ => ProviderProtocol.AnthropicMessages,
    };

    private static bool IsAnthropicClient(HttpRequest request)
        => ClientProtocol(request.Path) == ProviderProtocol.AnthropicMessages;

    private static async Task<IResult> HandleCountTokensAsync(HttpContext http, CancellationToken ct)
    {
        var body = await new StreamReader(http.Request.Body).ReadToEndAsync(ct);
        var tokens = EstimateTokens(body);
        return Results.Json(new { input_tokens = tokens });
    }

    /// <summary>
    /// Estimativa grosseira (~4 caracteres por token), suficiente para o cliente
    /// decidir se cabe no contexto. Não consome o provedor.
    /// </summary>
    internal static int EstimateTokens(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var text = doc.RootElement.GetRawText();
            return Math.Max(1, text.Length / 4);
        }
        catch (JsonException)
        {
            return Math.Max(1, body.Length / 4);
        }
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http,
        IProviderRepository providers,
        ICredentialRepository credentials,
        IRoutingEngine routing,
        IFailoverEngine failover,
        IHealthTracker health,
        IRequestLogRepository logs,
        ISettingsStore settings,
        IModelAliasStore aliases,
        AdapterFactory factory,
        CancellationToken ct)
    {
        var body = await new StreamReader(http.Request.Body).ReadToEndAsync(ct);
        var clientProtocol = ClientProtocol(http.Request.Path);

        string? model = null;
        var stream = false;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("model", out var m) && m.ValueKind == JsonValueKind.String)
                model = m.GetString();
            if (doc.RootElement.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.True)
                stream = true;
        }
        catch (JsonException) { /* corpo inválido: segue sem modelo */ }

        // Quem está chamando: decide o provedor (vínculo por origem) e aparece nos Logs.
        var client = ClientIdentity.Resolve(
            http.Connection.RemoteIpAddress, http.Connection.RemotePort, http.Request.Headers.UserAgent.ToString());

        var rule = await BuildRuleAsync(settings);
        var ordered = await routing.OrderProvidersAsync(rule, model, ct, client);
        if (ordered.Count == 0)
            return Results.Json(new { error = "Nenhum provedor disponível." }, statusCode: 503);

        if (stream)
            return await HandleStreamingAsync(http, ordered, credentials, factory, health, logs, aliases, body, clientProtocol, model, client, ct);

        var started = DateTimeOffset.UtcNow;
        // O modelo que o motor manda no segundo parâmetro **tem** de ir no corpo: antes o
        // corpo era traduzido sempre com o modelo do cliente, então a "troca de modelo"
        // do failover não chegava ao provedor e o 404 se repetia à toa.
        var response = await failover.ExecuteAsync(ordered, async (provider, modelForProvider) =>
        {
            var adapter = factory.For(provider);
            if (!adapter.ValidateEndpoint(provider.BaseUrl, out _))
                return new ProviderResponse(503, "Endpoint inválido.", new Dictionary<string, string>(), null, null, "invalid-endpoint");

            var key = await credentials.GetKeyAsync(provider.Id) ?? string.Empty;
            var providerBody = ProtocolTranslator.TranslateRequest(
                body, clientProtocol, provider.Protocol,
                string.IsNullOrWhiteSpace(modelForProvider) || modelForProvider == model ? null : modelForProvider);
            var result = await adapter.SendAsync(provider, key, providerBody, ct);

            // A resposta volta no protocolo do cliente, não no do provedor.
            if (result.IsSuccess)
            {
                var translated = ProtocolTranslator.TranslateResponse(result.Body, provider.Protocol, clientProtocol);
                return result with { Body = translated };
            }
            return result;
        }, rule, ct, model, client);

        // O FailoverEngine já registra uma linha por tentativa; registrar de novo
        // aqui duplicaria cada requisição no painel de Logs.
        _ = started;
        http.Response.ContentType = "application/json";
        return Results.Text(response.Body, "application/json", statusCode: response.StatusCode);
    }

    private static async Task<IResult> HandleStreamingAsync(
        HttpContext http,
        IReadOnlyList<Provider> ordered,
        ICredentialRepository credentials,
        AdapterFactory factory,
        IHealthTracker health,
        IRequestLogRepository logs,
        IModelAliasStore aliases,
        string body,
        ProviderProtocol clientProtocol,
        string? model,
        ClientInfo client,
        CancellationToken ct)
    {
        // O nome do modelo não é igual em todo provedor: o que o cliente pediu vai na
        // primeira tentativa, e o modelo do cadastro do provedor vale como segunda
        // chance quando ele responde "esse modelo não existe".
        string? substituteForProvider = null;

        foreach (var provider in ordered)
        {
            var adapter = factory.For(provider);
            if (!adapter.ValidateEndpoint(provider.BaseUrl, out _)) continue;
            if (!adapter.Capabilities.SupportsStreaming) continue;

            var key = await credentials.GetKeyAsync(provider.Id) ?? string.Empty;
            // Já aprendido antes: vai direto no nome que o provedor usa.
            var knownAlias = await aliases.GetAsync(provider.Id, model);
            substituteForProvider = string.IsNullOrWhiteSpace(knownAlias)
                ? ModelSubstitution.For(provider, model)
                : knownAlias;
            var usingProviderModel = !string.IsNullOrWhiteSpace(knownAlias);

            for (var round = 0; round < 2; round++)
            {
                var sentModel = usingProviderModel ? substituteForProvider : null;
                var providerBody = ProtocolTranslator.TranslateRequest(body, clientProtocol, provider.Protocol, sentModel);
                var loggedModel = sentModel ?? model;
                var translator = new SseStreamTranslator(provider.Protocol, clientProtocol);
                var started = DateTimeOffset.UtcNow;
                var wroteAnything = false;

                try
                {
                    await adapter.SendStreamingAsync(provider, key, providerBody, async (frame, token) =>
                    {
                        foreach (var outgoing in translator.TranslateFrame(frame))
                        {
                            if (!wroteAnything)
                            {
                                wroteAnything = true;
                                http.Response.StatusCode = 200;
                                http.Response.ContentType = "text/event-stream";
                                http.Response.Headers.CacheControl = "no-cache";
                                http.Response.Headers["X-Accel-Buffering"] = "no";
                            }
                            await http.Response.WriteAsync(outgoing, token);
                            await http.Response.Body.FlushAsync(token);
                        }
                    }, ct);

                    if (wroteAnything)
                    {
                        // Encerramento no formato do cliente (message_stop / [DONE]).
                        foreach (var tail in translator.Complete())
                            await http.Response.WriteAsync(tail, ct);
                        await http.Response.Body.FlushAsync(ct);

                        var elapsed = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                        await health.RecordSuccessAsync(provider.Id, elapsed);
                        // Deu certo com outro nome: guarda para a próxima ir direto nele.
                        if (usingProviderModel && loggedModel is not null)
                            await aliases.RememberAsync(provider.Id, model, loggedModel);
                        await LogAsync(logs, provider, loggedModel, 200, elapsed, true, null, client);
                        return new AlreadyWrittenResult();
                    }

                    // Nenhum frame chegou: tenta o próximo provedor.
                    var failedFor = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                    await health.RecordFailureAsync(provider.Id, failedFor, null);
                    await LogAsync(logs, provider, loggedModel, 503, failedFor, false, "streaming-vazio", client);
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // O cliente desistiu no meio (janela fechada, Esc no Claude Code, timeout
                    // do painel). Antes disso não sobrava linha nenhuma nos Logs e parecia que
                    // a requisição nunca tinha chegado ao gateway.
                    var cancelledFor = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                    await LogAsync(logs, provider, loggedModel, 499, cancelledFor, false, "cancelado-pelo-cliente", client);
                    throw;
                }
                catch (ProviderStreamException ex) when (
                    !wroteAnything && !usingProviderModel && substituteForProvider is not null && ex.StatusCode == 404)
                {
                    // Segunda chance com o modelo do cadastro do provedor.
                    var adjustedFor = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                    await LogAsync(logs, provider, loggedModel, ex.StatusCode, adjustedFor, false, "modelo-trocado", client);
                    usingProviderModel = true;
                    continue;
                }
                catch (Exception ex)
                {
                    var elapsed = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                    var status = ex is ProviderStreamException streamEx ? streamEx.StatusCode : 502;
                    var modelMissing = ex is ProviderStreamException missing && missing.StatusCode == 404;
                    // Modelo inexistente não prova que o provedor está fora do ar.
                    if (!modelMissing) await health.RecordFailureAsync(provider.Id, elapsed, status);
                    await LogAsync(logs, provider, loggedModel, status, elapsed, false,
                        modelMissing ? "modelo-indisponivel" : ex.GetType().Name, client);
                    if (wroteAnything) return new AlreadyWrittenResult(); // já começou a responder: não dá para trocar
                    break;
                }
            }
        }

        if (clientProtocol == ProviderProtocol.AnthropicMessages)
            return Results.Json(new
            {
                type = "error",
                error = new { type = "api_error", message = "Nenhum provedor respondeu em streaming." },
            }, statusCode: 503);

        return Results.Json(new { error = "Nenhum provedor respondeu em streaming." }, statusCode: 503);
    }

    /// <summary>Registra uma tentativa de streaming (o caminho não-streaming já é logado pelo failover).</summary>
    private static async Task LogAsync(
        IRequestLogRepository logs, Provider provider, string? model,
        int status, long durationMs, bool success, string? fallbackReason, ClientInfo client)
    {
        try
        {
            await logs.AddAsync(new RequestLog
            {
                ProviderId = provider.Id,
                ProviderName = provider.Name,
                Model = model ?? provider.PrimaryModel ?? string.Empty,
                HttpStatus = status,
                DurationMs = durationMs,
                Success = success,
                FallbackReason = fallbackReason,
                ClientName = client.Name,
                ClientDetail = client.Detail,
            });
        }
        catch { /* log não pode derrubar a resposta */ }
    }

    /// <summary>Resultado que não escreve nada: a resposta já foi escrita no streaming.</summary>
    private sealed class AlreadyWrittenResult : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) => Task.CompletedTask;
    }

    private static async Task<RoutingRule> BuildRuleAsync(ISettingsStore settings)
    {
        var mode = await settings.GetAsync("routing:mode");
        var strategy = await settings.GetAsync("routing:strategy");
        var primaryId = await settings.GetAsync("routing:primaryProviderId");
        return new RoutingRule
        {
            Mode = Enum.TryParse<RoutingMode>(mode, ignoreCase: true, out var m) ? m : RoutingMode.Automatic,
            Strategy = Enum.TryParse<RoutingStrategy>(strategy, ignoreCase: true, out var s) ? s : RoutingStrategy.Priority,
            PrimaryProviderId = Guid.TryParse(primaryId, out var pid) ? pid : null,
            MaxAttempts = int.TryParse(await settings.GetAsync("routing:maxAttempts"), out var ma) ? ma : 3,
            CircuitBreakerThreshold = int.TryParse(await settings.GetAsync("routing:circuitThreshold"), out var cbt) ? cbt : 3,
            CircuitBreakerResetSeconds = int.TryParse(await settings.GetAsync("routing:circuitResetSeconds"), out var cr) ? cr : 120,
        };
    }
}
