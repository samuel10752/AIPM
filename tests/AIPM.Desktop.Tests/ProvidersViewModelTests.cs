using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Desktop.Tests;

/// <summary>
/// Chave fictícia para os testes. **Nunca** coloque uma chave de verdade aqui: esta
/// pasta é a que vai para o repositório. Chave de provedor vive cifrada (DPAPI) no
/// banco em %LOCALAPPDATA%\AIPM\aipm.db, fora do projeto.
/// </summary>
file static class Chaves
{
    public const string Falsa = "sk-teste-1234567890-abcdefghijklmnop";
}

public class ProvidersViewModelTests
{
    /// <summary>Chave fictícia: o valor real nunca entra no projeto (ver <see cref="Chaves"/>).</summary>
    private const string ChaveDeMentira = Chaves.Falsa;

    private readonly InMemoryProviders _providers = new();
    private readonly InMemoryCredentials _credentials = new();
    private readonly ProvidersViewModel _viewModel;

    public ProvidersViewModelTests()
    {
        StubAdapter.ModelsToReturn = Array.Empty<string>();
        var factory = new AdapterFactory(new Dictionary<ProviderProtocol, IProviderAdapter>
        {
            [ProviderProtocol.AnthropicMessages] = new StubAdapter(ProviderProtocol.AnthropicMessages),
            [ProviderProtocol.OpenAiChatCompletions] = new StubAdapter(ProviderProtocol.OpenAiChatCompletions),
            [ProviderProtocol.OpenAiResponses] = new StubAdapter(ProviderProtocol.OpenAiResponses),
            [ProviderProtocol.CustomHttp] = new StubAdapter(ProviderProtocol.CustomHttp),
        });
        _viewModel = new ProvidersViewModel(_providers, _credentials, factory);
    }

    [Fact]
    public void Padrao_e_AnthropicMessages()
    {
        Assert.Equal(ProviderProtocol.AnthropicMessages, _viewModel.Protocol);
        Assert.Contains("Anthropic Messages", _viewModel.ProtocolHint);
    }

    [Fact]
    public void Preset_Anthropic_preenche_campos()
    {
        _viewModel.ApplyAnthropicPresetCommand.Execute(null);

        Assert.Equal("Anthropic", _viewModel.Name);
        Assert.Equal("https://api.anthropic.com", _viewModel.BaseUrl);
        Assert.Equal(ProviderProtocol.AnthropicMessages, _viewModel.Protocol);
        Assert.Equal("claude-sonnet-5-5", _viewModel.PrimaryModel);
        Assert.Equal(10, _viewModel.Priority);
        Assert.Null(_viewModel.SelectedProvider);
    }

    [Fact]
    public void Preset_OpenAi_preenche_campos()
    {
        _viewModel.ApplyOpenAiPresetCommand.Execute(null);

        Assert.Equal("OpenAI", _viewModel.Name);
        Assert.Equal("https://api.openai.com/v1", _viewModel.BaseUrl);
        Assert.Equal(ProviderProtocol.OpenAiResponses, _viewModel.Protocol);
        Assert.Equal(20, _viewModel.Priority);
    }

    /// <summary>
    /// O código não carrega cliente nenhum embutido: os presets são só as duas
    /// APIs públicas. Quem usa provedor próprio digita a URL.
    /// </summary>
    [Fact]
    public void Presets_nao_trazem_provedor_embutido()
    {
        Assert.Equal(2, ProvidersViewModel.Presets.Count);
        Assert.All(ProvidersViewModel.Presets, p => Assert.Contains("api.", p.BaseUrl));
        Assert.DoesNotContain(ProvidersViewModel.Presets, p => p.BaseUrl.Contains("exemplo"));
    }

    /// <summary>
    /// O campo "protocolo" saiu do formulário: quem decide é a URL base. Um host
    /// desconhecido não é chutado — manter o que estava evita mandar a
    /// requisição no formato errado.
    /// </summary>
    [Fact]
    public void Url_base_deduz_o_protocolo()
    {
        _viewModel.BaseUrl = "https://api.anthropic.com";
        Assert.Equal(ProviderProtocol.AnthropicMessages, _viewModel.Protocol);
        Assert.Contains("sem /v1", _viewModel.ProtocolHint);

        _viewModel.BaseUrl = "https://api.openai.com/v1";
        Assert.Equal(ProviderProtocol.OpenAiResponses, _viewModel.Protocol);
        Assert.Contains("/v1", _viewModel.ProtocolHint);

        // Host desconhecido não é chutado: fica o protocolo que já estava.
        _viewModel.BaseUrl = "https://meu-provedor.example.com/v1";
        Assert.Equal(ProviderProtocol.OpenAiResponses, _viewModel.Protocol);
    }

    [Fact]
    public async Task Testar_sem_chave_digitada_usa_chave_salva()
    {
        var provider = new Provider
        {
            Name = "Provedor Alpha",
            BaseUrl = "https://api.exemplo.com",
            Protocol = ProviderProtocol.AnthropicMessages,
            PrimaryModel = "claude-sonnet-5-5",
        };
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-salva";
        _viewModel.Edit(provider);

        await _viewModel.TestAsync();

        Assert.Contains("Conexão OK", _viewModel.Status);
    }

    /// <summary>
    /// A chave salva tem de aparecer ao selecionar o provedor — antes o campo
    /// vinha vazio e dava a impressão de que a chave tinha se perdido.
    /// </summary>
    [Fact]
    public async Task Selecionar_provedor_mostra_a_chave_salva()
    {
        var provider = NovoProvedor();
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = ChaveDeMentira;

        _viewModel.Edit(provider);
        await _viewModel.LoadForSelectedAsync();

        Assert.Equal(ChaveDeMentira, _viewModel.ApiKey);
        Assert.Contains("sk-te", _viewModel.KeyHint);
        Assert.DoesNotContain("1234567890", _viewModel.KeyHint);
    }

    /// <summary>A chave inteira só sai do esconderijo quando "Mostrar" é marcado.</summary>
    [Fact]
    public void Mostrar_chave_troca_a_dica()
    {
        _viewModel.ApiKey = ChaveDeMentira;
        Assert.Contains("Mostrar", _viewModel.KeyHint);

        _viewModel.RevealKey = true;

        Assert.Contains("visível", _viewModel.KeyHint);
        Assert.Equal(ChaveDeMentira, _viewModel.ApiKey);
    }

    [Fact]
    public void Mascara_da_chave_mostra_prefixo_e_sufixo()
    {
        Assert.Equal(string.Empty, ProvidersViewModel.MaskKey(null));
        Assert.Equal("•••••", ProvidersViewModel.MaskKey("12345"));

        var mask = ProvidersViewModel.MaskKey(ChaveDeMentira);
        Assert.StartsWith("sk-te", mask);
        Assert.EndsWith("mnop", mask);
        Assert.DoesNotContain("1234567890", mask);
    }

    /// <summary>Selecionar o provedor já traz os modelos anunciados por ele.</summary>
    [Fact]
    public async Task Selecionar_provedor_carrega_os_modelos()
    {
        var provider = NovoProvedor();
        _providers.Providers.Add(provider);
        _credentials.Keys[provider.Id] = "sk-salva";
        StubAdapter.ModelsToReturn = new[] { "claude-opus-5-5", "claude-sonnet-5-5" };

        _viewModel.Edit(provider);
        await _viewModel.LoadForSelectedAsync();

        Assert.Equal(2, _viewModel.Models.Count);
        Assert.Contains("claude-opus-5-5", _viewModel.Models);
        Assert.Contains("2 modelo", _viewModel.ModelsHint);
    }

    [Fact]
    public async Task Buscar_modelos_sem_chave_avisa_em_vez_de_falhar()
    {
        _viewModel.Name = "Sem chave";
        _viewModel.BaseUrl = "https://exemplo.example.com/v1";

        await _viewModel.LoadModelsAsync();

        Assert.Contains("Informe a chave", _viewModel.Status);
        Assert.Empty(_viewModel.Models);
    }

    /// <summary>
    /// O comando é async void: exceção não tratada aqui derrubava a janela. O
    /// teste garante que o motivo apareça no rodapé em vez de sumir.
    /// </summary>
    [Fact]
    public async Task Testar_com_provedor_fora_do_ar_mostra_o_motivo()
    {
        var viewModel = new ProvidersViewModel(_providers, _credentials,
            new AdapterFactory(new Dictionary<ProviderProtocol, IProviderAdapter>
            {
                [ProviderProtocol.AnthropicMessages] = new ThrowingAdapter(),
            }));
        viewModel.ApplyAnthropicPresetCommand.Execute(null);
        viewModel.ApiKey = "sk-qualquer";

        await viewModel.TestAsync();

        Assert.Contains("Falha ao testar", viewModel.Status);
        Assert.False(viewModel.IsBusy);
    }

    private static Provider NovoProvedor() => new()
    {
        Name = "Provedor Alpha",
        BaseUrl = "https://api.exemplo.com",
        Protocol = ProviderProtocol.AnthropicMessages,
        PrimaryModel = "claude-sonnet-5-5",
    };

    private sealed class ThrowingAdapter : IProviderAdapter
    {
        public ProviderProtocol Protocol => ProviderProtocol.AnthropicMessages;
        public AdapterCapabilities Capabilities => new(true, true, false, false, 200_000);
        public bool ValidateEndpoint(string baseUrl, out string error) { error = string.Empty; return true; }
        public Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
            => throw new HttpRequestException("Nome ou serviço desconhecido (api.exemplo.app)");
        public Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
            => throw new HttpRequestException("sem rede");
        public Task<ProviderResponse> SendAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct = default)
            => throw new HttpRequestException("sem rede");
        public Task SendStreamingAsync(Provider provider, string apiKey, string requestBody, Func<string, CancellationToken, Task> onFrame, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    [Fact]
    public void Novo_limpa_o_formulario()
    {
        _viewModel.ApplyAnthropicPresetCommand.Execute(null);
        _viewModel.ApiKey = "sk-qualquer";

        _viewModel.NewCommand.Execute(null);

        Assert.Equal(string.Empty, _viewModel.Name);
        Assert.Equal(string.Empty, _viewModel.BaseUrl);
        Assert.Equal(ProviderProtocol.AnthropicMessages, _viewModel.Protocol);
        Assert.Equal(100, _viewModel.Priority);
        Assert.Equal(string.Empty, _viewModel.ApiKey);
        Assert.Null(_viewModel.SelectedProvider);
    }

    private sealed class InMemoryProviders : IProviderRepository
    {
        public List<Provider> Providers { get; } = new();
        public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Providers);
        public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult(Providers.FirstOrDefault(p => p.Id == id));
        public Task<Provider> AddAsync(Provider provider) { Providers.Add(provider); return Task.FromResult(provider); }
        public Task UpdateAsync(Provider provider) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId) => Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        public Task AddModelAsync(ProviderModel model) => Task.CompletedTask;
        public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;
    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds) => Task.CompletedTask;
    }

    private sealed class InMemoryCredentials : ICredentialRepository
    {
        public Dictionary<Guid, string> Keys { get; } = new();
        public Task<string?> GetKeyAsync(Guid providerId) => Task.FromResult(Keys.GetValueOrDefault(providerId));
        public Task SetKeyAsync(Guid providerId, string plainTextKey) { Keys[providerId] = plainTextKey; return Task.CompletedTask; }
        public Task DeleteAsync(Guid providerId) { Keys.Remove(providerId); return Task.CompletedTask; }
    }

    private sealed class StubAdapter : IProviderAdapter
    {
        /// <summary>O que o provedor falso responde em GET /v1/models.</summary>
        public static IReadOnlyList<string> ModelsToReturn { get; set; } = Array.Empty<string>();

        public StubAdapter(ProviderProtocol protocol) => Protocol = protocol;
        public ProviderProtocol Protocol { get; }
        public AdapterCapabilities Capabilities => new(true, true, false, false, 200_000);
        public bool ValidateEndpoint(string baseUrl, out string error) { error = string.Empty; return true; }
        public Task<ProviderResponse> TestConnectionAsync(Provider provider, string apiKey, CancellationToken ct = default)
            => Task.FromResult(new ProviderResponse(200, "{}", new Dictionary<string, string>(), null, null));
        public Task<IReadOnlyList<string>> ListModelsAsync(Provider provider, string apiKey, CancellationToken ct = default)
            => Task.FromResult(ModelsToReturn);
        public Task<ProviderResponse> SendAsync(Provider provider, string apiKey, string requestBody, CancellationToken ct = default)
            => Task.FromResult(new ProviderResponse(200, "{}", new Dictionary<string, string>(), null, null));
        public Task SendStreamingAsync(Provider provider, string apiKey, string requestBody, Func<string, CancellationToken, Task> onFrame, CancellationToken ct = default)
            => Task.CompletedTask;
    }
}
