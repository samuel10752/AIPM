using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.Services;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Desktop.Tests;

public class SettingsViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aipm-settings-" + Guid.NewGuid().ToString("N"));
    private readonly InMemorySettings _settings = new();
    private readonly SettingsViewModel _viewModel;

    public SettingsViewModelTests()
    {
        _integration = new ClaudeCodeIntegrationService(
            Path.Combine(_root, "home"), Path.Combine(_root, "appdata"));
        // Chave de registro própria do teste: não toca no Run do usuário.
        _startupKeyPath = $@"Software\AIPM-Testes-{Guid.NewGuid():N}";
        var startup = new StartupService(_startupKeyPath, "AIPM", () => @"C:\fake\AIPM.exe");
        _providers = new InMemoryProviders();
        _viewModel = new SettingsViewModel(new GatewayKeyProvider(_settings), _integration, startup, _settings, _providers,
            new SessionInspector(),
            new ClaudeDesktopIntegrationService(Path.Combine(_root, "localappdata"), () => false, () => null),
            new InMemoryCredentials());
    }

    private readonly InMemoryProviders _providers;

    private sealed class InMemoryCredentials : ICredentialRepository
    {
        public Dictionary<Guid, string> Keys { get; } = new();
        public Task<string?> GetKeyAsync(Guid providerId) => Task.FromResult(Keys.GetValueOrDefault(providerId));
        public Task SetKeyAsync(Guid providerId, string plainTextKey) { Keys[providerId] = plainTextKey; return Task.CompletedTask; }
        public Task DeleteAsync(Guid providerId) { Keys.Remove(providerId); return Task.CompletedTask; }
    }
    private readonly ClaudeCodeIntegrationService _integration;

    private readonly string _startupKeyPath;

    public void Dispose()
    {
        try
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_startupKeyPath, throwOnMissingSubKey: false);
        }
        catch { /* melhor esforço */ }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// "Onde está vinculado" tem de listar todo destino que pode apontar para o
    /// gateway e marcar exatamente os que estão apontando agora.
    /// </summary>
    [Fact]
    public async Task Vinculacao_lista_os_destinos_e_marca_os_que_apontam_para_o_gateway()
    {
        _integration.ApplyVsCode(_viewModel.GatewayUrl, "chave-local-123");
        await _viewModel.RefreshAsync();

        // 5 destinos + o app Claude Desktop, que entrou em 31/12.
        Assert.Equal(6, _viewModel.Bindings.Count);
        Assert.True(_viewModel.Bindings.Single(b => b.Target.Contains("Extensão do Claude Code")).IsLinked);
        Assert.True(_viewModel.Bindings.Single(b => b.Target.Contains("Terminal integrado")).IsLinked);
        Assert.True(_viewModel.Bindings.Single(b => b.Target.Contains("Codex")).IsLinked);
        Assert.False(_viewModel.Bindings.Single(b => b.Target.Contains("Claude Code — CLI")).IsLinked);
        Assert.Contains("3 de 6", _viewModel.BindingsSummary);
    }

    [Fact]
    public async Task Save_url_valida_persiste_e_normaliza()
    {
        _viewModel.GatewayUrl = "http://192.168.0.10:8765/algum/caminho";
        await _viewModel.SaveAsync();

        Assert.Equal("http://192.168.0.10:8765", _viewModel.GatewayUrl);
        Assert.Equal("http://192.168.0.10:8765", await _settings.GetAsync("gateway:url"));
        Assert.Contains("salva", _viewModel.Status);
    }

    [Fact]
    public async Task Save_url_invalida_nao_persiste()
    {
        _viewModel.GatewayUrl = "nao-e-url";
        await _viewModel.SaveAsync();

        Assert.Null(await _settings.GetAsync("gateway:url"));
        Assert.Contains("inválida", _viewModel.Status);
    }

    [Fact]
    public async Task Refresh_restaura_url_salva()
    {
        _settings.Values["gateway:url"] = "http://127.0.0.1:9000";
        await _viewModel.RefreshAsync();

        Assert.Equal("http://127.0.0.1:9000", _viewModel.GatewayUrl);
    }

    /// <summary>
    /// O config.toml do Codex precisa do nome do modelo do provedor principal:
    /// sem ele o Codex manda `gpt-*` e o provedor de terceiro recusa. E não pode
    /// levar `wire_api = "chat"` — o Codex 0.180 dá o arquivo inteiro como
    /// inválido quando vê essa chave.
    /// </summary>
    [Fact]
    public async Task ApplyVsCode_grava_o_modelo_do_provedor_principal_e_sem_wire_api()
    {
        _providers.Providers.Add(new Provider
        {
            Name = "Provedor Alpha",
            BaseUrl = "https://api.exemplo.com",
            Protocol = ProviderProtocol.AnthropicMessages,
            Priority = 10,
            IsEnabled = true,
            PrimaryModel = "claude-sonnet-5-5",
        });

        await _viewModel.ApplyVsCodeAsync();

        var codexConfig = await File.ReadAllTextAsync(Path.Combine(_root, "home", ".codex", "config.toml"));
        Assert.Contains("model = \"claude-sonnet-5-5\"", codexConfig);
        Assert.Contains("base_url = \"http://127.0.0.1:8765/v1\"", codexConfig);

        // A chave precisa ir no cabeçalho: a extensão do ChatGPT não herda as
        // variáveis de claudeCode.environmentVariables, e com env_key o Codex
        // acusa "OPENAI_API_KEY missing" e nunca fala com o gateway.
        Assert.Contains("http_headers = { \"Authorization\" = \"Bearer ", codexConfig);
        Assert.DoesNotContain(
            codexConfig.Split('\n'),
            line => line.TrimStart().StartsWith("env_key", StringComparison.Ordinal));
        // Nenhuma linha ativa com a chave; o comentário que explica o motivo pode existir.
        Assert.DoesNotContain(
            codexConfig.Split('\n'),
            line => line.TrimStart().StartsWith("wire_api", StringComparison.Ordinal));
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

    private sealed class InMemorySettings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
    }
}
