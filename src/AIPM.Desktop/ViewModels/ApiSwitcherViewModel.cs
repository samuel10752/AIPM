using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Core.Routing;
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
    private readonly ClaudeDesktopIntegrationService _desktop;
    private readonly ICredentialRepository _credentials;

    private Provider? _selectedProvider;
    private string _status = string.Empty;
    private string _activeProviderName = string.Empty;

    public ApiSwitcherViewModel(
        IProviderRepository providers,
        ISettingsStore settings,
        GatewayKeyProvider keyProvider,
        ClaudeCodeIntegrationService integration,
        ClaudeDesktopIntegrationService desktop,
        ICredentialRepository credentials)
    {
        _providers = providers;
        _settings = settings;
        _keyProvider = keyProvider;
        _integration = integration;
        _desktop = desktop;
        _credentials = credentials;
        ApplyVsCodeCommand = new RelayCommand(async () => await ApplyAsync(targetVsCode: true));
        ApplyClaudeCodeCommand = new RelayCommand(async () => await ApplyAsync(targetVsCode: false));
        ApplyDesktopCommand = new RelayCommand(async () => await ApplyDesktopAsync());
        ApplyAllCommand = new RelayCommand(async () => await ApplyAllAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public ObservableCollection<Provider> Providers { get; } = new();
    public Provider? SelectedProvider { get => _selectedProvider; set => SetProperty(ref _selectedProvider, value); }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string ActiveProviderName { get => _activeProviderName; set => SetProperty(ref _activeProviderName, value); }

    public RelayCommand ApplyVsCodeCommand { get; }
    public RelayCommand ApplyClaudeCodeCommand { get; }
    public RelayCommand ApplyDesktopCommand { get; }
    public RelayCommand ApplyAllCommand { get; }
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
        if (await PrepareAsync() is not { } prepared) return;

        var result = targetVsCode
            ? _integration.ApplyVsCode(prepared.GatewayUrl, prepared.Key, prepared.Model, prepared.Variables)
            : _integration.ApplyClaudeCode(prepared.GatewayUrl, prepared.Key, prepared.Variables);

        // O claude.exe do terminal é a origem "Terminal"; a extensão, "VS Code".
        await FinishAsync(result, targetVsCode ? "VS Code" : ClientOrigin.Other);
    }

    /// <summary>
    /// Aponta o app Claude Desktop para o gateway e o reinicia — com o app aberto
    /// ele regrava o próprio JSON por cima, então gravar sem fechar não vale nada.
    /// </summary>
    public async Task ApplyDesktopAsync()
    {
        if (await PrepareAsync() is not { } prepared) return;

        // Fora da thread da interface: fechar e reabrir o app leva alguns segundos
        // e a janela ficaria travada.
        Status = "Fechando o Claude Desktop, gravando a configuração e reabrindo...";
        // O app Claude Desktop vai direto ao **provedor escolhido**: endereço e chave
        // são os dele. Antes ia para o gateway local e a tela do app mostrava uma URL
        // e uma chave que não eram as do provedor.
        if (await ProviderAccessAsync() is not { } acesso) return;

        Status = "Fechando o Claude Desktop, gravando a configuração e reabrindo...";
        var result = await Task.Run(() => _desktop.ApplyAndRestart(acesso.Url, acesso.Key, acesso.Scheme));
        await FinishAsync(result, "Claude Desktop");
    }

    /// <summary>
    /// Troca a API em tudo: Claude Code, VS Code e o app Claude Desktop (que é
    /// fechado e reaberto para a configuração valer na hora).
    /// </summary>
    public async Task ApplyAllAsync()
    {
        if (await PrepareAsync() is not { } prepared) return;

        var code = _integration.ApplyClaudeCode(prepared.GatewayUrl, prepared.Key, prepared.Variables);
        var vsCode = _integration.ApplyVsCode(prepared.GatewayUrl, prepared.Key, prepared.Model, prepared.Variables);

        // O Claude Desktop por último: ele fecha e reabre o app.
        await ClearOriginBindingAsync("Claude Desktop");
        await ClearOriginBindingAsync("VS Code");
        if (await ProviderAccessAsync() is not { } acessoDesktop)
            return;
        var urlDoProvedor = acessoDesktop.Url;

        Status = "Fechando o Claude Desktop, gravando a configuração e reabrindo...";
        var desktop = await Task.Run(() => _desktop.ApplyAndRestart(acessoDesktop.Url, acessoDesktop.Key, acessoDesktop.Scheme));

        var falhas = new List<string>();
        if (!code.Success) falhas.Add("Claude Code");
        if (!vsCode.Success) falhas.Add("VS Code");
        if (!desktop.Success) falhas.Add("Claude Desktop");

        // A mensagem tem de dizer o que foi gravado em cada lugar: Claude Code e
        // VS Code vão para o gateway; o app Claude Desktop vai para o provedor.
        Status = falhas.Count == 0
            ? $"API ativa: {SelectedProvider!.Name}. Claude Code e VS Code apontam para o gateway "
              + $"({prepared.GatewayUrl}); Claude Desktop aponta para {urlDoProvedor} e foi reiniciado."
            : $"API ativa: {SelectedProvider!.Name}, mas não deu para aplicar em: {string.Join(", ", falhas)}. "
              + desktop.Message;

        await RefreshAsync();
    }

    /// <summary>
    /// Grava o provedor ativo (modo manual) e junta o que as integrações precisam:
    /// endereço do gateway, chave local, modelo e o mapa de famílias do provedor.
    /// </summary>
    private async Task<(string GatewayUrl, string Key, string? Model,
        IReadOnlyList<(string Name, string Value)> Variables)?> PrepareAsync()
    {
        if (SelectedProvider is null)
        {
            Status = "Selecione um provedor primeiro.";
            return null;
        }

        await _settings.SetAsync("routing:mode", RoutingMode.Manual.ToString());
        await _settings.SetAsync("routing:primaryProviderId", SelectedProvider.Id.ToString());

        var key = await _keyProvider.GetOrCreateAsync();
        // O modelo vai junto: o Codex usa o `model` do config.toml e, sem ele,
        // pede o padrão dele (gpt-6.3-astra) por cima do provedor escolhido.
        var model = string.IsNullOrWhiteSpace(SelectedProvider.PrimaryModel) ? null : SelectedProvider.PrimaryModel;

        // E o mapa Opus/Sonnet/Haiku/Fable tem de sair dos modelos **deste** provedor:
        // é ele que faz o seletor do VS Code mandar o nome certo.
        var providerModels = await _providers.GetModelsAsync(SelectedProvider.Id);
        var variables = ProviderModelFamilies.Map(SelectedProvider, providerModels);
        var gatewayUrl = await _settings.GetAsync("gateway:url") is { Length: > 0 } saved
            ? saved
            : "http://127.0.0.1:8765";

        return (gatewayUrl, key, model, variables);
    }

    /// <summary>
    /// Endereço, chave e esquema de autenticação **do provedor selecionado**, que é o
    /// que vai para o app Claude Desktop. A chave é lida do cofre do AIPM e nunca sai
    /// daqui: não é impressa nem devolvida em mensagem de status.
    /// </summary>
    private async Task<(string Url, string Key, string? Scheme)?> ProviderAccessAsync()
    {
        if (SelectedProvider is null)
        {
            Status = "Selecione um provedor primeiro.";
            return null;
        }

        var key = await _credentials.GetKeyAsync(SelectedProvider.Id);
        if (string.IsNullOrWhiteSpace(key))
        {
            Status = $"{SelectedProvider.Name} não tem chave salva. Abra Provedores, salve a chave e tente de novo.";
            return null;
        }

        // O provedor Anthropic fala x-api-key; os compatíveis com OpenAI que já usamos
        // aceitam o mesmo cabeçalho. Deixar o esquema como está evita trocar um valor
        // que o app entende por um palpite nosso.
        var scheme = SelectedProvider.Protocol == ProviderProtocol.AnthropicMessages ? "x-api-key" : null;
        return (SelectedProvider.BaseUrl, key, scheme);
    }

    /// <summary>
    /// Um programa não pode ficar preso a outro provedor: o vínculo por origem vence
    /// o modo manual no gateway, então "usar neste programa" apaga o vínculo dele —
    /// sem isso a tela dizia "trocado" e o gateway continuava no provedor antigo.
    /// </summary>
    private Task ClearOriginBindingAsync(string origin)
        => _settings.SetAsync(ClientOrigin.SettingKey(origin), string.Empty);

    private async Task FinishAsync(IntegrationResult result, string origin)
    {
        if (result.Success) await ClearOriginBindingAsync(origin);
        Status = result.Success
            ? $"API ativa: {SelectedProvider?.Name}. {result.Message}"
            : result.Message;
        await RefreshAsync();
    }
}
