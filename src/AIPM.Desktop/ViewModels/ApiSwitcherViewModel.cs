using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.Services;
using AIPM.Gateway;

namespace AIPM.Desktop.ViewModels;

/// <summary>
/// Troca rápida de API para o VS Code / Claude Code: define o provedor ativo
/// (modo manual) e aponta as ferramentas para o gateway local.
/// </summary>
public sealed class ApiSwitcherViewModel : ObservableObject
{
    private readonly IProviderRepository _providers;
    private readonly ISettingsStore _settings;
    private readonly GatewayKeyProvider _keyProvider;
    private readonly ClaudeCodeIntegrationService _integration;

    private Provider? _selectedProvider;
    private string _status = string.Empty;
    private string _activeProviderName = string.Empty;

    public ApiSwitcherViewModel(
        IProviderRepository providers,
        ISettingsStore settings,
        GatewayKeyProvider keyProvider,
        ClaudeCodeIntegrationService integration)
    {
        _providers = providers;
        _settings = settings;
        _keyProvider = keyProvider;
        _integration = integration;
        ApplyVsCodeCommand = new RelayCommand(async () => await ApplyAsync(targetVsCode: true));
        ApplyClaudeCodeCommand = new RelayCommand(async () => await ApplyAsync(targetVsCode: false));
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public ObservableCollection<Provider> Providers { get; } = new();
    public Provider? SelectedProvider { get => _selectedProvider; set => SetProperty(ref _selectedProvider, value); }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string ActiveProviderName { get => _activeProviderName; set => SetProperty(ref _activeProviderName, value); }

    public RelayCommand ApplyVsCodeCommand { get; }
    public RelayCommand ApplyClaudeCodeCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        Providers.Clear();
        foreach (var provider in await _providers.GetAllAsync())
            if (provider.IsEnabled) Providers.Add(provider);

        var mode = await _settings.GetAsync("routing:mode");
        var primaryId = await _settings.GetAsync("routing:primaryProviderId");
        if (mode == "Manual" && Guid.TryParse(primaryId, out var id))
        {
            var active = Providers.FirstOrDefault(p => p.Id == id);
            ActiveProviderName = active?.Name ?? "(provedor removido)";
        }
        else
        {
            ActiveProviderName = "Automático (por prioridade)";
        }
    }

    /// <summary>
    /// Define o provedor selecionado como ativo (modo manual) e aponta o
    /// VS Code ou o Claude Code para o gateway local.
    /// </summary>
    public async Task ApplyAsync(bool targetVsCode)
    {
        if (SelectedProvider is null)
        {
            Status = "Selecione um provedor primeiro.";
            return;
        }
        await _settings.SetAsync("routing:mode", RoutingMode.Manual.ToString());
        await _settings.SetAsync("routing:primaryProviderId", SelectedProvider.Id.ToString());

        var key = await _keyProvider.GetOrCreateAsync();
        // O modelo vai junto: o Codex usa o `model` do config.toml e, sem ele,
        // pede o padrão dele (gpt-6.3-astra) por cima do provedor escolhido.
        // Só o botão de Configurações passava esse valor; trocar a API por aqui
        // gerava um config.toml sem modelo.
        var model = string.IsNullOrWhiteSpace(SelectedProvider.PrimaryModel) ? null : SelectedProvider.PrimaryModel;

        // E o mapa Opus/Sonnet/Haiku/Fable tem de sair dos modelos **deste** provedor:
        // é ele que faz o seletor do VS Code mandar o nome certo (o provedor chama de
        // `claude-opus-5.5` o que o Claude Code chama de Opus). Sem isto, trocar a API
        // por este diálogo deixava o seletor pedindo nomes que o provedor não tem.
        var providerModels = await _providers.GetModelsAsync(SelectedProvider.Id);
        var modelVariables = ProviderModelFamilies.Map(SelectedProvider, providerModels);
        var gatewayUrl = await _settings.GetAsync("gateway:url") is { Length: > 0 } saved
            ? saved
            : "http://127.0.0.1:8765";

        var result = targetVsCode
            ? _integration.ApplyVsCode(gatewayUrl, key, model, modelVariables)
            : _integration.ApplyClaudeCode(gatewayUrl, key, modelVariables);
        Status = result.Success
            ? $"API ativa: {SelectedProvider.Name}. {result.Message}"
            : result.Message;
        await RefreshAsync();
    }
}
