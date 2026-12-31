using AIPM.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace AIPM.Infrastructure.Data;

/// <summary>Contexto EF Core do AIPM (SQLite local).</summary>
public sealed class AipmDbContext : DbContext
{
    public AipmDbContext(DbContextOptions<AipmDbContext> options) : base(options) { }

    public DbSet<Provider> Providers => Set<Provider>();
    public DbSet<ProviderModel> ProviderModels => Set<ProviderModel>();
    public DbSet<ProviderCredential> ProviderCredentials => Set<ProviderCredential>();
    public DbSet<RoutingRule> RoutingRules => Set<RoutingRule>();
    public DbSet<RequestLog> RequestLogs => Set<RequestLog>();
    public DbSet<ProviderHealth> ProviderHealths => Set<ProviderHealth>();
    public DbSet<UsageStatistic> UsageStatistics => Set<UsageStatistic>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<IntegrationProfile> IntegrationProfiles => Set<IntegrationProfile>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Provider>(e =>
        {
            e.HasKey(p => p.Id);
            e.HasIndex(p => p.Priority);
            e.HasMany(p => p.Models).WithOne(m => m.Provider).HasForeignKey(m => m.ProviderId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(p => p.Credentials).WithOne(c => c.Provider).HasForeignKey(c => c.ProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProviderModel>(e =>
        {
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.ProviderId, m.ModelId }).IsUnique();
        });

        modelBuilder.Entity<ProviderCredential>(e =>
        {
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.ProviderId).IsUnique();
        });

        modelBuilder.Entity<RoutingRule>(e => e.HasKey(r => r.Id));
        modelBuilder.Entity<RequestLog>(e =>
        {
            e.HasKey(l => l.Id);
            e.HasIndex(l => l.RecordedAt);
            e.HasIndex(l => l.ProviderId);
        });
        modelBuilder.Entity<ProviderHealth>(e => e.HasKey(h => h.ProviderId));
        modelBuilder.Entity<UsageStatistic>(e => e.HasKey(u => u.Id));
        modelBuilder.Entity<AppSetting>(e => e.HasKey(s => s.Key));
        modelBuilder.Entity<IntegrationProfile>(e => e.HasKey(p => p.Id));
    }
}
