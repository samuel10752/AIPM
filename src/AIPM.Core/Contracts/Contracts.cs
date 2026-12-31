using AIPM.Core.Entities;

namespace AIPM.Core.Contracts;

/// <summary>Resultado de uma chamada a um provedor.</summary>
public sealed record ProviderResponse(
    int StatusCode,
    string Body,
    IReadOnlyDictionary<string, string> Headers,
    int? InputTokens,
    int? OutputTokens,
    string? ErrorMessage = null)
{
    public bool IsSuccess => StatusCode is >= 200 and < 300;
    public bool IsRateLimited => StatusCode == 429;
    public bool IsAuthError => StatusCode is 401 or 403;
    public bool IsServerError => StatusCode is 500 or 502 or 503 or 504;
    public bool IsRetryable => IsRateLimited || IsServerError;

    /// <summary>
    /// O provedor não conhece este nome de modelo. Acontece toda vez que se troca o
    /// provedor ativo: o Claude Code pede <c>claude-opus-5-6</c> e um provedor
    /// compatível com OpenAI chama o mesmo modelo de <c>claude-sonnet-5.5</c>. Não é
    /// falha do provedor (ele respondeu), e repetir igual não adianta.
    /// </summary>
    public bool IsModelNotFound => StatusCode == 404
        || (StatusCode is 400 or 422 && BodyMentionsModel);

    /// <summary>Corpo fala de modelo inexistente/desconhecido (400 e 422 são ambíguos).</summary>
    private bool BodyMentionsModel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Body)) return false;
            var body = Body.ToLowerInvariant();
            if (!body.Contains("model")) return false;
            return body.Contains("not exist") || body.Contains("not found")
                || body.Contains("unknown") || body.Contains("unsupported") || body.Contains("invalid")
                || body.Contains("não existe") || body.Contains("nao existe") || body.Contains("inválido")
                || body.Contains("invalido");
        }
    }
}

/// <summary>Capacidades declaradas de um adaptador.</summary>
public sealed record AdapterCapabilities(
    bool SupportsStreaming,
    bool SupportsToolCalling,
    bool SupportsModelListing,
    bool SupportsPromptCaching,
    int MaxContextTokens);

/// <summary>Adaptador de um protocolo de API de IA.</summary>
public interface IProviderAdapter
{
    ProviderProtocol Protocol { get; }
    AdapterCapabilities Capabilities { get; }

    /// <summary>Valida o endpoint (esquema, host, caminho).</summary>
    bool ValidateEndpoint(string baseUrl, out string error);

    /// <summary>Teste de conexão: faz uma chamada leve ao provedor.</summary>
    Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default);

    /// <summary>Lista modelos disponíveis, quando suportado.</summary>
    Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default);

    /// <summary>Envia a requisição já montada no formato do provedor.</summary>
    Task<ProviderResponse> SendAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct = default);

    /// <summary>
    /// Envia a requisição em streaming (SSE). Cada frame SSE completo (com as
    /// linhas <c>event:</c> e <c>data:</c> e a linha em branco final) é entregue
    /// a <paramref name="onFrame"/>, que pode ser assíncrono — assim o gateway
    /// traduz e escreve na resposta sem bloquear a leitura do provedor.
    /// </summary>
    Task SendStreamingAsync(
        Provider provider,
        string apiKey,
        string requestBody,
        Func<string, CancellationToken, Task> onFrame,
        CancellationToken ct = default);
}

/// <summary>Proteção de credenciais (DPAPI no Windows).</summary>
public interface ICredentialProtector
{
    byte[] Protect(string plainText);
    string Unprotect(byte[] protectedData);
}

/// <summary>Repositório de provedores e modelos.</summary>
public interface IProviderRepository
{
    Task<IReadOnlyList<Provider>> GetAllAsync();
    Task<Provider?> GetByIdAsync(Guid id);
    Task<Provider> AddAsync(Provider provider);
    Task UpdateAsync(Provider provider);
    Task DeleteAsync(Guid id);
    Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId);
    Task AddModelAsync(ProviderModel model);
    Task SetPrimaryModelAsync(Guid providerId, string modelId);

    /// <summary>
    /// Troca a lista de modelos conhecidos do provedor pela que ele acabou de devolver.
    /// Guardar isso é o que permite montar o mapa Opus/Sonnet/Haiku/Fable do Claude Code
    /// sem consultar o provedor de novo a cada clique.
    /// </summary>
    Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds);
}

/// <summary>Repositório de credenciais (armazenadas criptografadas).</summary>
public interface ICredentialRepository
{
    Task<string?> GetKeyAsync(Guid providerId);
    Task SetKeyAsync(Guid providerId, string plainTextKey);
    Task DeleteAsync(Guid providerId);
}

/// <summary>Registro de requisições e estatísticas.</summary>
public interface IRequestLogRepository
{
    Task AddAsync(RequestLog log);
    Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100);
    Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100);
    Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to);
}

/// <summary>Saúde e circuit breaker dos provedores.</summary>
public interface IHealthTracker
{
    Task<ProviderHealth> GetAsync(Guid providerId);
    Task RecordSuccessAsync(Guid providerId, long durationMs);
    Task RecordFailureAsync(Guid providerId, long durationMs, int? httpStatus);
    Task<bool> IsAvailableAsync(Guid providerId);
    Task SetCooldownAsync(Guid providerId, DateTimeOffset until);
}

/// <summary>Configurações chave/valor do aplicativo.</summary>
public interface ISettingsStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync();
}

/// <summary>Motor de roteamento: escolhe provedor e modelo para uma requisição.</summary>
public interface IRoutingEngine
{
    /// <summary>
    /// Retorna os provedores ordenados pela estratégia da regra ativa. Quando a origem
    /// da requisição (VS Code, Claude Desktop, terminal) tem um provedor vinculado, só
    /// ele é devolvido — é assim que dois programas usam provedores diferentes.
    /// </summary>
    Task<IReadOnlyList<Provider>> OrderProvidersAsync(
        RoutingRule rule, string? requestedModel = null, CancellationToken ct = default, ClientInfo? client = null);

    /// <summary>Escolhe o provedor ativo no modo manual.</summary>
    Task<Provider?> GetManualProviderAsync(CancellationToken ct = default);
}

/// <summary>Motor de failover: tenta provedores em ordem com retry, backoff e cooldown.</summary>
public interface IFailoverEngine
{
    /// <summary>
    /// Executa a requisição tentando os provedores em ordem. O fallback só ocorre
    /// antes do início do streaming; depois disso, falhas são sinalizadas ao cliente.
    /// </summary>
    /// <param name="requestedModel">
    /// Modelo que o cliente pediu. É ele que vai ao provedor e que aparece no
    /// log; sem ele o registro mostraria o <c>PrimaryModel</c> do cadastro.
    /// </param>
    Task<ProviderResponse> ExecuteAsync(
        IReadOnlyList<Provider> providers,
        Func<Provider, string, Task<ProviderResponse>> send,
        RoutingRule rule,
        CancellationToken ct = default,
        string? requestedModel = null,
        ClientInfo? client = null);
}
