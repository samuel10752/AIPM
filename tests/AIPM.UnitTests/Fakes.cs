using AIPM.Core.Contracts;
using AIPM.Core.Entities;

namespace AIPM.UnitTests.Fakes;

/// <summary>Health tracker em memória para testes.</summary>
public sealed class InMemoryHealthTracker : IHealthTracker
{
    private readonly Dictionary<Guid, ProviderHealth> _health = new();

    public ProviderHealth Get(Guid providerId) =>
        _health.TryGetValue(providerId, out var h) ? h : new ProviderHealth { ProviderId = providerId };

    public Task<ProviderHealth> GetAsync(Guid providerId) => Task.FromResult(Get(providerId));

    public Task RecordSuccessAsync(Guid providerId, long durationMs)
    {
        var h = Get(providerId);
        h.IsAvailable = true;
        h.LastSuccessAt = DateTimeOffset.UtcNow;
        h.ConsecutiveFailures = 0;
        h.TotalRequests++;
        h.AverageLatencyMs = h.AverageLatencyMs is null
            ? durationMs
            : h.AverageLatencyMs.Value * 0.8 + durationMs * 0.2;
        _health[providerId] = h;
        return Task.CompletedTask;
    }

    public Task RecordFailureAsync(Guid providerId, long durationMs, int? httpStatus)
    {
        var h = Get(providerId);
        h.IsAvailable = false;
        h.LastFailureAt = DateTimeOffset.UtcNow;
        h.ConsecutiveFailures++;
        h.TotalRequests++;
        h.TotalFailures++;
        h.AverageLatencyMs = h.AverageLatencyMs is null
            ? durationMs
            : h.AverageLatencyMs.Value * 0.8 + durationMs * 0.2;
        _health[providerId] = h;
        return Task.CompletedTask;
    }

    public Task<bool> IsAvailableAsync(Guid providerId) => Task.FromResult(Get(providerId).IsAvailable);

    public Task SetCooldownAsync(Guid providerId, DateTimeOffset until)
    {
        var h = Get(providerId);
        h.CooldownUntil = until;
        _health[providerId] = h;
        return Task.CompletedTask;
    }
}

/// <summary>Repositório de provedores em memória.</summary>
public sealed class InMemoryProviderRepository : IProviderRepository
{
    private readonly List<Provider> _providers = new();
    private readonly Dictionary<Guid, List<ProviderModel>> _models = new();

    public void Seed(Provider provider) => _providers.Add(provider);

    public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(_providers.ToList());

    public Task<Provider?> GetByIdAsync(Guid id) =>
        Task.FromResult(_providers.FirstOrDefault(p => p.Id == id));

    public Task<Provider> AddAsync(Provider provider)
    {
        _providers.Add(provider);
        return Task.FromResult(provider);
    }

    public Task UpdateAsync(Provider provider)
    {
        var idx = _providers.FindIndex(p => p.Id == provider.Id);
        if (idx >= 0) _providers[idx] = provider;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id)
    {
        _providers.RemoveAll(p => p.Id == id);
        _models.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId) =>
        Task.FromResult<IReadOnlyList<ProviderModel>>(
            _models.TryGetValue(providerId, out var list) ? list.ToList() : new List<ProviderModel>());

    public Task AddModelAsync(ProviderModel model)
    {
        if (!_models.TryGetValue(model.ProviderId, out var list))
            _models[model.ProviderId] = list = new List<ProviderModel>();
        list.Add(model);
        return Task.CompletedTask;
    }

    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds)
    {
        if (!_models.TryGetValue(providerId, out var list)) { list = new List<ProviderModel>(); _models[providerId] = list; }
        list.RemoveAll(m => !modelIds.Contains(m.ModelId, StringComparer.OrdinalIgnoreCase));
        foreach (var id in modelIds)
            if (!list.Any(m => string.Equals(m.ModelId, id, StringComparison.OrdinalIgnoreCase)))
                list.Add(new ProviderModel { ProviderId = providerId, ModelId = id, IsEnabled = true });
        return Task.CompletedTask;
    }

    public Task SetPrimaryModelAsync(Guid providerId, string modelId)
    {
        if (!_models.TryGetValue(providerId, out var list)) return Task.CompletedTask;
        foreach (var m in list) m.IsPrimary = string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
        return Task.CompletedTask;
    }
}

/// <summary>Repositório de logs em memória.</summary>
public sealed class InMemoryLogRepository : IRequestLogRepository
{
    public List<RequestLog> Logs { get; } = new();

    public Task AddAsync(RequestLog log)
    {
        Logs.Add(log);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100) =>
        Task.FromResult<IReadOnlyList<RequestLog>>(Logs.OrderByDescending(l => l.RecordedAt).Take(take).ToList());

    public Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100) =>
        Task.FromResult<IReadOnlyList<RequestLog>>(
            Logs.Where(l => l.ProviderId == providerId).OrderByDescending(l => l.RecordedAt).Take(take).ToList());

    public Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to) =>
        Task.FromResult<UsageStatistic?>(null);
}

/// <summary>app_settings em memória, para testar o vínculo de provedor por origem.</summary>
public sealed class InMemorySettings : ISettingsStore
{
    public Dictionary<string, string> Values { get; } = new();

    public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));

    public Task SetAsync(string key, string value)
    {
        Values[key] = value;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, string>> GetAllAsync()
        => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
}

/// <summary>Memória de nomes de modelo por provedor (a Beta chama o Opus de "sonnet-5.5").</summary>
public sealed class InMemoryModelAliasStore : AIPM.Core.Routing.IModelAliasStore
{
    public Dictionary<(Guid ProviderId, string Model), string> Aliases { get; } = new();

    public Task<string?> GetAsync(Guid providerId, string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel)) return Task.FromResult<string?>(null);
        return Task.FromResult(Aliases.GetValueOrDefault((providerId, requestedModel.Trim().ToLowerInvariant())));
    }

    public Task RememberAsync(Guid providerId, string? requestedModel, string providerModel)
    {
        if (!string.IsNullOrWhiteSpace(requestedModel))
            Aliases[(providerId, requestedModel.Trim().ToLowerInvariant())] = providerModel;
        return Task.CompletedTask;
    }
}
