using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.ViewModels;
using Xunit;

namespace AIPM.Desktop.Tests;

public class LogsViewModelTests
{
    [Fact]
    public async Task Releitura_sem_novidade_nao_recria_as_linhas()
    {
        var logs = new MutableLogs();
        logs.Lines.Add(Line("Provedor Alpha"));
        var viewModel = new LogsViewModel(logs);
        await viewModel.RefreshAsync();
        var first = viewModel.Entries[0];

        await viewModel.RefreshAsync(); // nada mudou na ponta

        Assert.Same(first, viewModel.Entries[0]);
    }

    [Fact]
    public async Task Requisicao_nova_aparece_na_releitura()
    {
        var logs = new MutableLogs();
        logs.Lines.Add(Line("Provedor Alpha"));
        var viewModel = new LogsViewModel(logs);
        await viewModel.RefreshAsync();

        logs.Lines.Insert(0, Line("Provedor Beta"));
        await viewModel.RefreshAsync();

        Assert.Equal(2, viewModel.Entries.Count);
        Assert.Equal("Provedor Beta", viewModel.Entries[0].ProviderName);
    }

    [Fact]
    public async Task Resumo_conta_as_falhas()
    {
        var logs = new MutableLogs();
        logs.Lines.Add(Line("Provedor Alpha"));
        var failed = Line("Provedor Beta");
        failed.Success = false;
        logs.Lines.Add(failed);

        var viewModel = new LogsViewModel(logs);
        await viewModel.RefreshAsync();

        Assert.True(viewModel.HasEntries);
        Assert.Contains("2 requisições", viewModel.Summary);
        Assert.Contains("1 com falha", viewModel.Summary);
    }

    [Fact]
    public async Task Sem_requisicao_a_tela_explica_o_vazio()
    {
        var viewModel = new LogsViewModel(new MutableLogs());
        await viewModel.RefreshAsync();

        Assert.False(viewModel.HasEntries);
        Assert.Contains("Nenhuma requisição", viewModel.Summary);
    }

    [Fact]
    public void Data_do_log_e_mostrada_em_horario_local()
    {
        // Gravado em UTC; a grade mostra o horário da máquina.
        var utc = new DateTimeOffset(2026, 12, 31, 2, 41, 10, TimeSpan.Zero);
        var line = Line("Provedor Alpha");
        line.RecordedAt = utc;

        Assert.Equal(utc.ToLocalTime(), line.RecordedAtLocal);
    }

    private static RequestLog Line(string provider) => new()
    {
        ProviderName = provider,
        Model = "claude-opus-5-5",
        HttpStatus = 200,
        Success = true,
    };

    private sealed class MutableLogs : IRequestLogRepository
    {
        public List<RequestLog> Lines { get; } = new();

        public Task AddAsync(RequestLog log) { Lines.Insert(0, log); return Task.CompletedTask; }

        public Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100)
            => Task.FromResult<IReadOnlyList<RequestLog>>(Lines.Take(take).ToList());

        public Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100)
            => Task.FromResult<IReadOnlyList<RequestLog>>(Lines.Take(take).ToList());

        public Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to)
            => Task.FromResult<UsageStatistic?>(null);
    }
}
