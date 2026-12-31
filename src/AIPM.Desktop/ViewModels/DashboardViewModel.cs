using System.Collections.ObjectModel;
using System.Net.Http;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Gateway;

namespace AIPM.Desktop.ViewModels;

/// <summary>Dashboard: status do gateway, chave local e saúde dos provedores.</summary>
public sealed class DashboardViewModel : ObservableObject
{
    private readonly IProviderRepository _providers;
    private readonly IHealthTracker _health;
    private readonly IRequestLogRepository _logs;
    private readonly GatewayKeyProvider _keyProvider;

    private bool _gatewayRunning;
    private string _localKeyMasked = string.Empty;
    private long _totalRequests;
    private long _totalFailures;
    private int _providerCount;
    private string _error = string.Empty;
    private readonly string _gatewayUrl;

    public DashboardViewModel(IProviderRepository providers, IHealthTracker health, IRequestLogRepository logs, GatewayKeyProvider keyProvider, string gatewayUrl = "http://127.0.0.1:8765")
    {
        _providers = providers;
        _health = health;
        _logs = logs;
        _keyProvider = keyProvider;
        _gatewayUrl = gatewayUrl;
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public bool GatewayRunning { get => _gatewayRunning; set => SetProperty(ref _gatewayRunning, value); }
    public string GatewayStatusText => GatewayRunning ? "Gateway online" : "Gateway offline";
    public int ProviderCount { get => _providerCount; set => SetProperty(ref _providerCount, value); }
    public bool HasProviders => ProviderCount > 0;
    public string LocalKeyMasked { get => _localKeyMasked; set => SetProperty(ref _localKeyMasked, value); }
    public long TotalRequests { get => _totalRequests; set => SetProperty(ref _totalRequests, value); }
    public long TotalFailures { get => _totalFailures; set => SetProperty(ref _totalFailures, value); }
    public ObservableCollection<ProviderHealthRow> HealthRows { get; } = new();
    public RelayCommand RefreshCommand { get; }

    /// <summary>Motivo da última falha ao ler o banco; vazio quando deu tudo certo.</summary>
    public string Error { get => _error; private set { if (SetProperty(ref _error, value)) OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrWhiteSpace(Error);

    public sealed record ProviderHealthRow(string Name, bool Available, CircuitState Circuit, int ConsecutiveFailures, double? LatencyMs);

    public async Task RefreshAsync()
    {
        try
        {
            var key = await _keyProvider.GetOrCreateAsync();
            LocalKeyMasked = key.Length > 8 ? $"{key[..4]}…{key[^4..]}" : "••••";
            GatewayRunning = await CheckGatewayAsync();
            OnPropertyChanged(nameof(GatewayStatusText));

            var providers = await _providers.GetAllAsync();
            ProviderCount = providers.Count;
            OnPropertyChanged(nameof(HasProviders));
            HealthRows.Clear();
            foreach (var provider in providers)
            {
                var h = await _health.GetAsync(provider.Id);
                HealthRows.Add(new ProviderHealthRow(provider.Name, h.IsAvailable, h.CircuitState, h.ConsecutiveFailures, h.AverageLatencyMs));
            }
            var recent = await _logs.GetRecentAsync(1000);
            TotalRequests = recent.Count;
            TotalFailures = recent.Count(l => !l.Success);
            Error = string.Empty;
        }
        catch (Exception ex)
        {
            // Um erro aqui já deixou a tela mostrando 0 provedores e 0 requisições como
            // se o banco estivesse vazio. Agora o número antigo fica e o motivo aparece.
            Serilog.Log.Error(ex, "Falha ao ler os dados do Dashboard");
            Error = ex.Message;
        }
    }

    /// <summary>Confere se o gateway local responde em /health.</summary>
    private async Task<bool> CheckGatewayAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await client.GetAsync($"{_gatewayUrl.TrimEnd('/')}/health");
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
