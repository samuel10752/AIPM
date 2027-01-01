using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.ProviderAdapters;

/// <summary>Base comum dos adaptadores: monta endpoints, aplica auth e lê respostas.</summary>
public abstract class BaseAdapter : IProviderAdapter
{
    protected readonly HttpClient Http;

    /// <summary>
    /// Teto para a resposta **começar**, aplicado só às sondagens de saúde
    /// (<c>max_tokens</c> mínimo). O app Claude Desktop testa o gateway assim e
    /// desiste em ~10 s: se o provedor pendurar, o teste do app falha, ele marca o
    /// gateway como inalcançável e volta para o provedor antigo — foi o que fez a
    /// troca "não pegar". Cortar em 9 s deixa o gateway responder dentro da janela
    /// do app. Requisições normais seguem com o tempo que precisarem.
    /// </summary>
    private static readonly TimeSpan ProbeFirstResponseTimeout = TimeSpan.FromSeconds(9);

    private static readonly Regex ProbeBody = new(
        "\"max_tokens\"\\s*:\\s*[1-4]\\b", RegexOptions.Compiled);

    protected BaseAdapter(HttpClient? httpClient = null)
    {
        Http = httpClient ?? new HttpClient();
    }

    public abstract ProviderProtocol Protocol { get; }
    public abstract AdapterCapabilities Capabilities { get; }

    /// <summary>Caminho do endpoint de chat/completion para este protocolo.</summary>
    protected abstract string EndpointPath { get; }

    /// <summary>Define os headers de autenticação no request.</summary>
    protected abstract void ApplyAuth(HttpRequestMessage request, string apiKey);

    /// <summary>Extrai tokens de uso do corpo da resposta (null quando ausente).</summary>
    protected abstract (int? Input, int? Output) ParseUsage(string body);

    public virtual bool ValidateEndpoint(string baseUrl, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            error = "URL base é obrigatória.";
            return false;
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            error = "URL base deve ser http:// ou https://.";
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "URL base não deve conter usuário/senha embutidos (userinfo).";
            return false;
        }
        if (string.IsNullOrEmpty(uri.Host))
        {
            error = "URL base sem host.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Junta base + caminho sem duplicar /v1 quando a base já termina em /v1
    /// (ex.: https://gama.exemplo.com/v1 + /v1/chat/completions → /v1/chat/completions).
    /// </summary>
    protected static string BuildUrl(string baseUrl, string path)
    {
        var baseTrimmed = baseUrl.TrimEnd('/');
        if (baseTrimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) && path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
            return baseTrimmed + path[3..];
        return baseTrimmed + path;
    }

    protected async Task<ProviderResponse> SendRawAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(provider.BaseUrl, EndpointPath))
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        ApplyAuth(request, apiKey);
        // Sondagem de saúde tem teto; requisição normal não.
        using var probeCts = ProbeBody.IsMatch(requestBody)
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        probeCts?.CancelAfter(ProbeFirstResponseTimeout);
        using var response = await Http.SendAsync(request, probeCts?.Token ?? ct);
        var body = await response.Content.ReadAsStringAsync(probeCts?.Token ?? ct);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers) headers[h.Key] = string.Join(", ", h.Value);
        foreach (var h in response.Content.Headers) headers[h.Key] = string.Join(", ", h.Value);
        var (input, output) = ParseUsage(body);
        return new ProviderResponse((int)response.StatusCode, body, headers, input, output);
    }

    public virtual async Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
        => await SendRawAsync(provider, apiKey, "{}", ct);

    public virtual Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    public virtual async Task<ProviderResponse> SendAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct = default)
        => await SendRawAsync(provider, apiKey, requestBody, ct);

    /// <summary>
    /// Lê o SSE do provedor e entrega cada frame **completo** — preservando as
    /// linhas <c>event:</c>, que são a única forma de o cliente Anthropic saber
    /// o tipo do evento, e o marcador <c>[DONE]</c> do OpenAI.
    /// </summary>
    public virtual async Task SendStreamingAsync(
        Provider provider,
        string apiKey,
        string requestBody,
        Func<string, CancellationToken, Task> onFrame,
        CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, BuildUrl(provider.BaseUrl, EndpointPath))
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/json"),
        };
        ApplyAuth(request, apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            throw new ProviderStreamException(
                (int)response.StatusCode,
                errorBody[..Math.Min(500, errorBody.Length)]);
        }

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var frame = new StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync(ct)) is not null)
        {
            if (line.Length == 0)
            {
                if (frame.Length == 0) continue;
                await onFrame(frame.ToString(), ct);
                frame.Clear();
                continue;
            }
            frame.Append(line).Append('\n');
        }
        if (frame.Length > 0) await onFrame(frame.ToString(), ct);
    }

    protected static int? GetInt(JsonElement root, params string[] path)
    {
        var current = root;
        foreach (var segment in path)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out var next))
                return null;
            current = next;
        }
        return current.ValueKind == JsonValueKind.Number && current.TryGetInt32(out var value) ? value : null;
    }
}

/// <summary>
/// O provedor respondeu com status de erro antes de começar o streaming; o
/// gateway usa o status para decidir entre tentar o próximo provedor e desistir.
/// </summary>
public sealed class ProviderStreamException : Exception
{
    public int StatusCode { get; }
    public string ResponseBody { get; }

    public ProviderStreamException(int statusCode, string responseBody)
        : base($"Provedor respondeu {statusCode} no streaming: {responseBody}")
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
    }
}
