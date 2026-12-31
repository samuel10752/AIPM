using System.Collections.ObjectModel;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.Desktop.ViewModels;

/// <summary>Monitoramento: uso recente (requisições, tokens, falhas) por provedor.</summary>
public sealed class MonitoringViewModel : ObservableObject
{
    private readonly IRequestLogRepository _logs;
    private long _totalRequests;
    private long _totalInputTokens;
    private long _totalOutputTokens;
    private long _failures;

    public MonitoringViewModel(IRequestLogRepository logs)
    {
        _logs = logs;
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public long TotalRequests { get => _totalRequests; set => SetProperty(ref _totalRequests, value); }
    public long TotalInputTokens { get => _totalInputTokens; set => SetProperty(ref _totalInputTokens, value); }
    public long TotalOutputTokens { get => _totalOutputTokens; set => SetProperty(ref _totalOutputTokens, value); }
    public long Failures { get => _failures; set => SetProperty(ref _failures, value); }
    public ObservableCollection<ProviderUsageRow> UsageByProvider { get; } = new();
    public RelayCommand RefreshCommand { get; }

    private bool _hasUsage;

    /// <summary>Falso enquanto não houve requisição: a tela mostra o estado vazio.</summary>
    public bool HasUsage { get => _hasUsage; set => SetProperty(ref _hasUsage, value); }

    public sealed record ProviderUsageRow(string Provider, long Requests, long InputTokens, long OutputTokens, long Failures);

    public async Task RefreshAsync()
    {
        var recent = await _logs.GetRecentAsync(1000);
        TotalRequests = recent.Count;
        TotalInputTokens = recent.Sum(l => (long)l.InputTokens);
        TotalOutputTokens = recent.Sum(l => (long)l.OutputTokens);
        Failures = recent.Count(l => !l.Success);
        UsageByProvider.Clear();
        foreach (var group in recent.GroupBy(l => l.ProviderName ?? "(sem provedor)"))
        {
            UsageByProvider.Add(new ProviderUsageRow(
                group.Key,
                group.Count(),
                group.Sum(l => (long)l.InputTokens),
                group.Sum(l => (long)l.OutputTokens),
                group.Count(l => !l.Success)));
        }
        HasUsage = UsageByProvider.Count > 0;
    }
}
