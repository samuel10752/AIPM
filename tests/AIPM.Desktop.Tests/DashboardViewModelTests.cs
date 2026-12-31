using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Desktop.Tests;

public class DashboardViewModelTests
{
    [Fact]
    public async Task Refresh_sem_gateway_responde_offline_e_conta_provedores()
    {
        var providers = new InMemoryProviders();
        providers.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Protocol = ProviderProtocol.OpenAiChatCompletions, Priority = 1 });
        providers.Providers.Add(new Provider { Name = "SixtySix", BaseUrl = "https://sixtysix.online/v1", Protocol = ProviderProtocol.OpenAiChatCompletions, Priority = 2 });
        var settings = new InMemorySettings();
        var vm = new DashboardViewModel(providers, new InMemoryHealth(), new InMemoryLogs(),
            new GatewayKeyProvider(settings), gatewayUrl: "http://127.0.0.1:9");

        await vm.RefreshAsync();

        Assert.False(vm.GatewayRunning);
        Assert.Equal("Gateway offline", vm.GatewayStatusText);
        Assert.Equal(2, vm.ProviderCount);
        Assert.True(vm.HasProviders);
        Assert.Equal(2, vm.HealthRows.Count);
    }

    [Fact]
    public async Task Refresh_sem_provedores_marca_sem_provedores()
    {
        var settings = new InMemorySettings();
        var vm = new DashboardViewModel(new InMemoryProviders(), new InMemoryHealth(), new InMemoryLogs(),
            new GatewayKeyProvider(settings), gatewayUrl: "http://127.0.0.1:9");

        await vm.RefreshAsync();

        Assert.Equal(0, vm.ProviderCount);
        Assert.False(vm.HasProviders);
        Assert.Empty(vm.HealthRows);
    }

    private sealed class InMemoryProviders : IProviderRepository
    {
        public List<Provider> Providers { get; } = new();
        public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Providers);
        public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult(Providers.FirstOrDefault(p => p.Id == id));
        public Task<Provider> AddAsync(Provider provider) { Providers.Add(provider); return Task.FromResult(provider); }
        public Task UpdateAsync(Provider provider) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId) => Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        public Task AddModelAsync(ProviderModel model) => Task.CompletedTask;
        public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;
    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds) => Task.CompletedTask;
    }

    private sealed class InMemoryHealth : IHealthTracker
    {
        public Task<ProviderHealth> GetAsync(Guid providerId) => Task.FromResult(new ProviderHealth { ProviderId = providerId });
        public Task RecordSuccessAsync(Guid providerId, long durationMs) => Task.CompletedTask;
        public Task RecordFailureAsync(Guid providerId, long durationMs, int? httpStatus) => Task.CompletedTask;
        public Task<bool> IsAvailableAsync(Guid providerId) => Task.FromResult(true);
        public Task SetCooldownAsync(Guid providerId, DateTimeOffset until) => Task.CompletedTask;
    }

    private sealed class InMemoryLogs : IRequestLogRepository
    {
        public Task AddAsync(RequestLog log) => Task.CompletedTask;
        public Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100) => Task.FromResult<IReadOnlyList<RequestLog>>(Array.Empty<RequestLog>());
        public Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100) => Task.FromResult<IReadOnlyList<RequestLog>>(Array.Empty<RequestLog>());
        public Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to) => Task.FromResult<UsageStatistic?>(null);
    }

    private sealed class InMemorySettings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
    }
}
