using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Routing;

namespace AIPM.Core.Failover;

/// <summary>
/// Motor de failover: tenta os provedores em ordem, com retry exponencial,
/// circuit breaker, cooldown e respeito a Retry-After (429).
/// O fallback só ocorre antes do início do streaming — depois disso, a falha
/// é sinalizada ao cliente sem reiniciar a requisição em outro provedor.
/// </summary>
public sealed class FailoverEngine : IFailoverEngine
{
    /// <summary>Teto da espera por Retry-After quando não há mais provedor para tentar.</summary>
    private static readonly TimeSpan MaxRetryAfterWait = TimeSpan.FromSeconds(10);

    private readonly IHealthTracker _health;
    private readonly IRequestLogRepository _logs;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly IModelAliasStore? _aliases;

    public FailoverEngine(
        IHealthTracker health,
        IRequestLogRepository logs,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IModelAliasStore? aliases = null)
    {
        _health = health;
        _logs = logs;
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
        _aliases = aliases;
    }

    public async Task<ProviderResponse> ExecuteAsync(
        IReadOnlyList<Provider> providers,
        Func<Provider, string, Task<ProviderResponse>> send,
        RoutingRule rule,
        CancellationToken ct = default,
        string? requestedModel = null,
        ClientInfo? client = null)
    {
        if (providers.Count == 0)
            return new ProviderResponse(503, "Nenhum provedor disponível.", new Dictionary<string, string>(), null, null, "no-providers");

        var lastResponse = new ProviderResponse(503, "Nenhum provedor respondeu.", new Dictionary<string, string>(), null, null, "no-response");
        var attempts = 0;

        for (var index = 0; index < providers.Count; index++)
        {
            var provider = providers[index];
            // Último da lista: esperar o Retry-After ainda faz sentido porque não há
            // para onde trocar. Com outro provedor na fila, esperar é só fazer o
            // usuário aguardar — o certo é trocar na hora.
            var isLast = index == providers.Count - 1;
            // O modelo que o cliente pediu é o que vai de fato ao provedor — o
            // PrimaryModel é só o padrão do cadastro. Registrar o PrimaryModel
            // fazia o painel dizer "sonnet" com o consumo todo em Opus.
            var model = string.IsNullOrWhiteSpace(requestedModel) ? provider.PrimaryModel : requestedModel;

            // Este provedor já disse antes que esse nome não existe e qual é o nome
            // dele: vai direto no certo, sem pagar o 404 de novo.
            var knownAlias = _aliases is null ? null : await _aliases.GetAsync(provider.Id, requestedModel);
            var usedAlias = !string.IsNullOrWhiteSpace(knownAlias);
            if (usedAlias) model = knownAlias;
            if (attempts >= rule.MaxAttempts) break;
            if (ct.IsCancellationRequested) break;

            var health = await _health.GetAsync(provider.Id);
            if (health.CircuitState == CircuitState.Open && health.CircuitOpenedAt.HasValue)
            {
                var resetAt = health.CircuitOpenedAt.Value.AddSeconds(rule.CircuitBreakerResetSeconds);
                if (DateTimeOffset.UtcNow < resetAt) continue; // circuito aberto: pula
                // Circuito expirou: meio-aberto, tenta uma vez.
                health.CircuitState = CircuitState.HalfOpen;
            }
            if (health.CooldownUntil.HasValue && DateTimeOffset.UtcNow < health.CooldownUntil.Value) continue;

            var maxRetries = Math.Max(0, provider.MaxRetries);
            var modelAdjusted = usedAlias;
            for (int attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (attempts >= rule.MaxAttempts) break; // teto global de tentativas
                attempts++;
                var started = DateTimeOffset.UtcNow;
                ProviderResponse response;
                try
                {
                    response = await send(provider, model ?? string.Empty);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Cliente desistiu: registra para a tentativa não sumir do painel.
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        HttpStatus = 499,
                        DurationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
                        Success = false,
                        FallbackReason = "cancelado-pelo-cliente",
                    });
                    throw;
                }
                catch (Exception ex)
                {
                    // Timeout ou erro de rede: tenta o próximo provedor (seguro antes do streaming).
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        DurationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds,
                        Success = false,
                        ErrorMessage = ex.Message,
                        FallbackReason = "exception",
                    });
                    await _health.RecordFailureAsync(provider.Id, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds, null);
                    break; // próximo provedor
                }

                var durationMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds;
                lastResponse = response;

                if (response.IsSuccess)
                {
                    await _health.RecordSuccessAsync(provider.Id, durationMs);
                    // Deu certo com outro nome: anota, para a próxima não repetir o 404.
                    if (modelAdjusted && _aliases is not null && !string.IsNullOrWhiteSpace(requestedModel) && model is not null)
                        await _aliases.RememberAsync(provider.Id, requestedModel, model);
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        HttpStatus = response.StatusCode,
                        DurationMs = durationMs,
                        Success = true,
                        InputTokens = response.InputTokens ?? 0,
                        OutputTokens = response.OutputTokens ?? 0,
                    });
                    return response;
                }

                // O provedor não conhece este nome de modelo (o cliente pediu
                // "claude-opus-5-6" e ele chama o mesmo modelo de outro jeito). Repete
                // uma vez com o modelo do cadastro do provedor — é o que faz trocar a
                // API ativa não derrubar a sessão do VS Code. Não conta como falha do
                // provedor: ele respondeu, só não tem esse nome.
                if (response.IsModelNotFound && !modelAdjusted
                    && AIPM.Core.Routing.ModelSubstitution.For(provider, model) is { } substitute)
                {
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        HttpStatus = response.StatusCode,
                        DurationMs = durationMs,
                        Success = false,
                        FallbackReason = "modelo-trocado",
                    });
                    model = substitute;
                    modelAdjusted = true;
                    attempt--; // a troca de modelo não gasta retry do provedor
                    continue;
                }

                // 429: respeita Retry-After, aplica cooldown e tenta o próximo provedor.
                if (response.IsRateLimited)
                {
                    var retryAfter = ParseRetryAfter(response.Headers);
                    // "Chegou no limite": troca imediata. A espera do Retry-After fica
                    // só para o último provedor (e com teto, para não prender a sessão).
                    if (isLast && retryAfter.HasValue && retryAfter.Value > TimeSpan.Zero)
                    {
                        var wait = retryAfter.Value > MaxRetryAfterWait ? MaxRetryAfterWait : retryAfter.Value;
                        await _delay(wait, ct);
                    }
                    await _health.SetCooldownAsync(provider.Id, DateTimeOffset.UtcNow.AddSeconds(provider.CooldownSeconds));
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        HttpStatus = response.StatusCode,
                        DurationMs = durationMs,
                        Success = false,
                        FallbackReason = "rate-limited",
                    });
                    await _health.RecordFailureAsync(provider.Id, durationMs, response.StatusCode);
                    break; // próximo provedor
                }

                // 401/403: problema de autenticação — não repetir indefinidamente.
                if (response.IsAuthError)
                {
                    await _logs.AddAsync(new RequestLog
                    {
                        ProviderId = provider.Id,
                        ProviderName = provider.Name,
                        ClientName = client?.Name,
                        ClientDetail = client?.Detail,
                        Model = model,
                        HttpStatus = response.StatusCode,
                        DurationMs = durationMs,
                        Success = false,
                        FallbackReason = "auth-error",
                    });
                    await _health.RecordFailureAsync(provider.Id, durationMs, response.StatusCode);
                    break; // próximo provedor
                }

                // 5xx: retry com backoff exponencial; esgotou, próximo provedor.
                if (response.IsServerError && attempt < maxRetries)
                {
                    var backoff = TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt));
                    await _delay(backoff, ct);
                    continue;
                }

                await _logs.AddAsync(new RequestLog
                {
                    ProviderId = provider.Id,
                    ProviderName = provider.Name,
                    ClientName = client?.Name,
                    ClientDetail = client?.Detail,
                    Model = model,
                    HttpStatus = response.StatusCode,
                    DurationMs = durationMs,
                    Success = false,
                    // Já repetiu com o modelo do cadastro (ou não havia um): insistir
                    // com este nome não muda nada.
                    FallbackReason = response.IsModelNotFound ? "modelo-indisponivel" : "server-error",
                });
                // Modelo inexistente não é provedor fora do ar: não entra no circuit breaker.
                if (!response.IsModelNotFound)
                    await _health.RecordFailureAsync(provider.Id, durationMs, response.StatusCode);
                break; // próximo provedor
            }
        }

        return lastResponse;
    }

    /// <summary>Interpreta Retry-After (segundos ou data HTTP).</summary>
    public static TimeSpan? ParseRetryAfter(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Retry-After", out var value)) return null;
        if (int.TryParse(value, out var seconds) && seconds >= 0) return TimeSpan.FromSeconds(seconds);
        if (DateTimeOffset.TryParse(value, out var date))
        {
            var delta = date - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }
        return null;
    }
}
