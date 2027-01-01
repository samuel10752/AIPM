using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.ProviderAdapters;

namespace AIPM.Gateway;

/// <summary>Resolve o adaptador pelo protocolo do provedor.</summary>
public sealed class AdapterFactory
{
    private readonly IReadOnlyDictionary<ProviderProtocol, IProviderAdapter> _adapters;

    public AdapterFactory(IReadOnlyDictionary<ProviderProtocol, IProviderAdapter> adapters)
        => _adapters = adapters;

    public IProviderAdapter For(Provider provider) =>
        _adapters.TryGetValue(provider.Protocol, out var adapter)
            ? adapter
            : throw new InvalidOperationException($"Protocolo não suportado: {provider.Protocol}");

    public static IReadOnlyDictionary<ProviderProtocol, IProviderAdapter> CreateDefault()
    {
        // Conexão com prazo curto: provedor fora do ar tem de falhar rápido para o
        // próximo da cadeia atender, em vez de segurar o cliente até o timeout geral.
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(5) });
        return new Dictionary<ProviderProtocol, IProviderAdapter>
        {
            [ProviderProtocol.AnthropicMessages] = new AnthropicMessagesAdapter(http),
            [ProviderProtocol.OpenAiChatCompletions] = new OpenAiChatCompletionsAdapter(http),
            [ProviderProtocol.OpenAiResponses] = new OpenAiResponsesAdapter(http),
            [ProviderProtocol.CustomHttp] = new CustomHttpAdapter(http),
        };
    }
}
