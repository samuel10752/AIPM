using System.Text.Json.Nodes;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.Services;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Desktop.Tests;

public class ApiSwitcherTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aipm-switcher-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryProviders _providers = new();
    private readonly InMemorySettings _settings = new();
    private readonly ClaudeCodeIntegrationService _integration;
    private readonly ClaudeDesktopIntegrationService _desktop;
    private readonly InMemoryCredentials _credentials = new();
    private readonly ApiSwitcherViewModel _viewModel;

    public ApiSwitcherTests()
    {
        _integration = new ClaudeCodeIntegrationService(
            Path.Combine(_root, "home"), Path.Combine(_root, "appdata"));
        // executável nulo: o teste grava a configuração, mas nunca abre o Claude Desktop.
        _desktop = new ClaudeDesktopIntegrationService(
            Path.Combine(_root, "appdata"), () => false, () => null);
        _viewModel = new ApiSwitcherViewModel(
            _providers, _settings, new GatewayKeyProvider(_settings), _integration, _desktop, _credentials);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Trocar_para_VSCode_define_modo_manual_e_escreve_settings()
    {
        var ghost = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Protocol = ProviderProtocol.OpenAiChatCompletions, Priority = 1 };
        var sixty = new Provider { Name = "SixtySix", BaseUrl = "https://sixtysix.online/v1", Protocol = ProviderProtocol.OpenAiChatCompletions, Priority = 2 };
        _providers.Providers.AddRange(new[] { ghost, sixty });

        await _viewModel.RefreshAsync();
        _viewModel.SelectedProvider = sixty;
        await _viewModel.ApplyAsync(targetVsCode: true);

        Assert.Equal("Manual", await _settings.GetAsync("routing:mode"));
        Assert.Equal(sixty.Id.ToString(), await _settings.GetAsync("routing:primaryProviderId"));
        Assert.Equal("SixtySix", _viewModel.ActiveProviderName);

        var root = JsonNode.Parse(File.ReadAllText(_integration.VsCodeSettingsPath))!.AsObject();
        var env = root["terminal.integrated.env.windows"]!.AsObject();
        Assert.Equal("http://127.0.0.1:8765", env["ANTHROPIC_BASE_URL"]!.GetValue<string>());
        Assert.False(string.IsNullOrWhiteSpace(env["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>()));
    }

    /// <summary>
    /// O diálogo "Trocar API" também tem de escrever o mapa de modelos. Era o caminho
    /// que o usuário usa: ele trocava a API por ali e o seletor do VS Code continuava
    /// pedindo `claude-opus-5-6` para a Beta, que responde 404.
    /// </summary>
    [Fact]
    public async Task Trocar_API_por_aqui_grava_o_mapa_de_modelos_do_provedor()
    {
        var nex = new Provider
        {
            Name = "Provedor Beta",
            BaseUrl = "https://beta.exemplo.com/v1",
            Protocol = ProviderProtocol.OpenAiChatCompletions,
            Priority = 1,
            PrimaryModel = "claude-sonnet-5.5",
        };
        _providers.Providers.Add(nex);
        await _providers.ReplaceModelsAsync(nex.Id,
            new[] { "claude-opus-5.5", "claude-opus-4.6", "claude-sonnet-5.5", "gpt-6.3-astra" });

        await _viewModel.RefreshAsync();
        _viewModel.SelectedProvider = nex;
        await _viewModel.ApplyAsync(targetVsCode: true);

        var env = JsonNode.Parse(File.ReadAllText(_integration.VsCodeSettingsPath))!
            ["terminal.integrated.env.windows"]!.AsObject();

        Assert.Equal("claude-opus-5.5", env["ANTHROPIC_DEFAULT_OPUS_MODEL"]!.GetValue<string>());
        Assert.Equal("claude-sonnet-5.5", env["ANTHROPIC_DEFAULT_SONNET_MODEL"]!.GetValue<string>());
        Assert.False(env.ContainsKey("ANTHROPIC_MODEL")); // vazaria para o app Claude Desktop
        // A Beta não tem Haiku: a variável não pode aparecer apontando para o nada.
        Assert.False(env.ContainsKey("ANTHROPIC_DEFAULT_HAIKU_MODEL"));
    }

    /// <summary>
    /// O `model` do config.toml tem de acompanhar o provedor escolhido. Sem
    /// ele o Codex usa o padrão dele (gpt-6.3-astra) por cima do provedor — foi
    /// o que aconteceu ao trocar a API por aqui em vez de por Configurações.
    /// </summary>
    [Fact]
    public async Task Trocar_para_VSCode_grava_o_modelo_do_provedor_escolhido()
    {
        var ghost = new Provider
        {
            Name = "Provedor Gama",
            BaseUrl = "https://gama.exemplo.com/v1",
            Protocol = ProviderProtocol.OpenAiChatCompletions,
            PrimaryModel = "claude-opus-5-6",
            Priority = 1,
        };
        _providers.Providers.Add(ghost);

        await _viewModel.RefreshAsync();
        _viewModel.SelectedProvider = ghost;
        await _viewModel.ApplyAsync(targetVsCode: true);

        var toml = File.ReadAllText(_integration.CodexConfigPath);
        Assert.Contains("model = \"claude-opus-5-6\"", toml);
    }

    /// <summary>
    /// "Trocar API" tem de alcançar o app Claude Desktop: enquanto o JSON dele
    /// apontava para o provedor, as sessões do app não passavam pelo gateway — e a
    /// tela dizia que a troca tinha sido feita. O vínculo da origem também sai do
    /// caminho, porque ele vence o modo manual no gateway.
    /// </summary>
    [Fact]
    public async Task Trocar_API_aponta_o_Claude_Desktop_e_limpa_o_vinculo_da_origem()
    {
        Directory.CreateDirectory(_desktop.ConfigDirectory);
        var desktopConfig = Path.Combine(_desktop.ConfigDirectory, "a2806656.json");
        File.WriteAllText(desktopConfig, new JsonObject
        {
            ["inferenceProvider"] = "gateway",
            ["inferenceGatewayBaseUrl"] = "https://provedor-antigo.exemplo.com",
            ["inferenceGatewayApiKey"] = "chave-antiga",
        }.ToJsonString());

        var gama = new Provider
        {
            Name = "Provedor Gama",
            BaseUrl = "https://gama.exemplo.com/v1",
            Protocol = ProviderProtocol.OpenAiChatCompletions,
            Priority = 1,
        };
        _providers.Providers.Add(gama);
        await _credentials.SetKeyAsync(gama.Id, "chave-do-gama");
        // Vínculo antigo da origem: sem apagar, o gateway continuaria nele.
        await _settings.SetAsync("routing:origin:Claude Desktop", gama.Id.ToString());

        await _viewModel.RefreshAsync();
        _viewModel.SelectedProvider = gama;
        await _viewModel.ApplyAllAsync();

        var json = JsonNode.Parse(File.ReadAllText(desktopConfig))!.AsObject();
        // Endereço e chave são os **do provedor escolhido**, não os do gateway local.
        Assert.Equal("https://gama.exemplo.com/v1", json["inferenceGatewayBaseUrl"]!.GetValue<string>());
        Assert.Equal("chave-do-gama", json["inferenceGatewayApiKey"]!.GetValue<string>());
        Assert.Equal(string.Empty, await _settings.GetAsync("routing:origin:Claude Desktop"));
        Assert.Contains("Claude Desktop", _viewModel.Status);
    }

    [Fact]
    public async Task Sem_selecao_nao_altera_nada()
    {
        await _viewModel.ApplyAsync(targetVsCode: true);
        Assert.Contains("Selecione", _viewModel.Status);
        Assert.Null(await _settings.GetAsync("routing:mode"));
    }

    private sealed class InMemoryProviders : IProviderRepository
    {
        public List<Provider> Providers { get; } = new();
        public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Providers);
        public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult(Providers.FirstOrDefault(p => p.Id == id));
        public Task<Provider> AddAsync(Provider provider) { Providers.Add(provider); return Task.FromResult(provider); }
        public Task UpdateAsync(Provider provider) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        private readonly Dictionary<Guid, List<ProviderModel>> _models = new();

        public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId) =>
            Task.FromResult<IReadOnlyList<ProviderModel>>(
                _models.TryGetValue(providerId, out var lista) ? lista : new List<ProviderModel>());
        public Task AddModelAsync(ProviderModel model)
        {
            if (!_models.TryGetValue(model.ProviderId, out var lista)) _models[model.ProviderId] = lista = new();
            lista.Add(model);
            return Task.CompletedTask;
        }
        public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;

        /// <summary>Troca a lista do provedor — é o que o "Buscar" faz de verdade.</summary>
        public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds)
        {
            if (!_models.TryGetValue(providerId, out var lista)) _models[providerId] = lista = new();
            lista.RemoveAll(m => !modelIds.Contains(m.ModelId, StringComparer.OrdinalIgnoreCase));
            foreach (var id in modelIds)
                if (!lista.Any(m => string.Equals(m.ModelId, id, StringComparison.OrdinalIgnoreCase)))
                    lista.Add(new ProviderModel { ProviderId = providerId, ModelId = id, IsEnabled = true });
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryCredentials : ICredentialRepository
    {
        public Dictionary<Guid, string> Keys { get; } = new();
        public Task<string?> GetKeyAsync(Guid providerId) => Task.FromResult(Keys.GetValueOrDefault(providerId));
        public Task SetKeyAsync(Guid providerId, string plainTextKey) { Keys[providerId] = plainTextKey; return Task.CompletedTask; }
        public Task DeleteAsync(Guid providerId) { Keys.Remove(providerId); return Task.CompletedTask; }
    }

    private sealed class InMemorySettings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
    }
}
