using System.Net.Http.Headers;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.ProviderAdapters;

/// <summary>OpenAI Chat Completions: POST /v1/chat/completions, Authorization: Bearer.</summary>
public sealed class OpenAiChatCompletionsAdapter : BaseAdapter
{
    public OpenAiChatCompletionsAdapter(HttpClient? httpClient = null) : base(httpClient) { }

    public override ProviderProtocol Protocol => ProviderProtocol.OpenAiChatCompletions;
    public override AdapterCapabilities Capabilities => new(
        SupportsStreaming: true,
        SupportsToolCalling: true,
        SupportsModelListing: true,
        SupportsPromptCaching: false,
        MaxContextTokens: 128_000);

    protected override string EndpointPath => "/v1/chat/completions";

    protected override void ApplyAuth(HttpRequestMessage request, string apiKey)
        => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

    protected override (int?, int?) ParseUsage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return (GetInt(doc.RootElement, "usage", "prompt_tokens"),
                    GetInt(doc.RootElement, "usage", "completion_tokens"));
        }
        catch (JsonException) { return (null, null); }
    }

    public override async Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
    {
        var model = provider.PrimaryModel ?? "gpt-6.3-astra";
        var payload = JsonSerializer.Serialize(new
        {
            model,
            max_tokens = 1,
            messages = new[] { new { role = "user", content = "ping" } },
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

            // Nem todo provedor "compatível" segue o formato da OpenAI: um deles
            // devolve { object, models: [{ slug, model, ... }] } em vez de
            // { object, data: [{ id }] }. Sem aceitar os dois, a listagem dele
            // ficava vazia e o /v1/models do gateway não mostrava nada.
            foreach (var property in new[] { "data", "models" })
            {
                if (!doc.RootElement.TryGetProperty(property, out var list) || list.ValueKind != JsonValueKind.Array)
                    continue;
                var ids = new List<string>();
                foreach (var element in list.EnumerateArray())
                {
                    foreach (var name in new[] { "id", "slug", "model" })
                    {
                        if (element.ValueKind == JsonValueKind.Object
                            && element.TryGetProperty(name, out var value)
                            && value.ValueKind == JsonValueKind.String)
                        {
                            ids.Add(value.GetString()!);
                            break;
                        }
                    }
                }
                if (ids.Count > 0) return ids;
            }
            return Array.Empty<string>();
        }
        catch (JsonException) { return Array.Empty<string>(); }
    }
}
