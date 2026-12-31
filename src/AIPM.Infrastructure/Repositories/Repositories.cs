using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AIPM.Infrastructure.Repositories;

// Cada operação abre o seu próprio AipmDbContext e o devolve no fim.
//
// Antes era um contexto só para o app inteiro: os repositórios são singletons e
// recebiam um AipmDbContext do provedor raiz. Só que o DbContext do EF Core não
// aceita duas operações ao mesmo tempo, e no mesmo instante o gateway atende
// requisições e a janela lê o Dashboard — o que dava "A second operation was
// started on this context instance" e o Dashboard aparecia com 0 provedores e
// 0 requisições depois de ligar o computador. Com um contexto por operação, o
// gateway e a interface não brigam mais pelo mesmo objeto.

public sealed class EfProviderRepository : IProviderRepository
{
    private readonly IDbContextFactory<AipmDbContext> _factory;
    public EfProviderRepository(IDbContextFactory<AipmDbContext> factory) => _factory = factory;

    public async Task<IReadOnlyList<Provider>> GetAllAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.Providers.AsNoTracking().OrderBy(p => p.Priority).ToListAsync();
    }

    public async Task<Provider?> GetByIdAsync(Guid id)
    {
        await using var db = _factory.CreateDbContext();
        return await db.Providers.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
    }

    public async Task<Provider> AddAsync(Provider provider)
    {
        await using var db = _factory.CreateDbContext();
        provider.CreatedAt = DateTimeOffset.UtcNow;
        provider.UpdatedAt = DateTimeOffset.UtcNow;
        db.Providers.Add(provider);
        await db.SaveChangesAsync();
        return provider;
    }

    public async Task UpdateAsync(Provider provider)
    {
        await using var db = _factory.CreateDbContext();
        provider.UpdatedAt = DateTimeOffset.UtcNow;
        // GetAllAsync usa AsNoTracking, então cada leitura devolve instâncias
        // novas. Sem soltar a cópia que o contexto ainda rastreia, o segundo
        // Update da mesma sessão estoura com "another instance with the same key
        // value for {'Id'} is already being tracked" — e o usuário via
        // "Falha ao salvar" ao salvar o mesmo provedor duas vezes.
        var tracked = db.Providers.Local.FirstOrDefault(p => p.Id == provider.Id);
        if (tracked is not null && !ReferenceEquals(tracked, provider))
            db.Entry(tracked).State = EntityState.Detached;

        db.Providers.Update(provider);
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(Guid id)
    {
        await using var db = _factory.CreateDbContext();
        var provider = await db.Providers.FindAsync(id);
        if (provider is not null)
        {
            db.Providers.Remove(provider);
            await db.SaveChangesAsync();
        }
    }

    public async Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId)
    {
        await using var db = _factory.CreateDbContext();
        return await db.ProviderModels.AsNoTracking()
            .Where(m => m.ProviderId == providerId)
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.ModelId)
            .ToListAsync();
    }

    public async Task AddModelAsync(ProviderModel model)
    {
        await using var db = _factory.CreateDbContext();
        model.CreatedAt = DateTimeOffset.UtcNow;
        db.ProviderModels.Add(model);
        await db.SaveChangesAsync();
    }

    public async Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds)
    {
        await using var db = _factory.CreateDbContext();
        var existing = await db.ProviderModels.Where(m => m.ProviderId == providerId).ToListAsync();
        var incoming = modelIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Mantém quem já estava (e o primário) e some com quem o provedor não lista mais.
        db.ProviderModels.RemoveRange(existing.Where(m => !incoming.Contains(m.ModelId, StringComparer.OrdinalIgnoreCase)));
        foreach (var id in incoming)
        {
            if (existing.Any(m => string.Equals(m.ModelId, id, StringComparison.OrdinalIgnoreCase))) continue;
            db.ProviderModels.Add(new ProviderModel { ProviderId = providerId, ModelId = id, IsEnabled = true });
        }
        await db.SaveChangesAsync();
    }

    public async Task SetPrimaryModelAsync(Guid providerId, string modelId)
    {
        await using var db = _factory.CreateDbContext();
        var models = await db.ProviderModels
            .Where(m => m.ProviderId == providerId)
            .ToListAsync();
        foreach (var m in models)
            m.IsPrimary = string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase);
        await db.SaveChangesAsync();
    }
}

public sealed class EfCredentialRepository : ICredentialRepository
{
    private readonly IDbContextFactory<AipmDbContext> _factory;
    private readonly ICredentialProtector _protector;

    public EfCredentialRepository(IDbContextFactory<AipmDbContext> factory, ICredentialProtector protector)
    {
        _factory = factory;
        _protector = protector;
    }

    public async Task<string?> GetKeyAsync(Guid providerId)
    {
        await using var db = _factory.CreateDbContext();
        var credential = await db.ProviderCredentials
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.ProviderId == providerId);
        return credential is null ? null : _protector.Unprotect(credential.EncryptedKey);
    }

    public async Task SetKeyAsync(Guid providerId, string plainTextKey)
    {
        await using var db = _factory.CreateDbContext();
        var existing = await db.ProviderCredentials
            .FirstOrDefaultAsync(c => c.ProviderId == providerId);
        if (existing is null)
        {
            db.ProviderCredentials.Add(new ProviderCredential
            {
                ProviderId = providerId,
                EncryptedKey = _protector.Protect(plainTextKey),
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        }
        else
        {
            existing.EncryptedKey = _protector.Protect(plainTextKey);
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            db.ProviderCredentials.Update(existing);
        }
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(Guid providerId)
    {
        await using var db = _factory.CreateDbContext();
        var existing = await db.ProviderCredentials.FirstOrDefaultAsync(c => c.ProviderId == providerId);
        if (existing is not null)
        {
            db.ProviderCredentials.Remove(existing);
            await db.SaveChangesAsync();
        }
    }
}

public sealed class EfRequestLogRepository : IRequestLogRepository
{
    private readonly IDbContextFactory<AipmDbContext> _factory;
    public EfRequestLogRepository(IDbContextFactory<AipmDbContext> factory) => _factory = factory;

    public async Task AddAsync(RequestLog log)
    {
        await using var db = _factory.CreateDbContext();
        log.RecordedAt = DateTimeOffset.UtcNow;
        db.RequestLogs.Add(log);
        await db.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<RequestLog>> GetRecentAsync(int take = 100)
    {
        await using var db = _factory.CreateDbContext();
        return (await db.RequestLogs.AsNoTracking().ToListAsync())
            .OrderByDescending(l => l.RecordedAt)
            .Take(take)
            .ToList();
    }

    public async Task<IReadOnlyList<RequestLog>> GetByProviderAsync(Guid providerId, int take = 100)
    {
        await using var db = _factory.CreateDbContext();
        return (await db.RequestLogs.AsNoTracking()
                .Where(l => l.ProviderId == providerId)
                .ToListAsync())
            .OrderByDescending(l => l.RecordedAt)
            .Take(take)
            .ToList();
    }

    public async Task<UsageStatistic?> GetUsageAsync(Guid? providerId, DateTimeOffset from, DateTimeOffset to)
    {
        await using var db = _factory.CreateDbContext();
        var query = db.RequestLogs.AsNoTracking()
            .Where(l => l.RecordedAt >= from && l.RecordedAt <= to);
        if (providerId.HasValue) query = query.Where(l => l.ProviderId == providerId.Value);

        var logs = await query.ToListAsync();
        if (logs.Count == 0) return null;

        return new UsageStatistic
        {
            ProviderId = providerId,
            PeriodStart = from,
            PeriodEnd = to,
            RequestCount = logs.Count,
            InputTokens = logs.Sum(l => (long)l.InputTokens),
            OutputTokens = logs.Sum(l => (long)l.OutputTokens),
            FailureCount = logs.Count(l => !l.Success),
            AverageLatencyMs = logs.Count == 0 ? 0 : logs.Average(l => (double)l.DurationMs),
        };
    }
}

public sealed class EfHealthTracker : IHealthTracker
{
    private readonly IDbContextFactory<AipmDbContext> _factory;
    public EfHealthTracker(IDbContextFactory<AipmDbContext> factory) => _factory = factory;

    public async Task<ProviderHealth> GetAsync(Guid providerId)
    {
        await using var db = _factory.CreateDbContext();
        var health = await db.ProviderHealths.AsNoTracking()
            .FirstOrDefaultAsync(h => h.ProviderId == providerId);
        return health ?? new ProviderHealth { ProviderId = providerId };
    }

    public Task RecordSuccessAsync(Guid providerId, long durationMs) => UpdateAsync(providerId, health =>
    {
        health.IsAvailable = true;
        health.LastSuccessAt = DateTimeOffset.UtcNow;
        health.ConsecutiveFailures = 0;
        health.TotalRequests++;
        health.AverageLatencyMs = health.AverageLatencyMs is null
            ? durationMs
            : health.AverageLatencyMs.Value * 0.8 + durationMs * 0.2;
        return Task.CompletedTask;
    });

    public Task RecordFailureAsync(Guid providerId, long durationMs, int? httpStatus) => UpdateAsync(providerId, health =>
    {
        health.IsAvailable = false;
        health.LastFailureAt = DateTimeOffset.UtcNow;
        health.ConsecutiveFailures++;
        health.TotalRequests++;
        health.TotalFailures++;
        health.AverageLatencyMs = health.AverageLatencyMs is null
            ? durationMs
            : health.AverageLatencyMs.Value * 0.8 + durationMs * 0.2;
        return Task.CompletedTask;
    });

    public async Task<bool> IsAvailableAsync(Guid providerId) => (await GetAsync(providerId)).IsAvailable;

    public Task SetCooldownAsync(Guid providerId, DateTimeOffset until) => UpdateAsync(providerId, health =>
    {
        health.CooldownUntil = until;
        return Task.CompletedTask;
    });

    /// <summary>
    /// Lê, altera e grava a saúde do provedor. Uma tentativa de novo quando a linha
    /// nasce em duas requisições ao mesmo tempo: as duas veem "não existe" e as duas
    /// tentam inserir — a segunda esbarra na chave primária, e na segunda tentativa ela
    /// já encontra a linha criada pela primeira.
    /// </summary>
    private async Task UpdateAsync(Guid providerId, Func<ProviderHealth, Task> change)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var db = _factory.CreateDbContext();
            var health = await GetOrCreateAsync(db, providerId);
            await change(health);
            try
            {
                await SaveAsync(db, health);
                return;
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Corrida na criação: tenta de novo com um contexto novo.
            }
        }
    }

    private static async Task<ProviderHealth> GetOrCreateAsync(AipmDbContext db, Guid providerId)
    {
        var health = await db.ProviderHealths.FirstOrDefaultAsync(h => h.ProviderId == providerId);
        if (health is null)
        {
            health = new ProviderHealth { ProviderId = providerId };
            db.ProviderHealths.Add(health);
        }
        return health;
    }

    private static async Task SaveAsync(AipmDbContext db, ProviderHealth health)
    {
        // Entidade nova já está rastreada como Added; só atualiza as existentes.
        if (db.Entry(health).State == EntityState.Added)
            await db.SaveChangesAsync();
        else
        {
            db.ProviderHealths.Update(health);
            await db.SaveChangesAsync();
        }
    }
}

public sealed class EfSettingsStore : ISettingsStore
{
    private readonly IDbContextFactory<AipmDbContext> _factory;
    public EfSettingsStore(IDbContextFactory<AipmDbContext> factory) => _factory = factory;

    public async Task<string?> GetAsync(string key)
    {
        await using var db = _factory.CreateDbContext();
        return await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == key)
            .Select(s => s.Value)
            .FirstOrDefaultAsync();
    }

    public async Task SetAsync(string key, string value)
    {
        await using var db = _factory.CreateDbContext();
        var existing = await db.AppSettings.FirstOrDefaultAsync(s => s.Key == key);
        if (existing is null)
            db.AppSettings.Add(new AppSetting { Key = key, Value = value });
        else
            existing.Value = value;
        await db.SaveChangesAsync();
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAllAsync()
    {
        await using var db = _factory.CreateDbContext();
        return await db.AppSettings.AsNoTracking()
            .ToDictionaryAsync(s => s.Key, s => s.Value);
    }
}
