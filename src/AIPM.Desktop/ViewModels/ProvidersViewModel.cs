using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Gateway;
using AIPM.ProviderAdapters;

namespace AIPM.Desktop.ViewModels;

/// <summary>Provedores: cadastro, edição, teste de conexão e remoção.</summary>
public sealed class ProvidersViewModel : ObservableObject
{
    private readonly IProviderRepository _providers;
    private readonly ICredentialRepository _credentials;
    private readonly AdapterFactory _adapters;

    private string _status = string.Empty;
    private string _name = string.Empty;
    private string _baseUrl = string.Empty;
    private ProviderProtocol _protocol = ProviderProtocol.AnthropicMessages;
    private int _priority = 100;
    private string _apiKey = string.Empty;
    private string _primaryModel = string.Empty;
    private bool _revealKey;
    private bool _isBusy;

    /// <summary>Preset de provedor: preenche o formulário com URL, protocolo e modelo prontos.</summary>
    public sealed record ProviderPreset(string Name, string BaseUrl, ProviderProtocol Protocol, string PrimaryModel, int Priority);

    /// <summary>
    /// Presets do painel: as duas APIs públicas que o gateway fala nativamente.
    /// Anthropic usa base sem /v1 (o adaptador acrescenta /v1/messages); OpenAI
    /// usa base com /v1 e o formato Responses. Qualquer outro provedor é digitado
    /// à mão — nada de cliente específico vem embutido no código.
    /// </summary>
    public static readonly IReadOnlyList<ProviderPreset> Presets = new ProviderPreset[]
    {
        new("Anthropic", "https://api.anthropic.com", ProviderProtocol.AnthropicMessages, "claude-sonnet-5-5", 10),
        new("OpenAI", "https://api.openai.com/v1", ProviderProtocol.OpenAiResponses, "gpt-5", 20),
    };

    public ProvidersViewModel(IProviderRepository providers, ICredentialRepository credentials, AdapterFactory adapters)
    {
        _providers = providers;
        _credentials = credentials;
        _adapters = adapters;
        SaveCommand = new RelayCommand(async () => await SaveAsync());
        TestCommand = new RelayCommand(async () => await TestAsync());
        DeleteCommand = new RelayCommand(async () => await DeleteAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
        NewCommand = new RelayCommand(() => { ClearForm(); return Task.CompletedTask; });
        LoadModelsCommand = new RelayCommand(async () => await LoadModelsAsync());
        ApplyAnthropicPresetCommand = new RelayCommand(() => { ApplyPreset(Presets[0]); return Task.CompletedTask; });
        ApplyOpenAiPresetCommand = new RelayCommand(() => { ApplyPreset(Presets[1]); return Task.CompletedTask; });
    }

    public ObservableCollection<Provider> Providers { get; } = new();

    /// <summary>
    /// Modelos que o provedor anunciou em <c>GET /v1/models</c>. É o que o campo
    /// "modelo principal" oferece — antes a lista era um punhado de nomes
    /// digitados à mão, que não batia com o que o provedor aceita.
    /// </summary>
    public ObservableCollection<string> Models { get; } = new();

    public Provider? SelectedProvider { get; set; }

    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string Name { get => _name; set => SetProperty(ref _name, value); }
    public string BaseUrl
    {
        get => _baseUrl;
        set
        {
            if (!SetProperty(ref _baseUrl, value)) return;
            DetectProtocol();
        }
    }

    public ProviderProtocol Protocol
    {
        get => _protocol;
        set
        {
            if (SetProperty(ref _protocol, value)) OnPropertyChanged(nameof(ProtocolHint));
        }
    }

    public int Priority { get => _priority; set => SetProperty(ref _priority, value); }

    public string ApiKey
    {
        get => _apiKey;
        set
        {
            if (!SetProperty(ref _apiKey, value)) return;
            OnPropertyChanged(nameof(KeyHint));
        }
    }

    public string PrimaryModel { get => _primaryModel; set => SetProperty(ref _primaryModel, value); }

    /// <summary>
    /// Troca o campo da chave entre senha (bolinhas) e texto aberto. A chave
    /// cadastrada é carregada do cofre ao selecionar o provedor, então dá para
    /// conferir sem digitar de novo.
    /// </summary>
    public bool RevealKey
    {
        get => _revealKey;
        set
        {
            if (!SetProperty(ref _revealKey, value)) return;
            OnPropertyChanged(nameof(KeyHint));
        }
    }

    /// <summary>Verdadeiro durante teste/busca de modelos, para a tela poder reagir.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    /// <summary>
    /// O que está na caixa da chave, sem imprimir o segredo inteiro quando ele
    /// está escondido: prefixo e sufixo bastam para reconhecer a chave errada.
    /// </summary>
    public string KeyHint => string.IsNullOrWhiteSpace(_apiKey)
        ? "Nenhuma chave salva — cole a chave do provedor e clique em Salvar."
        : _revealKey
            ? "Chave inteira visível — desmarque \"Mostrar\" para esconder."
            : $"Chave: {MaskKey(_apiKey)} — marque \"Mostrar\" para ver inteira.";

    public string ModelsHint => Models.Count == 0
        ? "Nenhum modelo carregado — informe a chave e clique em Buscar."
        : $"{Models.Count} modelo(s) do provedor. Clique em Buscar para atualizar.";

    /// <summary>Esconde o miolo da chave: 6 primeiros e 4 últimos caracteres.</summary>
    public static string MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return string.Empty;
        var value = key.Trim();
        if (value.Length <= 12) return new string('•', value.Length);
        return string.Concat(value.AsSpan(0, 6), new string('•', 8), "…", value.AsSpan(value.Length - 4));
    }

    /// <summary>
    /// Explica o protocolo que o app deduziu da URL. Substitui o campo que o
    /// usuário tinha de escolher: continua visível, mas não é mais uma decisão.
    /// </summary>
    public string ProtocolHint
    {
        get
        {
            var detected = ProtocolLabel(Protocol);
            return Protocol switch
            {
                ProviderProtocol.AnthropicMessages =>
                    $"Detectado: {detected}. URL sem /v1 no fim (ex.: https://api.anthropic.com).",
                ProviderProtocol.OpenAiChatCompletions =>
                    $"Detectado: {detected}. URL com /v1 no fim (ex.: https://api.exemplo.com/v1).",
                ProviderProtocol.OpenAiResponses =>
                    $"Detectado: {detected}. URL com /v1 no fim.",
                _ => $"Detectado: {detected}.",
            };
        }
    }

    /// <summary>
    /// Deduz o protocolo pela URL base. Provedor desconhecido mantém o que já
    /// estava — trocar às cegas mandaria a requisição no formato errado.
    /// </summary>
    private void DetectProtocol()
    {
        var inferred = InferProtocol(_baseUrl);
        if (inferred is { } protocol && protocol != _protocol) Protocol = protocol;
    }

    /// <summary>
    /// Tabela de dedução por host. É o que dispensa o campo "protocolo" nas duas
    /// APIs públicas; o resto dos provedores o usuário escolhe.
    /// </summary>
    public static ProviderProtocol? InferProtocol(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)) return null;
        var url = baseUrl.Trim();

        if (url.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase)) return ProviderProtocol.AnthropicMessages;
        if (url.Contains("openai.com", StringComparison.OrdinalIgnoreCase)) return ProviderProtocol.OpenAiResponses;
        return null;
    }

    private static string ProtocolLabel(ProviderProtocol protocol) => protocol switch
    {
        ProviderProtocol.AnthropicMessages => "Anthropic Messages",
        ProviderProtocol.OpenAiChatCompletions => "OpenAI Chat Completions",
        ProviderProtocol.OpenAiResponses => "OpenAI Responses",
        _ => "HTTP personalizado",
    };

    public RelayCommand SaveCommand { get; }
    public RelayCommand TestCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand NewCommand { get; }
    public RelayCommand LoadModelsCommand { get; }
    public RelayCommand ApplyAnthropicPresetCommand { get; }
    public RelayCommand ApplyOpenAiPresetCommand { get; }

    public async Task RefreshAsync()
    {
        Providers.Clear();
        foreach (var provider in await _providers.GetAllAsync()) Providers.Add(provider);
    }

    public void Edit(Provider provider)
    {
        SelectedProvider = provider;
        Name = provider.Name;
        BaseUrl = provider.BaseUrl;
        Protocol = provider.Protocol;
        Priority = provider.Priority;
        PrimaryModel = provider.PrimaryModel ?? string.Empty;
        ApiKey = string.Empty;
        Models.Clear();
        OnPropertyChanged(nameof(ModelsHint));

        // O rodapé é do provedor que estava aberto antes: sem limpar, ele dizia
        // "Conexão OK no provedor X" logo depois de selecionar outro.
        Status = string.Empty;
    }

    /// <summary>
    /// O que só o banco sabe: a chave salva (decifrada) e os modelos que o
    /// provedor anuncia. Antes a chave aparecia em branco ao selecionar, o que
    /// dava a impressão de que ela tinha se perdido.
    /// </summary>
    public async Task LoadForSelectedAsync()
    {
        if (SelectedProvider is null) return;

        ApiKey = await _credentials.GetKeyAsync(SelectedProvider.Id) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(ApiKey)) await LoadModelsAsync(quiet: true);
    }

    /// <summary>
    /// Pergunta ao provedor quais modelos ele tem. Silencioso quando chamado
    /// pela seleção da linha (o usuário não pediu nada) e falante no botão.
    /// </summary>
    public async Task LoadModelsAsync(bool quiet = false)
    {
        var provider = BuildProvider();
        var key = await ResolveKeyAsync();
        if (string.IsNullOrWhiteSpace(key))
        {
            if (!quiet) Status = "Informe a chave de API para buscar os modelos.";
            return;
        }

        IsBusy = true;
        if (!quiet) Status = $"Buscando modelos em {provider.Name}…";
        try
        {
            var models = await _adapters.For(provider).ListModelsAsync(provider, key);
            Models.Clear();
            foreach (var model in models) Models.Add(model);
            OnPropertyChanged(nameof(ModelsHint));

            // Guarda a lista: é dela que sai o mapa Opus/Sonnet/Haiku/Fable que o AIPM
            // escreve no VS Code, e é ela que o gateway usa na lista de modelos. Sem
            // gravar, o botão "Usar no VS Code" não tinha nome de provedor para pôr.
            if (models.Count > 0)
            {
                try { await _providers.ReplaceModelsAsync(provider.Id, models); }
                catch { /* guardar é bônus: a lista já está na tela */ }
            }

            // No modo silencioso o rodapé fica como está (é o resultado do
            // teste, ou vazio): quem mostra a contagem é o ModelsHint.
            if (!quiet)
            {
                Status = models.Count == 0
                    ? "O provedor respondeu, mas não devolveu nenhum modelo."
                    : $"{models.Count} modelo(s) encontrados em {provider.Name}.";
            }
        }
        catch (Exception ex)
        {
            // ListModelsAsync dos adaptadores OpenAI chama EnsureSuccessStatusCode:
            // chave errada vira exceção, e exceção dentro de comando async void
            // derrubava o app inteiro.
            Status = quiet ? Status : $"Falha ao buscar modelos: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    public async Task SaveAsync()
    {
        var provider = BuildProvider();
        var errors = provider.Validate();
        if (errors.Count > 0) { Status = string.Join(" ", errors); return; }
        var isNew = SelectedProvider is null;
        try
        {
            if (isNew) await _providers.AddAsync(provider);
            else await _providers.UpdateAsync(provider);
            if (!string.IsNullOrWhiteSpace(ApiKey)) await _credentials.SetKeyAsync(provider.Id, ApiKey);
        }
        catch (Exception ex) { Status = $"Falha ao salvar: {ex.Message}"; return; }

        SelectedProvider = provider;
        Status = $"Provedor '{provider.Name}' salvo.";
        await RefreshAsync();
    }

    /// <summary>
    /// Testa o provedor que está no formulário — salvo ou não, com a chave
    /// digitada ou a salva. Tudo dentro de try/catch: o comando é
    /// <c>async void</c>, então uma exceção aqui (chave recusada, DNS, timeout)
    /// subia sem tratamento e derrubava a janela em vez de escrever o motivo.
    /// </summary>
    public async Task TestAsync()
    {
        var provider = BuildProvider();
        var errors = provider.Validate();
        if (errors.Count > 0) { Status = string.Join(" ", errors); return; }

        var key = await ResolveKeyAsync();
        if (string.IsNullOrWhiteSpace(key)) { Status = "Informe a chave de API para testar."; return; }

        IsBusy = true;
        Status = $"Testando {provider.Name} com o modelo {provider.PrimaryModel ?? "(padrão do provedor)"}…";
        try
        {
            var response = await _adapters.For(provider).TestConnectionAsync(provider, key);
            if (response.IsSuccess)
            {
                Status = $"Conexão OK (HTTP {response.StatusCode}) em {provider.Name}.";
                await LoadModelsAsync(quiet: true);
            }
            else
            {
                var body = response.Body ?? string.Empty;
                Status = $"Falha (HTTP {response.StatusCode}): {body[..Math.Min(220, body.Length)]}";
            }
        }
        catch (Exception ex)
        {
            Status = $"Falha ao testar {provider.Name}: {ex.Message}";
        }
        finally { IsBusy = false; }
    }

    /// <summary>Provedor montado a partir do formulário (serve para salvo e para novo).</summary>
    private Provider BuildProvider()
    {
        var provider = SelectedProvider ?? new Provider();
        provider.Name = Name;
        provider.BaseUrl = BaseUrl;
        provider.Protocol = Protocol;
        provider.Priority = Priority;
        provider.PrimaryModel = string.IsNullOrWhiteSpace(PrimaryModel) ? null : PrimaryModel;
        return provider;
    }

    /// <summary>A chave digitada vence; sem ela, vale a que está no cofre DPAPI.</summary>
    private async Task<string> ResolveKeyAsync()
    {
        if (!string.IsNullOrWhiteSpace(ApiKey)) return ApiKey;
        if (SelectedProvider is null) return string.Empty;
        return await _credentials.GetKeyAsync(SelectedProvider.Id) ?? string.Empty;
    }

    public async Task DeleteAsync()
    {
        if (SelectedProvider is null) return;
        await _providers.DeleteAsync(SelectedProvider.Id);
        await _credentials.DeleteAsync(SelectedProvider.Id);
        Status = $"Provedor '{SelectedProvider.Name}' removido.";
        SelectedProvider = null;
        await RefreshAsync();
    }

    /// <summary>Preenche o formulário com um preset (novo provedor, sem chave ainda).</summary>
    public void ApplyPreset(ProviderPreset preset)
    {
        SelectedProvider = null;
        Name = preset.Name;
        BaseUrl = preset.BaseUrl;
        Protocol = preset.Protocol;
        Priority = preset.Priority;
        PrimaryModel = preset.PrimaryModel;
        ApiKey = string.Empty;
        Models.Clear();
        OnPropertyChanged(nameof(ModelsHint));
        Status = $"Preset '{preset.Name}' aplicado — preencha a chave e salve.";
    }

    /// <summary>Limpa o formulário para um novo provedor.</summary>
    public void ClearForm()
    {
        SelectedProvider = null;
        Name = string.Empty;
        BaseUrl = string.Empty;
        Protocol = ProviderProtocol.AnthropicMessages;
        Priority = 100;
        PrimaryModel = string.Empty;
        ApiKey = string.Empty;
        Models.Clear();
        OnPropertyChanged(nameof(ModelsHint));
        Status = string.Empty;
    }
}
