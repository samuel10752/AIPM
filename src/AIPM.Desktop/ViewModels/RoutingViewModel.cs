using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.Desktop.ViewModels;

/// <summary>Opção de lista suspensa com rótulo e descrição em português.</summary>
public sealed record RoutingOption<T>(T Value, string Label, string Description);

/// <summary>Passo da cadeia de fallback (prévia da ordem em que o gateway tenta os provedores).</summary>
public sealed class FallbackStep
{
    public int Position { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Priority { get; set; }
    public bool IsEnabled { get; set; }
    public string Protocol { get; set; } = string.Empty;
}

/// <summary>Opção da lista de provedores de uma origem (null = seguir a regra geral).</summary>
public sealed record ProviderChoice(Guid? Id, string Label);

/// <summary>
/// Uma origem de requisição (VS Code, app Claude Desktop, terminal) e o provedor que
/// a atende. Sem escolha, a origem segue a regra de roteamento como todo mundo.
/// </summary>
public sealed class OriginBinding : ObservableObject
{
    private Guid? _providerId;

    public OriginBinding(string origin, string description)
    {
        Origin = origin;
        Description = description;
    }

    public string Origin { get; }
    public string Description { get; }

    /// <summary>
    /// Opções do combo. É trocada inteira a cada releitura: limpar e repovoar a
    /// mesma coleção derrubava a seleção e o combo ficava em branco em vez de
    /// mostrar "Mesmo provedor dos demais".
    /// </summary>
    public ObservableCollection<ProviderChoice> Options
    {
        get => _options;
        set => SetProperty(ref _options, value);
    }

    private ObservableCollection<ProviderChoice> _options = new();

    public Guid? ProviderId
    {
        get => _providerId;
        set
        {
            if (SetProperty(ref _providerId, value)) OnPropertyChanged(nameof(Summary));
        }
    }

    public string Summary => Options.FirstOrDefault(o => o.Id == ProviderId)?.Label ?? "Mesmo provedor dos demais";
}

/// <summary>Roteamento: modo (manual/automático), estratégia e tentativas, persistidos em app_settings.</summary>
public sealed class RoutingViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private readonly IProviderRepository _providers;

    private RoutingMode _mode = RoutingMode.Automatic;
    private RoutingStrategy _strategy = RoutingStrategy.Priority;
    private int _maxAttempts = 3;
    private bool _autoFailover = true;
    private string _status = string.Empty;

    public RoutingViewModel(ISettingsStore settings, IProviderRepository providers)
    {
        _settings = settings;
        _providers = providers;
        SaveCommand = new RelayCommand(async () => await SaveAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());

        // Origens que o gateway sabe distinguir (ver ClientIdentity, no gateway).
        Origins = new ObservableCollection<OriginBinding>
        {
            new("VS Code", "Sessões abertas pela extensão do Claude Code no VS Code."),
            new("Claude Desktop", "Sessões abertas dentro do app Claude Desktop."),
            new("Terminal", "`claude` e `codex` digitados num terminal, inclusive o do VS Code."),
            new(AIPM.Core.Routing.ClientOrigin.Other, "Tudo que não dá para identificar (curl, scripts, integrações)."),
        };
    }

    /// <summary>Provedor por programa: quem chama decide para onde vai, sem mexer no modo.</summary>
    public ObservableCollection<OriginBinding> Origins { get; }

    public static IReadOnlyList<RoutingOption<RoutingMode>> ModeOptions { get; } = new[]
    {
        new RoutingOption<RoutingMode>(RoutingMode.Manual, "Manual",
            "Você escolhe o provedor ativo. O gateway usa sempre esse provedor, sem alternar automaticamente."),
        new RoutingOption<RoutingMode>(RoutingMode.Automatic, "Automático",
            "O gateway escolhe o melhor provedor a cada requisição, seguindo a estratégia abaixo e alternando quando um provedor falha."),
    };

    public static IReadOnlyList<RoutingOption<RoutingStrategy>> StrategyOptions { get; } = new[]
    {
        new RoutingOption<RoutingStrategy>(RoutingStrategy.Priority, "Prioridade",
            "Tenta primeiro o provedor com o menor número de prioridade (aba Provedores)."),
        new RoutingOption<RoutingStrategy>(RoutingStrategy.Latency, "Menor latência",
            "Tenta primeiro o provedor com a menor latência média medida nas requisições recentes."),
        new RoutingOption<RoutingStrategy>(RoutingStrategy.Availability, "Primeiro disponível",
            "Tenta primeiro o provedor cujo health check está OK, na ordem de prioridade."),
        new RoutingOption<RoutingStrategy>(RoutingStrategy.Model, "Suporte ao modelo",
            "Tenta primeiro o provedor que suporta o modelo solicitado pela requisição."),
    };

    /// <summary>Valores 1 a 10 para o campo de tentativas.</summary>
    public static IReadOnlyList<int> MaxAttemptsOptions { get; } = Enumerable.Range(1, 10).ToList();

    public RoutingMode Mode
    {
        get => _mode;
        set
        {
            if (SetProperty(ref _mode, value))
            {
                OnPropertyChanged(nameof(IsAutomatic));
                OnPropertyChanged(nameof(ModeDescription));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public RoutingStrategy Strategy
    {
        get => _strategy;
        set
        {
            if (SetProperty(ref _strategy, value))
            {
                OnPropertyChanged(nameof(StrategyDescription));
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    /// <summary>
    /// Troca sozinho quando o provedor ativo cai ou estoura o limite. Vale também no
    /// modo manual: o ativo continua sendo o primeiro, os outros entram como reserva.
    /// </summary>
    public bool AutoFailover
    {
        get => _autoFailover;
        set
        {
            if (SetProperty(ref _autoFailover, value)) OnPropertyChanged(nameof(SummaryText));
        }
    }

    public int MaxAttempts
    {
        get => _maxAttempts;
        set
        {
            if (SetProperty(ref _maxAttempts, value))
                OnPropertyChanged(nameof(SummaryText));
        }
    }

    public string Status { get => _status; set => SetProperty(ref _status, value); }

    public bool IsAutomatic => Mode == RoutingMode.Automatic;

    public string ModeDescription => ModeOptions.First(o => o.Value == Mode).Description;

    public string StrategyDescription => StrategyOptions.First(o => o.Value == Strategy).Description;

    /// <summary>Resumo em linguagem simples da regra que vale agora.</summary>
    public string SummaryText
    {
        get
        {
            var modo = Mode == RoutingMode.Manual ? "manual" : "automático";
            var estrategia = Mode == RoutingMode.Automatic
                ? $" · estratégia: {StrategyOptions.First(o => o.Value == Strategy).Label.ToLowerInvariant()}"
                : string.Empty;
            var troca = AutoFailover
                ? " · troca automática ligada (caiu ou estourou o limite, vai para o próximo)"
                : " · troca automática desligada";
            return $"Modo {modo}{estrategia}{troca} · até {MaxAttempts} tentativa{(MaxAttempts == 1 ? string.Empty : "s")} por requisição.";
        }
    }

    /// <summary>Prévia da ordem de fallback (habilitados primeiro, depois por prioridade).</summary>
    public ObservableCollection<FallbackStep> FallbackChain { get; } = new();

    public bool HasFallbackChain => FallbackChain.Count > 0;

    public RelayCommand SaveCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public async Task LoadAsync()
    {
        if (Enum.TryParse<RoutingMode>(await _settings.GetAsync("routing:mode"), ignoreCase: true, out var m)) Mode = m;
        if (Enum.TryParse<RoutingStrategy>(await _settings.GetAsync("routing:strategy"), ignoreCase: true, out var s)) Strategy = s;
        if (int.TryParse(await _settings.GetAsync("routing:maxAttempts"), out var ma)) MaxAttempts = ma;
        // Ausente = ligada (padrão desde 31/12, quando o usuário pediu a troca automática).
        var autoFailover = await _settings.GetAsync("routing:autoFailover");
        AutoFailover = string.IsNullOrWhiteSpace(autoFailover) || !bool.TryParse(autoFailover, out var af) || af;
        await RefreshChainAsync();

        foreach (var binding in Origins)
        {
            var value = await _settings.GetAsync(AIPM.Core.Routing.ClientOrigin.SettingKey(binding.Origin));
            binding.ProviderId = Guid.TryParse(value, out var providerId) ? providerId : null;
        }
    }

    public async Task RefreshAsync() => await RefreshChainAsync();

    private async Task RefreshChainAsync()
    {
        FallbackChain.Clear();
        OnPropertyChanged(nameof(HasFallbackChain));
        var all = await _providers.GetAllAsync();
        var ordered = all
            .OrderByDescending(p => p.IsEnabled)
            .ThenBy(p => p.Priority)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var p = ordered[i];
            FallbackChain.Add(new FallbackStep
            {
                Position = i + 1,
                Name = p.Name,
                Priority = p.Priority,
                IsEnabled = p.IsEnabled,
                Protocol = p.ProtocolLabel,
            });
        }
        OnPropertyChanged(nameof(HasFallbackChain));

        // Opções do "provedor por programa". A lista é a mesma para todas as origens,
        // com a primeira opção significando "não vincular".
        foreach (var binding in Origins)
        {
            var options = new ObservableCollection<ProviderChoice>
            {
                new(null, "Mesmo provedor dos demais"),
            };
            foreach (var p in ordered.Where(p => p.IsEnabled))
                options.Add(new ProviderChoice(p.Id, p.Name));
            binding.Options = options;
        }
    }

    public async Task SaveAsync()
    {
        if (MaxAttempts is < 1 or > 10)
        {
            Status = "Máximo de tentativas deve ser entre 1 e 10.";
            return;
        }
        await _settings.SetAsync("routing:mode", Mode.ToString());
        await _settings.SetAsync("routing:strategy", Strategy.ToString());
        await _settings.SetAsync("routing:maxAttempts", MaxAttempts.ToString());
        await _settings.SetAsync("routing:autoFailover", AutoFailover.ToString());
        foreach (var binding in Origins)
            await _settings.SetAsync(
                AIPM.Core.Routing.ClientOrigin.SettingKey(binding.Origin),
                binding.ProviderId?.ToString() ?? string.Empty);
        Status = Origins.Any(o => o.ProviderId.HasValue)
            ? "Regra de roteamento salva, com provedor por programa."
            : "Regra de roteamento salva.";
    }
}
