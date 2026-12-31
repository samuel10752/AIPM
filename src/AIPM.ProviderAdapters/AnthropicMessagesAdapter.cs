using System.Net.Http.Headers;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.ProviderAdapters;

/// <summary>Anthropic Messages API: POST /v1/messages, header x-api-key.</summary>
public sealed class AnthropicMessagesAdapter : BaseAdapter
{
    public AnthropicMessagesAdapter(HttpClient? httpClient = null) : base(httpClient) { }

    public override ProviderProtocol Protocol => ProviderProtocol.AnthropicMessages;
    public override AdapterCapabilities Capabilities => new(
        SupportsStreaming: true,
        SupportsToolCalling: true,
        SupportsModelListing: true,
        SupportsPromptCaching: true,
        MaxContextTokens: 200_000);

    protected override string EndpointPath => "/v1/messages";

    protected override void ApplyAuth(HttpRequestMessage request, string apiKey)
    {
        request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
    }

    protected override (int?, int?) ParseUsage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return (GetInt(doc.RootElement, "usage", "input_tokens"),
                    GetInt(doc.RootElement, "usage", "output_tokens"));
        }
        catch (JsonException) { return (null, null); }
    }

    public override async Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
    {
        var model = provider.PrimaryModel ?? "claude-sonnet-5-5";
        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_tokens = 1,
            messages = new[] { new { role = "user", content = "ping" } },
        });
        return await SendRawAsync(provider, apiKey, payload, ct);
    }

    /// <summary>
    /// A API Anthropic tem GET /v1/models no mesmo formato do Messages. Sem isso
    /// um provedor Anthropic não contribuía com
    /// nenhum modelo no /v1/models do gateway.
    /// </summary>
    public override async Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(provider.BaseUrl, "/v1/models"));
        ApplyAuth(request, apiKey);
        using var response = await Http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return Array.Empty<string>();

        var body = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();
            return data.EnumerateArray()
                .Where(el => el.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(el => el.GetProperty("id").GetString()!)
                .ToList();
        }
        catch (JsonException) { return Array.Empty<string>(); }
    }
}
