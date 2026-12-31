using System.ComponentModel.DataAnnotations.Schema;

namespace AIPM.Core.Entities;

/// <summary>Protocolos de API suportados pelos adaptadores de provedor.</summary>
public enum ProviderProtocol
{
    /// <summary>Anthropic Messages API (x-api-key, /v1/messages).</summary>
    AnthropicMessages = 0,

    /// <summary>OpenAI Chat Completions (Authorization: Bearer, /v1/chat/completions).</summary>
    OpenAiChatCompletions = 1,

    /// <summary>OpenAI Responses API (Authorization: Bearer, /v1/responses).</summary>
    OpenAiResponses = 2,

    /// <summary>Endpoint HTTP personalizado, configurado pelo usuário.</summary>
    CustomHttp = 3,
}

/// <summary>Modo de roteamento entre provedores.</summary>
public enum RoutingMode
{
    /// <summary>Usuário escolhe o provedor ativo manualmente.</summary>
    Manual = 0,

    /// <summary>Motor escolhe por prioridade/disponibilidade/latência.</summary>
    Automatic = 1,
}

/// <summary>Estratégia de seleção no modo automático.</summary>
public enum RoutingStrategy
{
    /// <summary>Menor prioridade (número) primeiro.</summary>
    Priority = 0,

    /// <summary>Menor latência média medida.</summary>
    Latency = 1,

    /// <summary>Primeiro disponível (health check OK).</summary>
    Availability = 2,

    /// <summary>Provedor que suporta o modelo solicitado.</summary>
    Model = 3,
}

/// <summary>Estado do circuit breaker de um provedor.</summary>
public enum CircuitState
{
    Closed = 0,
    Open = 1,
    HalfOpen = 2,
}

/// <summary>Origem dos números de tokens registrados.</summary>
public enum TokenSource
{
    /// <summary>Informado pelo provedor na resposta.</summary>
    Provider = 0,

    /// <summary>Medido localmente (contagem de caracteres/4).</summary>
    Local = 1,

    /// <summary>Estimado (sem medição confiável).</summary>
    Estimated = 2,
}

/// <summary>Provedor de API de IA cadastrado no AIPM.</summary>
public class Provider
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public ProviderProtocol Protocol { get; set; } = ProviderProtocol.OpenAiResponses;
    public int Priority { get; set; } = 100;
    public bool IsEnabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 120;
    public int CooldownSeconds { get; set; } = 60;
    public int MaxRetries { get; set; } = 2;
    public string? PrimaryModel { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<ProviderModel> Models { get; set; } = new List<ProviderModel>();
    public ICollection<ProviderCredential> Credentials { get; set; } = new List<ProviderCredential>();

    /// <summary>
    /// Rótulo curto do protocolo, para colunas de grade. O nome completo
    /// fica nas opções do ComboBox (ProvidersViewModel.ProtocolOptions), onde
    /// falta de espaço não é problema.
    /// </summary>
    public string ProtocolLabel => Protocol switch
    {
        ProviderProtocol.AnthropicMessages => "Anthropic",
        ProviderProtocol.OpenAiChatCompletions => "OpenAI Chat",
        ProviderProtocol.OpenAiResponses => "OpenAI Responses",
        _ => "HTTP",
    };

    /// <summary>Valida os campos obrigatórios. Retorna lista de erros (vazia = válido).</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("Nome é obrigatório.");
        if (string.IsNullOrWhiteSpace(BaseUrl)) errors.Add("URL base é obrigatória.");
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            errors.Add("URL base deve ser http:// ou https://.");
        if (Priority < 0) errors.Add("Prioridade não pode ser negativa.");
        if (TimeoutSeconds <= 0) errors.Add("Timeout deve ser maior que zero.");
        if (CooldownSeconds < 0) errors.Add("Cooldown não pode ser negativo.");
        if (MaxRetries < 0) errors.Add("Máximo de tentativas não pode ser negativo.");
        return errors;
    }
}

/// <summary>Modelo associado a um provedor.</summary>
public class ProviderModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProviderId { get; set; }
    public string ModelId { get; set; } = string.Empty;
    public bool IsPrimary { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Provider? Provider { get; set; }
}

/// <summary>Credencial de um provedor. A chave fica criptografada com DPAPI.</summary>
public class ProviderCredential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProviderId { get; set; }
    public byte[] EncryptedKey { get; set; } = Array.Empty<byte>();
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Provider? Provider { get; set; }
}

/// <summary>Regra de roteamento (modo, estratégia e políticas de retorno).</summary>
public class RoutingRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Padrão";
    public RoutingMode Mode { get; set; } = RoutingMode.Automatic;
    public RoutingStrategy Strategy { get; set; } = RoutingStrategy.Priority;
    public Guid? PrimaryProviderId { get; set; }
    public bool ReturnToPrimaryAfterRecovery { get; set; } = true;
    public int MaxAttempts { get; set; } = 3;
    public int CircuitBreakerThreshold { get; set; } = 3;
    public int CircuitBreakerResetSeconds { get; set; } = 120;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Registro de uma requisição ao gateway.</summary>
public class RequestLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;
    public Guid? ProviderId { get; set; }
    public string? ProviderName { get; set; }
    public string? Model { get; set; }
    public int? HttpStatus { get; set; }
    public long DurationMs { get; set; }
    public bool Success { get; set; }
    public string? FallbackReason { get; set; }
    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public TokenSource TokenSource { get; set; } = TokenSource.Estimated;
    public string? ErrorMessage { get; set; }

    /// <summary>Programa que chamou: "Claude Code", "Codex", "curl"...</summary>
    public string? ClientName { get; set; }

    /// <summary>Contexto do programa: "VS Code · claude.exe", "Terminal · codex.exe".</summary>
    public string? ClientDetail { get; set; }

    /// <summary>
    /// O mesmo instante em horário local. A coluna é gravada em UTC e a tela mostrava
    /// o valor cru — à noite isso fazia o log de agora parecer o de ontem.
    /// </summary>
    [NotMapped]
    public DateTimeOffset RecordedAtLocal => RecordedAt.ToLocalTime();

    /// <summary>
    /// "VS Code · Claude Code", "Claude Desktop · Claude Code", "Terminal · curl".
    /// O nome do programa sozinho não separa o VS Code do app Claude Desktop — e é
    /// justamente essa separação que diz qual provedor atendeu cada um.
    /// </summary>
    [NotMapped]
    public string Origin
    {
        get
        {
            var program = string.IsNullOrWhiteSpace(ClientName) ? "—" : ClientName;
            var where = AIPM.Core.Routing.ClientOrigin.Of(ClientDetail);
            return where == AIPM.Core.Routing.ClientOrigin.Other ? program : $"{where} · {program}";
        }
    }
}

/// <summary>
/// Quem fez a requisição. Resolvido pelo gateway a partir do processo dono do
/// socket (ver <c>ClientIdentity</c>), com o User-Agent como reserva.
/// </summary>
public sealed record ClientInfo(string Name, string Detail)
{
    public static readonly ClientInfo Unknown = new("Desconhecido", "—");
}

/// <summary>Saúde de um provedor (health check, circuit breaker, latência).</summary>
public class ProviderHealth
{
    public Guid ProviderId { get; set; }
    public bool IsAvailable { get; set; } = true;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public DateTimeOffset? LastFailureAt { get; set; }
    public int ConsecutiveFailures { get; set; }
    public CircuitState CircuitState { get; set; } = CircuitState.Closed;
    public DateTimeOffset? CircuitOpenedAt { get; set; }
    public DateTimeOffset? CooldownUntil { get; set; }
    public double? AverageLatencyMs { get; set; }
    public long TotalRequests { get; set; }
    public long TotalFailures { get; set; }
    public long TotalFallbacks { get; set; }
}

/// <summary>Estatística de uso agregada por provedor/modelo.</summary>
public class UsageStatistic
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ProviderId { get; set; }
    public string? ProviderName { get; set; }
    public string? Model { get; set; }
    public DateTimeOffset PeriodStart { get; set; }
    public DateTimeOffset PeriodEnd { get; set; }
    public long RequestCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long FailureCount { get; set; }
    public double AverageLatencyMs { get; set; }
}

/// <summary>Configuração de integração com Claude Code / VS Code.</summary>
public class IntegrationProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Padrão";
    public bool ClaudeCodeEnabled { get; set; } = true;
    public bool VsCodeEnabled { get; set; } = true;
    public string GatewayBaseUrl { get; set; } = "http://127.0.0.1:8765";
    public string? BackupPath { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Chave/valor de configuração do aplicativo.</summary>
public class AppSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}
