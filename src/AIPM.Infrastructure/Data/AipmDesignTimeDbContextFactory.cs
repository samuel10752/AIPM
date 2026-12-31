using AIPM.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AIPM.Infrastructure.Data;

/// <summary>Fábrica de design-time para as ferramentas EF Core (dotnet ef).</summary>
public sealed class AipmDesignTimeDbContextFactory : IDesignTimeDbContextFactory<AipmDbContext>
{
    public AipmDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite("Data Source=aipm-designtime.db")
            .Options;
        return new AipmDbContext(options);
    }
}
