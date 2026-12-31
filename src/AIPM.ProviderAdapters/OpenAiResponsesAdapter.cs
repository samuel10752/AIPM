using System.Net.Http.Headers;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.ProviderAdapters;

/// <summary>OpenAI Responses API: POST /v1/responses, Authorization: Bearer.</summary>
public sealed class OpenAiResponsesAdapter : BaseAdapter
{
    public OpenAiResponsesAdapter(HttpClient? httpClient = null) : base(httpClient) { }

    public override ProviderProtocol Protocol => ProviderProtocol.OpenAiResponses;
    public override AdapterCapabilities Capabilities => new(
        SupportsStreaming: true,
        SupportsToolCalling: true,
        SupportsModelListing: true,
        SupportsPromptCaching: false,
        MaxContextTokens: 256_000);

    protected override string EndpointPath => "/v1/responses";

    protected override void ApplyAuth(HttpRequestMessage request, string apiKey)
        => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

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
        var model = provider.PrimaryModel ?? "gpt-6.3-astra";
        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_output_tokens = 1,
            input = "ping",
        });
        return await SendRawAsync(provider, apiKey, payload, ct);
    }

    public override async Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BuildUrl(provider.BaseUrl, "/v1/models"));
        ApplyAuth(request, apiKey);
        using var response = await Http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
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
