using System.Collections.ObjectModel;
using System.Windows.Threading;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.Desktop.ViewModels;

/// <summary>Logs: últimas requisições ao gateway.</summary>
public sealed class LogsViewModel : ObservableObject
{
    private readonly IRequestLogRepository _logs;
    private readonly DispatcherTimer _timer;

    public LogsViewModel(IRequestLogRepository logs)
    {
        _logs = logs;
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());

        // A aba ficava parada no que existia quando foi aberta: quem mandava uma
        // mensagem nova não via linha nenhuma e concluía que o gateway não recebeu.
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public ObservableCollection<RequestLog> Entries { get; } = new();
    public RelayCommand RefreshCommand { get; }

    private bool _hasEntries;
    private string _summary = "Carregando…";
    private Guid? _topId;
    private bool _refreshing;

    /// <summary>Mostra a tabela só quando há linha; senão a tela explica o vazio.</summary>
    public bool HasEntries { get => _hasEntries; set => SetProperty(ref _hasEntries, value); }

    /// <summary>Resumo curto no topo: quantas requisições e quantas falharam.</summary>
    public string Summary { get => _summary; set => SetProperty(ref _summary, value); }

    /// <summary>Liga a releitura periódica enquanto a aba está aberta.</summary>
    public void StartAutoRefresh()
    {
        if (!_timer.IsEnabled) _timer.Start();
    }

    /// <summary>Desliga quando o usuário sai da aba — não faz sentido ler em segundo plano.</summary>
    public void StopAutoRefresh() => _timer.Stop();

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var recent = await _logs.GetRecentAsync(200);

            // Sem novidade na ponta, não mexe na coleção: recriar 200 linhas a cada
            // quatro segundos faria a grade piscar e perder a seleção.
            var top = recent.Count > 0 ? recent[0].Id : (Guid?)null;
            if (top == _topId && Entries.Count == recent.Count)
            {
                UpdateSummary();
                return;
            }
            _topId = top;

            Entries.Clear();
            foreach (var log in recent) Entries.Add(log);
            UpdateSummary();
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void UpdateSummary()
    {
        HasEntries = Entries.Count > 0;
        var failures = Entries.Count(e => !e.Success);
        Summary = Entries.Count == 0
            ? "Nenhuma requisição registrada ainda."
            : failures == 0
                ? $"{Entries.Count} requisições · nenhuma falha · atualizado às {DateTime.Now:HH:mm:ss}"
                : $"{Entries.Count} requisições · {failures} com falha · atualizado às {DateTime.Now:HH:mm:ss}";
    }
}
