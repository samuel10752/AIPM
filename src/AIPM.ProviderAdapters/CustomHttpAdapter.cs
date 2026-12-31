using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.ProviderAdapters;

/// <summary>
/// Endpoint HTTP personalizado: a URL base já é o endpoint completo (sem sufixo).
/// Por padrão rejeita hosts privados/loopback (proteção SSRF); libere com AllowPrivateHosts.
/// </summary>
public sealed class CustomHttpAdapter : BaseAdapter
{
    public bool AllowPrivateHosts { get; set; }

    public CustomHttpAdapter(HttpClient? httpClient = null, bool allowPrivateHosts = false) : base(httpClient)
    {
        AllowPrivateHosts = allowPrivateHosts;
    }

    public override ProviderProtocol Protocol => ProviderProtocol.CustomHttp;
    public override AdapterCapabilities Capabilities => new(
        SupportsStreaming: true,
        SupportsToolCalling: false,
        SupportsModelListing: false,
        SupportsPromptCaching: false,
        MaxContextTokens: 0);

    protected override string EndpointPath => string.Empty;

    protected override void ApplyAuth(HttpRequestMessage request, string apiKey)
    {
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    protected override (int?, int?) ParseUsage(string body) => (null, null);

    public override bool ValidateEndpoint(string baseUrl, out string error)
    {
        if (!base.ValidateEndpoint(baseUrl, out error)) return false;
        if (!AllowPrivateHosts && Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && IsPrivateOrLoopback(uri.Host))
        {
            error = "Host privado/loopback bloqueado por proteção SSRF (libere em AllowPrivateHosts).";
            return false;
        }
        return true;
    }

    public override async Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, provider.BaseUrl);
        ApplyAuth(request, apiKey);
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        return new ProviderResponse((int)response.StatusCode, body, new Dictionary<string, string>(), null, null);
    }

    public override Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>Hosts privados, loopback e link-local (inclui o metadata 169.254.169.254).</summary>
    public static bool IsPrivateOrLoopback(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            var bytes = ip.GetAddressBytes();
            if (bytes.Length == 4)
            {
                if (bytes[0] == 10) return true;                                   // 10/8
                if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return true;    // 172.16/12
                if (bytes[0] == 192 && bytes[1] == 168) return true;               // 192.168/16
                if (bytes[0] == 169 && bytes[1] == 254) return true;                 // 169.254/16 (link-local)
            }
            if (bytes.Length == 16 && bytes.Take(15).All(b => b == 0) && bytes[15] == 1) return true; // ::1
        }
        return false;
    }
}
