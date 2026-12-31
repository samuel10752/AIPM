using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Routing;
using AIPM.Desktop.ViewModels;
using Xunit;

namespace AIPM.Desktop.Tests;

public class RoutingViewModelTests
{
    [Fact]
    public async Task Provedor_por_programa_e_salvo_e_relido()
    {
        var repo = new FakeProviders();
        var infinite = new Provider { Name = "Provedor Alpha", BaseUrl = "https://api.exemplo.com", Priority = 1 };
        var ghost = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 2 };
        repo.Items.Add(infinite);
        repo.Items.Add(ghost);

        var settings = new Settings();
        var viewModel = new RoutingViewModel(settings, repo);
        await viewModel.LoadAsync();

        var vsCode = viewModel.Origins.Single(o => o.Origin == "VS Code");
        vsCode.ProviderId = ghost.Id;
        await viewModel.SaveAsync();

        Assert.Equal(ghost.Id.ToString(), settings.Values[ClientOrigin.SettingKey("VS Code")]);

        // Outra instância (o app reaberto) lê o mesmo vínculo.
        var relido = new RoutingViewModel(settings, repo);
        await relido.LoadAsync();
        Assert.Equal(ghost.Id, relido.Origins.Single(o => o.Origin == "VS Code").ProviderId);
        Assert.Null(relido.Origins.Single(o => o.Origin == "Claude Desktop").ProviderId);
    }

    [Fact]
    public async Task Limpar_o_vinculo_grava_vazio()
    {
        var repo = new FakeProviders();
        var ghost = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1" };
        repo.Items.Add(ghost);

        var settings = new Settings();
        await settings.SetAsync(ClientOrigin.SettingKey("Terminal"), ghost.Id.ToString());

        var viewModel = new RoutingViewModel(settings, repo);
        await viewModel.LoadAsync();
        viewModel.Origins.Single(o => o.Origin == "Terminal").ProviderId = null;
        await viewModel.SaveAsync();

        Assert.Equal(string.Empty, settings.Values[ClientOrigin.SettingKey("Terminal")]);
    }

    [Fact]
    public async Task Lista_oferece_as_origens_e_a_opcao_de_nao_vincular()
    {
        var repo = new FakeProviders();
        repo.Items.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", IsEnabled = true });

        var viewModel = new RoutingViewModel(new Settings(), repo);
        await viewModel.LoadAsync();

        Assert.Equal(4, viewModel.Origins.Count);
        Assert.Contains(viewModel.Origins, o => o.Origin == "Claude Desktop");
        var vsCode = viewModel.Origins.Single(o => o.Origin == "VS Code");
        Assert.Null(vsCode.Options[0].Id); // "Mesmo provedor dos demais"
        Assert.Equal("Mesmo provedor dos demais", vsCode.Summary);
    }

    [Fact]
    public async Task Troca_automatica_vem_ligada_e_e_salva()
    {
        var repo = new FakeProviders();
        repo.Items.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1" });
        var settings = new Settings();

        var viewModel = new RoutingViewModel(settings, repo);
        await viewModel.LoadAsync();
        Assert.True(viewModel.AutoFailover);            // padrão: ligada
        Assert.Contains("troca automática ligada", viewModel.SummaryText);

        viewModel.AutoFailover = false;
        await viewModel.SaveAsync();
        Assert.Equal("False", settings.Values["routing:autoFailover"]);

        var relido = new RoutingViewModel(settings, repo);
        await relido.LoadAsync();
        Assert.False(relido.AutoFailover);
    }

    /// <summary>
    /// A janela relê o Roteamento ao entrar na aba. Antes disso, cadastrar um provedor
    /// e ir para lá mostrava a fila vazia e os combos sem opção até reiniciar o app.
    /// </summary>
    [Fact]
    public async Task Releitura_pega_provedor_cadastrado_depois()
    {
        var repo = new FakeProviders();
        var settings = new Settings();
        var viewModel = new RoutingViewModel(settings, repo);
        await viewModel.LoadAsync();
        Assert.Empty(viewModel.FallbackChain);

        repo.Items.Add(new Provider { Name = "Provedor Beta", BaseUrl = "https://beta.exemplo.com/v1", IsEnabled = true });
        await viewModel.RefreshAsync();

        Assert.Single(viewModel.FallbackChain);
        var vsCode = viewModel.Origins.Single(o => o.Origin == "VS Code");
        Assert.Contains(vsCode.Options, o => o.Label == "Provedor Beta");
        Assert.Equal("Mesmo provedor dos demais", vsCode.Summary);
    }

    private sealed class FakeProviders : IProviderRepository
    {
        public List<Provider> Items { get; } = new();
        public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Items);
        public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult(Items.FirstOrDefault(p => p.Id == id));
        public Task<Provider> AddAsync(Provider provider) { Items.Add(provider); return Task.FromResult(provider); }
        public Task UpdateAsync(Provider provider) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId)
            => Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        public Task AddModelAsync(ProviderModel model) => Task.CompletedTask;
        public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;
    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds) => Task.CompletedTask;
    }

    private sealed class Settings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync()
            => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
    }
}
