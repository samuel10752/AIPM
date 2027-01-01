using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Desktop.Services;
using AIPM.Gateway;

namespace AIPM.Desktop.ViewModels;

/// <summary>
/// Uma linha do painel "onde está vinculado": quem usa o gateway, em que arquivo
/// isso está gravado e se está apontando para este gateway.
/// </summary>
public sealed record BindingRow(string Target, string Where, bool IsLinked, string Detail)
{
    public string State => IsLinked ? "Vinculado" : "Não vinculado";
}

/// <summary>Configurações: chave local do gateway e integração Claude Code / VS Code.</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly GatewayKeyProvider _keyProvider;
    private readonly ClaudeCodeIntegrationService _integration;
    private readonly StartupService _startup;
    private readonly ISettingsStore _settings;
    private readonly IProviderRepository _providers;
    private readonly SessionInspector _sessions;
    private readonly ClaudeDesktopIntegrationService _desktop;
    private readonly ICredentialRepository _credentials;
    private bool _syncingStartup;
    private string _gatewayUrl = "http://127.0.0.1:8765";
    private string _localKeyMasked = string.Empty;
    private string _status = string.Empty;
    private bool _claudeCodeInstalled;
    private bool _vsCodeInstalled;
    private bool _claudeCodeConfigured;
    private bool _vsCodeConfigured;
    private bool _codexInstalled;
    private bool _codexConfigured;
    private bool _desktopInstalled;
    private bool _desktopConfigured;
    private string _desktopDetail = string.Empty;

    public SettingsViewModel(
        GatewayKeyProvider keyProvider,
        ClaudeCodeIntegrationService integration,
        StartupService startup,
        ISettingsStore settings,
        IProviderRepository providers,
        SessionInspector sessions,
        ClaudeDesktopIntegrationService desktop,
        ICredentialRepository credentials)
    {
        _keyProvider = keyProvider;
        _integration = integration;
        _startup = startup;
        _settings = settings;
        _providers = providers;
        _sessions = sessions;
        _desktop = desktop;
        _credentials = credentials;
        ApplyClaudeCodeCommand = new RelayCommand(async () => await ApplyClaudeCodeAsync());
        RestoreClaudeCodeCommand = new RelayCommand(async () => await RestoreClaudeCodeAsync());
        ApplyVsCodeCommand = new RelayCommand(async () => await ApplyVsCodeAsync());
        RestoreVsCodeCommand = new RelayCommand(async () => await RestoreVsCodeAsync());
        ApplyDesktopCommand = new RelayCommand(async () => await ApplyDesktopAsync());
        RestoreDesktopCommand = new RelayCommand(() => { RestoreDesktop(); return Task.CompletedTask; });
        SaveCommand = new RelayCommand(async () => await SaveAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public string GatewayUrl { get => _gatewayUrl; set => SetProperty(ref _gatewayUrl, value); }
    public string LocalKeyMasked { get => _localKeyMasked; set => SetProperty(ref _localKeyMasked, value); }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public bool ClaudeCodeInstalled { get => _claudeCodeInstalled; set => SetProperty(ref _claudeCodeInstalled, value); }
    public bool VsCodeInstalled { get => _vsCodeInstalled; set => SetProperty(ref _vsCodeInstalled, value); }
    public bool ClaudeCodeConfigured { get => _claudeCodeConfigured; set => SetProperty(ref _claudeCodeConfigured, value); }
    public bool VsCodeConfigured { get => _vsCodeConfigured; set => SetProperty(ref _vsCodeConfigured, value); }
    public bool CodexInstalled { get => _codexInstalled; set => SetProperty(ref _codexInstalled, value); }
    public bool CodexConfigured { get => _codexConfigured; set => SetProperty(ref _codexConfigured, value); }
    public bool DesktopInstalled { get => _desktopInstalled; set => SetProperty(ref _desktopInstalled, value); }
    public bool DesktopConfigured { get => _desktopConfigured; set => SetProperty(ref _desktopConfigured, value); }

    /// <summary>Endereço que o app Claude Desktop usa hoje (pode ser o do provedor).</summary>
    public string DesktopDetail { get => _desktopDetail; set => SetProperty(ref _desktopDetail, value); }

    /// <summary>
    /// Liga/desliga o início automático com o Windows. A gravação no registro é
    /// efeito colateral do binding — não há botão separado.
    /// </summary>
    public bool StartWithWindows
    {
        get => _startWithWindows;
        set
        {
            if (!SetProperty(ref _startWithWindows, value) || _syncingStartup) return;
            var result = value ? _startup.Enable() : _startup.Disable();
            Status = result.Message;
            if (!result.Success) SyncStartupFlag();
        }
    }

    private bool _startWithWindows;

    public RelayCommand ApplyClaudeCodeCommand { get; }
    public RelayCommand RestoreClaudeCodeCommand { get; }
    public RelayCommand ApplyVsCodeCommand { get; }
    public RelayCommand RestoreVsCodeCommand { get; }
    public RelayCommand ApplyDesktopCommand { get; }
    public RelayCommand RestoreDesktopCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        var savedUrl = await _settings.GetAsync("gateway:url");
        if (!string.IsNullOrWhiteSpace(savedUrl)) GatewayUrl = savedUrl;
        var key = await _keyProvider.GetOrCreateAsync();
        LocalKeyMasked = key.Length > 8 ? $"{key[..4]}…{key[^4..]}" : "••••";
        ClaudeCodeInstalled = _integration.IsClaudeCodeInstalled();
        VsCodeInstalled = _integration.IsVsCodeInstalled();
        ClaudeCodeConfigured = _integration.IsClaudeCodeConfigured(GatewayUrl);
        VsCodeConfigured = _integration.IsVsCodeConfigured(GatewayUrl);
        CodexInstalled = _integration.IsCodexInstalled();
        CodexConfigured = _integration.IsCodexConfigured(GatewayUrl);
        DesktopInstalled = _desktop.IsInstalled();
        DesktopConfigured = _desktop.IsConfigured(GatewayUrl);
        DesktopDetail = DesktopDetailText();
        SyncStartupFlag();
        RefreshBindings();
        RefreshSessions();
    }

    /// <summary>
    /// Separa o que está gravado no arquivo do app do que ele está usando de fato.
    /// O arquivo pode dizer uma coisa e o app estar rodando com outra — foi o que
    /// deixou a configuração "aplicada" sem efeito nenhum.
    /// </summary>
    private string DesktopDetailText()
    {
        var saved = _desktop.CurrentGatewayUrl();
        var applied = _desktop.AppliedHost();
        var savedText = saved is null ? "sem provedor configurado no app" : saved;
        if (applied is null) return savedText;
        return savedText == applied
            ? $"{savedText} (em uso pelo app)"
            : $"{savedText} (o app está rodando em {applied})";
    }

    /// <summary>
    /// Onde a API está vinculada, item por item. São cinco destinos diferentes e
    /// até agora só dava para saber olhando arquivo por arquivo no disco.
    /// </summary>
    public void RefreshBindings()
    {
        Bindings.Clear();
        var url = GatewayUrl;

        Bindings.Add(new BindingRow(
            "Claude Code — CLI e aba Code",
            "~/.claude/settings.json",
            _integration.IsClaudeCodeConfigured(url),
            "Variáveis ANTHROPIC_BASE_URL e ANTHROPIC_AUTH_TOKEN no bloco env."));

        Bindings.Add(new BindingRow(
            "Extensão do Claude Code no VS Code",
            "VS Code → claudeCode.environmentVariables",
            _integration.IsVsCodeExtensionConfigured(url),
            "É o que a extensão passa ao claude.exe que ela mesma inicia."));

        Bindings.Add(new BindingRow(
            "Terminal integrado do VS Code",
            "VS Code → terminal.integrated.env.windows",
            _integration.IsVsCodeTerminalConfigured(url),
            "Vale para `claude` e `codex` digitados no terminal do VS Code."));

        Bindings.Add(new BindingRow(
            "Codex / extensão do ChatGPT",
            "~/.codex/config.toml",
            _integration.IsCodexConfigured(url),
            "Bloco [model_providers.aipm] com base_url e http_headers."));

        var desktopRunning = _desktop.IsAppRunning();
        Bindings.Add(new BindingRow(
            "App Claude Desktop",
            "Claude-3p → configLibrary",
            _desktop.IsConfigured(url),
            (_desktop.CurrentGatewayUrl() is { } current
                ? $"Provedor gravado no app: {current}."
                : "O app não tem provedor do tipo gateway configurado.")
            + (_desktop.AppliedHost() is { } inUse ? $" Em uso agora: {inUse}." : string.Empty)
            + (desktopRunning ? " O app está aberto: feche antes de aplicar, senão ele regrava o arquivo." : string.Empty)));

        Bindings.Add(new BindingRow(
            "Início com o Windows",
            _startup.IsMachineLevel ? "HKCU + HKLM → Run (instalador)" : "HKCU → Run",
            _startup.IsEnabled,
            _startup.IsMachineLevel
                ? "O instalador grava a entrada para todos os usuários; o app sobe na bandeja."
                : "Entrada do usuário atual, criada pela caixa \"Abrir junto com o Windows\"."));

        OnPropertyChanged(nameof(BindingsSummary));
    }

    /// <summary>Resumo em uma linha no topo do painel.</summary>
    public string BindingsSummary
    {
        get
        {
            var linked = Bindings.Count(b => b.IsLinked);
            return linked == 0
                ? "Nenhum programa está usando o gateway ainda."
                : $"{linked} de {Bindings.Count} destinos vinculados a {GatewayUrl}.";
        }
    }

    public ObservableCollection<BindingRow> Bindings { get; } = new();

    /// <summary>Sessões abertas agora, com o endpoint que cada uma tem no ambiente.</summary>
    public ObservableCollection<OpenSession> Sessions { get; } = new();

    private bool _hasSessions;
    private string _sessionsSummary = "Nenhuma sessão do Claude Code em execução.";

    public bool HasSessions { get => _hasSessions; set => SetProperty(ref _hasSessions, value); }
    public string SessionsSummary { get => _sessionsSummary; set => SetProperty(ref _sessionsSummary, value); }

    /// <summary>
    /// Relê os processos em execução. É o que responde "qual provedor o VS Code está
    /// usando agora": o arquivo de configuração pode estar certo e o processo que já
    /// estava aberto continuar no endereço antigo.
    /// </summary>
    public void RefreshSessions()
    {
        Sessions.Clear();
        IReadOnlyList<OpenSession> found;
        try
        {
            found = _sessions.FindOpenSessions(GatewayUrl);
        }
        catch (Exception ex)
        {
            SessionsSummary = $"Não foi possível ler os processos: {ex.Message}";
            HasSessions = false;
            return;
        }

        foreach (var session in found) Sessions.Add(session);
        HasSessions = Sessions.Count > 0;

        if (Sessions.Count == 0)
        {
            SessionsSummary = "Nenhuma sessão do Claude Code em execução.";
            return;
        }

        var outside = Sessions.Count(s => !s.UsesGateway);
        SessionsSummary = outside == 0
            ? $"{Sessions.Count} sessões abertas, todas passando pelo gateway."
            : $"{Sessions.Count} sessões abertas · {outside} fora do gateway "
              + "(essas falam direto com o provedor e não aparecem nos logs).";
    }

    /// <summary>Relê do registro o estado do início automático sem disparar a gravação.</summary>
    private void SyncStartupFlag()
    {
        _syncingStartup = true;
        try
        {
            StartWithWindows = _startup.IsEnabled;
        }
        finally { _syncingStartup = false; }
    }

    /// <summary>Valida e salva a URL do gateway (usada nas integrações e no próximo início).</summary>
    public async Task SaveAsync()
    {
        if (!Uri.TryCreate(GatewayUrl.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            Status = "URL inválida. Use http:// ou https:// com host e porta (ex.: http://127.0.0.1:8765).";
            return;
        }
        GatewayUrl = uri.GetLeftPart(UriPartial.Authority);
        await _settings.SetAsync("gateway:url", GatewayUrl);
        Status = $"URL do gateway salva: {GatewayUrl}";
    }

    public async Task ApplyClaudeCodeAsync()
    {
        var key = await _keyProvider.GetOrCreateAsync();
        var result = _integration.ApplyClaudeCode(GatewayUrl, key, await ModelVariablesAsync());
        Status = result.Message + SessionHint();
        await RefreshAsync();
    }

    public Task RestoreClaudeCodeAsync()
    {
        var result = _integration.RestoreClaudeCode();
        Status = result.Message;
        return Task.CompletedTask;
    }

    public async Task ApplyVsCodeAsync()
    {
        var key = await _keyProvider.GetOrCreateAsync();
        var result = _integration.ApplyVsCode(GatewayUrl, key, await PrimaryModelAsync(), await ModelVariablesAsync());
        Status = result.Message + SessionHint();
        await RefreshAsync();
    }

    /// <summary>
    /// Aponta o Claude Desktop para o **provedor ativo** — endereço e chave do
    /// provedor, não o gateway local. É o que o usuário escolhe na aba Provedores /
    /// em Trocar API que precisa chegar na tela de Conexão do app.
    /// </summary>
    public async Task ApplyDesktopAsync()
    {
        var active = await ActiveProviderAsync();
        if (active is null)
        {
            Status = "Cadastre um provedor antes de apontar o Claude Desktop.";
            return;
        }

        var key = await _credentials.GetKeyAsync(active.Id);
        if (string.IsNullOrWhiteSpace(key))
        {
            Status = $"{active.Name} não tem chave salva. Salve a chave em Provedores e tente de novo.";
            return;
        }

        // O provedor Anthropic fala x-api-key; o esquema atual do arquivo é mantido
        // para os demais, em vez de trocar por um palpite.
        var scheme = active.Protocol == AIPM.Core.Entities.ProviderProtocol.AnthropicMessages ? "x-api-key" : null;

        // Fechar e reabrir o app leva alguns segundos: fora da thread da interface.
        Status = "Fechando o Claude Desktop, gravando a configuração e reabrindo...";
        var url = active.BaseUrl;
        var result = await Task.Run(() => _desktop.ApplyAndRestart(url, key, scheme));
        Status = result.Message;
        await RefreshAsync();
    }

    /// <summary>Provedor ativo: o escolhido no roteamento ou o de menor prioridade.</summary>
    private async Task<AIPM.Core.Entities.Provider?> ActiveProviderAsync()
    {
        var providers = await _providers.GetAllAsync();
        var activeId = Guid.TryParse(await _settings.GetAsync("routing:primaryProviderId"), out var parsed)
            ? parsed : Guid.Empty;
        return providers.FirstOrDefault(p => p.Id == activeId)
            ?? providers.Where(p => p.IsEnabled).OrderBy(p => p.Priority).FirstOrDefault();
    }

    public void RestoreDesktop()
    {
        Status = _desktop.Restore().Message;
        _ = RefreshAsync();
    }

    /// <summary>
    /// Aviso que faltava: o arquivo passa a apontar para o gateway na hora, mas o
    /// claude.exe que já está rodando guarda o ambiente com que nasceu. Só uma
    /// sessão nova (ou a janela recarregada) passa a usar o gateway.
    /// </summary>
    private string SessionHint()
    {
        var open = Sessions.Count;
        return open == 0
            ? string.Empty
            : $" Há {open} sessão(ões) do Claude Code já abertas: elas só usam o novo "
              + "endereço depois de reiniciar (no VS Code, \"Developer: Reload Window\").";
    }

    /// <summary>
    /// Modelos do provedor ativo traduzidos para as famílias que o Claude Code conhece
    /// (Opus/Sonnet/Haiku/Fable). Sem isso a extensão do VS Code manda o id da família
    /// da Anthropic e o provedor responde 404 — o gateway até troca o nome, mas a troca
    /// só acontece depois de o provedor dizer que não conhece o modelo.
    /// </summary>
    private async Task<IReadOnlyList<(string Name, string Value)>> ModelVariablesAsync()
    {
        var providers = await _providers.GetAllAsync();
        var activeId = Guid.TryParse(await _settings.GetAsync("routing:primaryProviderId"), out var parsed)
            ? parsed : Guid.Empty;
        var active = providers.FirstOrDefault(p => p.Id == activeId)
            ?? providers.Where(p => p.IsEnabled).OrderBy(p => p.Priority).FirstOrDefault();
        if (active is null) return Array.Empty<(string, string)>();

        var models = await _providers.GetModelsAsync(active.Id);
        return ProviderModelFamilies.Map(active, models);
    }

    /// <summary>
    /// Modelo do provedor de maior prioridade — é o nome que vai para o
    /// `config.toml` do Codex. Sem ele o Codex pede o modelo padrão dele
    /// (`gpt-*`) e o provedor de terceiro recusa.
    /// </summary>
    private async Task<string?> PrimaryModelAsync()
    {
        var providers = await _providers.GetAllAsync();
        return providers
            .Where(p => p.IsEnabled && !string.IsNullOrWhiteSpace(p.PrimaryModel))
            .OrderBy(p => p.Priority)
            .Select(p => p.PrimaryModel)
            .FirstOrDefault();
    }

    public Task RestoreVsCodeAsync()
    {
        var result = _integration.RestoreVsCode();
        Status = result.Message;
        return Task.CompletedTask;
    }
}
