using AIPM.Core.Entities;
using AIPM.Infrastructure.Data;
using AIPM.Infrastructure.Repositories;
using AIPM.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AIPM.IntegrationTests;

/// <summary>Testes de persistência SQLite + DPAPI (banco temporário por teste).</summary>
public sealed class InfrastructureTests : IDisposable
{
    private readonly string _dbPath;
    private readonly ServiceProvider _services;
    private readonly List<IServiceScope> _scopes = new();

    public InfrastructureTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"aipm-test-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        // Mesma forma que o app usa: fábrica de contexto, um contexto por operação.
        services.AddDbContextFactory<AipmDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddScoped<AipmDbContext>(sp =>
            sp.GetRequiredService<IDbContextFactory<AipmDbContext>>().CreateDbContext());
        services.AddSingleton<AIPM.Core.Contracts.ICredentialProtector, DpapiCredentialProtector>();
        services.AddScoped<AIPM.Core.Contracts.IProviderRepository, EfProviderRepository>();
        services.AddScoped<AIPM.Core.Contracts.ICredentialRepository, EfCredentialRepository>();
        services.AddScoped<AIPM.Core.Contracts.IRequestLogRepository, EfRequestLogRepository>();
        services.AddScoped<AIPM.Core.Contracts.IHealthTracker, EfHealthTracker>();
        services.AddScoped<AIPM.Core.Contracts.ISettingsStore, EfSettingsStore>();
        _services = services.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AipmDbContext>();
        db.Database.Migrate();
    }

    public void Dispose()
    {
        foreach (var scope in _scopes) scope.Dispose();
        _scopes.Clear();
        _services.Dispose();
        // O pool de DbContext pode segurar o arquivo; tenta remover, sem falhar o teste.
        // ClearAllPools devolve as conexões SQLite — sem isso o Delete falhava calado e os
        // `aipm-test-*.db` ficavam no Temp.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch (IOException) { }
    }

    private T Resolve<T>() where T : notnull
    {
        var scope = _services.CreateScope();
        _scopes.Add(scope);
        return scope.ServiceProvider.GetRequiredService<T>();
    }

    [Fact]
    public async Task Provedor_persiste_e_recupera()
    {
        var repo = Resolve<AIPM.Core.Contracts.IProviderRepository>();
        var provider = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 };
        await repo.AddAsync(provider);

        var loaded = await repo.GetByIdAsync(provider.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Provedor Gama", loaded.Name);
        Assert.Equal(1, loaded.Priority);
    }

    /// <summary>
    /// Salvar o mesmo provedor duas vezes na mesma sessão estourava com
    /// "another instance with the same key value for {'Id'} is already being
    /// tracked": GetAllAsync é AsNoTracking, então cada leitura traz uma
    /// instância nova e o Update anexava as duas ao mesmo contexto.
    /// </summary>
    [Fact]
    public async Task Salvar_o_mesmo_provedor_duas_vezes_nao_estoura()
    {
        var repo = Resolve<AIPM.Core.Contracts.IProviderRepository>();
        var provider = new Provider { Name = "Provedor Alpha", BaseUrl = "https://api.exemplo.com", Priority = 10 };
        await repo.AddAsync(provider);

        var primeiraLeitura = await repo.GetByIdAsync(provider.Id);
        Assert.NotNull(primeiraLeitura);
        primeiraLeitura.BaseUrl = "https://api.exemplo.invalid";
        await repo.UpdateAsync(primeiraLeitura);

        var segundaLeitura = await repo.GetByIdAsync(provider.Id);
        Assert.NotNull(segundaLeitura);
        segundaLeitura.BaseUrl = "https://api.exemplo.com";
        await repo.UpdateAsync(segundaLeitura);   // aqui estourava

        var recarregado = await repo.GetByIdAsync(provider.Id);
        Assert.Equal("https://api.exemplo.com", recarregado!.BaseUrl);
    }

    [Fact]
    public async Task Credencial_fica_criptografada_no_banco()
    {
        var providers = Resolve<AIPM.Core.Contracts.IProviderRepository>();
        var credentials = Resolve<AIPM.Core.Contracts.ICredentialRepository>();
        var provider = new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1" };
        await providers.AddAsync(provider);
        await credentials.SetKeyAsync(provider.Id, "sk-exemplo-secreta-123");

        // Lê o blob bruto do banco: não pode conter a chave em texto puro.
        using var scope = _services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AipmDbContext>();
        var row = await db.ProviderCredentials.FirstAsync(c => c.ProviderId == provider.Id);
        Assert.DoesNotContain("sk-exemplo-secreta-123", System.Text.Encoding.UTF8.GetString(row.EncryptedKey));

        var recovered = await credentials.GetKeyAsync(provider.Id);
        Assert.Equal("sk-exemplo-secreta-123", recovered);
    }

    [Fact]
    public async Task Dpapi_round_trip()
    {
        var protector = new DpapiCredentialProtector();
        var protectedBytes = protector.Protect("chave-teste-42");
        Assert.NotEqual("chave-teste-42", System.Text.Encoding.UTF8.GetString(protectedBytes));
        Assert.Equal("chave-teste-42", protector.Unprotect(protectedBytes));
    }

    [Fact]
    public async Task Health_registra_sucesso_e_falha()
    {
        var health = Resolve<AIPM.Core.Contracts.IHealthTracker>();
        var id = Guid.NewGuid();
        await health.RecordSuccessAsync(id, 120);
        Assert.True((await health.GetAsync(id)).IsAvailable);

        await health.RecordFailureAsync(id, 900, 500);
        var after = await health.GetAsync(id);
        Assert.False(after.IsAvailable);
        Assert.Equal(1, after.ConsecutiveFailures);
        Assert.Equal(1, after.TotalFailures);
    }

    [Fact]
    public async Task Settings_persistem()
    {
        var settings = Resolve<AIPM.Core.Contracts.ISettingsStore>();
        await settings.SetAsync("gateway.port", "8765");
        Assert.Equal("8765", await settings.GetAsync("gateway.port"));
    }

    [Fact]
    public async Task Modelos_e_primario_persistem()
    {
        var repo = Resolve<AIPM.Core.Contracts.IProviderRepository>();
        var provider = new Provider { Name = "SixtySix", BaseUrl = "https://sixtysix.online/v1" };
        await repo.AddAsync(provider);
        await repo.AddModelAsync(new ProviderModel { ProviderId = provider.Id, ModelId = "gpt-6.3-astra", IsPrimary = true });
        await repo.AddModelAsync(new ProviderModel { ProviderId = provider.Id, ModelId = "claude-sonnet-5-5" });

        var models = await repo.GetModelsAsync(provider.Id);
        Assert.Equal(2, models.Count);
        Assert.True(models.First(m => m.ModelId == "gpt-6.3-astra").IsPrimary);

        await repo.SetPrimaryModelAsync(provider.Id, "claude-sonnet-5-5");
        var updated = await repo.GetModelsAsync(provider.Id);
        Assert.True(updated.First(m => m.ModelId == "claude-sonnet-5-5").IsPrimary);
        Assert.False(updated.First(m => m.ModelId == "gpt-6.3-astra").IsPrimary);
    }

    /// <summary>
    /// O gateway e a janela usavam o **mesmo** AipmDbContext ao mesmo tempo. O EF Core
    /// não aceita duas operações num contexto ("A second operation was started on this
    /// context instance") e o Dashboard aparecia com 0 provedores e 0 requisições logo
    /// depois de ligar o computador. Com um contexto por operação, uso simultâneo é o
    /// caso normal.
    /// </summary>
    [Fact]
    public async Task Uso_simultaneo_dos_repositorios_nao_estoura()
    {
        var providers = Resolve<AIPM.Core.Contracts.IProviderRepository>();
        var logs = Resolve<AIPM.Core.Contracts.IRequestLogRepository>();
        var created = await providers.AddAsync(new Provider
        {
            Name = "Provedor Gama",
            BaseUrl = "https://gama.exemplo.com/v1",
            Priority = 1,
        });

        var work = new List<Task>();
        for (var i = 0; i < 15; i++)
        {
            work.Add(providers.GetAllAsync());
            work.Add(providers.GetModelsAsync(created.Id));
            work.Add(logs.AddAsync(new RequestLog
            {
                ProviderId = created.Id,
                ProviderName = created.Name,
                Success = true,
                HttpStatus = 200,
            }));
        }

        await Task.WhenAll(work);

        Assert.Single(await providers.GetAllAsync());
        Assert.Equal(15, (await logs.GetRecentAsync(100)).Count);
    }
}

/// <summary>
/// O backup do banco era copiado a cada abertura do app: 55 arquivos em um dia e
/// ~6 s de inicialização. Agora só quando há migration pendente, e com poda.
/// </summary>
public sealed class DatabaseInitializerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"aipm-init-{Guid.NewGuid():N}");

    private DbContextOptions<AipmDbContext> Options()
    {
        Directory.CreateDirectory(_root);
        return new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite($"Data Source={Path.Combine(_root, "aipm.db")}").Options;
    }

    private string BackupDir => Path.Combine(_root, "backups");

    private string[] Backups() =>
        Directory.Exists(BackupDir) ? Directory.GetFiles(BackupDir, "aipm-*.db") : Array.Empty<string>();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// O banco é o que o usuário não quer perder (provedores e chaves). Antes só se
    /// copiava quando havia migration pendente, e o dia em que os provedores sumiram
    /// não tinha backup nenhum. Agora toda abertura deixa um retrato — desde que o
    /// anterior não seja recente.
    /// </summary>
    [Fact]
    public async Task Abertura_guarda_um_retrato_do_banco_e_nao_repete_em_seguida()
    {
        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir);

        Assert.Single(Backups());

        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir);

        // Reiniciar o app logo em seguida não gera outro retrato.
        Assert.Single(Backups());
    }

    /// <summary>
    /// O retrato tem de enxergar o WAL: copiar só o aipm.db com File.Copy deixava de
    /// fora o que foi gravado desde o último checkpoint — provedor recém-cadastrado
    /// inclusive, que é justamente o que se quer poder recuperar.
    /// </summary>
    [Fact]
    public async Task Retrato_leva_o_provedor_gravado_no_wal()
    {
        await using (var db = new AipmDbContext(Options()))
        {
            await DatabaseInitializer.InitializeAsync(db, BackupDir);
            db.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 });
            await db.SaveChangesAsync();
        }
        // Simula a próxima abertura do app, quando o retrato já pode ser refeito.
        // O nome leva o carimbo do segundo: renomeia para não colidir com o próximo.
        foreach (var file in Backups())
        {
            var older = Path.Combine(BackupDir, "aipm-20200101-000000.db");
            File.Move(file, older, overwrite: true);
            File.SetLastWriteTime(older, DateTime.Now.AddHours(-1));
        }

        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir);

        var newest = Backups().OrderByDescending(f => f, StringComparer.Ordinal).First();
        await using var restored = new AipmDbContext(new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite($"Data Source={newest}").Options);
        Assert.Equal("Provedor Gama", restored.Providers.Single().Name);
    }

    /// <summary>
    /// Em 31/12 o banco em uso respondeu <c>database disk image is malformed</c> e o
    /// Dashboard passou a mostrar 0 provedores. Arquivo bom não é tocado.
    /// </summary>
    [Fact]
    public async Task Banco_saudavel_passa_na_conferencia_sem_ser_tocado()
    {
        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir);

        var antes = File.GetLastWriteTime(DbFile());
        var report = await DatabaseInitializer.PrepareAsync(DbFile(), BackupDir);

        Assert.False(report.HadProblem);
        Assert.Equal(antes, File.GetLastWriteTime(DbFile()));
    }

    /// <summary>
    /// Arquivo perdido não pode virar "o app abriu vazio": ele é posto de lado (nunca
    /// apagado) e o retrato mais novo que abre volta para o lugar.
    /// </summary>
    [Fact]
    public async Task Arquivo_corrompido_e_post_de_lado_e_o_retrato_mais_novo_volta()
    {
        // Um retrato bom, com o provedor dentro.
        await using (var db = new AipmDbContext(Options()))
        {
            await DatabaseInitializer.InitializeAsync(db, BackupDir);
            db.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 });
            await db.SaveChangesAsync();
        }
        // Envelhece o retrato anterior para o próximo poder ser gravado (o nome leva o segundo).
        foreach (var file in Backups())
        {
            var older = Path.Combine(BackupDir, "aipm-20200101-000000.db");
            File.Move(file, older, overwrite: true);
            File.SetLastWriteTime(older, DateTime.Now.AddHours(-1));
        }
        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir); // retrato com o provedor
        var backupBom = Backups().OrderByDescending(f => f, StringComparer.Ordinal).First();

        // O banco em uso vira lixo (o pool do SQLite precisa soltar o arquivo).
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.WriteAllText(DbFile(), "isto não é um banco sqlite");

        var report = await DatabaseInitializer.PrepareAsync(DbFile(), BackupDir);

        Assert.True(report.HadProblem);
        Assert.True(report.RestoredFromBackup);
        Assert.NotNull(report.SetAsidePath);
        Assert.True(File.Exists(report.SetAsidePath));      // o ruim fica guardado
        Assert.False(File.Exists(DbFile() + ".aipm-lixo")); // ... e o caminho antigo, limpo

        await using var conferencia = new AipmDbContext(new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite($"Data Source={DbFile()}").Options);
        Assert.Equal("Provedor Gama", conferencia.Providers.Single().Name);
        Assert.True(File.Exists(backupBom));
    }

    [Fact]
    public async Task Arquivo_corrompido_sem_retrato_e_post_de_lado_e_nao_estoura()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(DbFile(), "lixo");

        var report = await DatabaseInitializer.PrepareAsync(DbFile(), BackupDir);

        Assert.True(report.HadProblem);
        Assert.False(report.RestoredFromBackup);
        Assert.False(File.Exists(DbFile()));                 // o app abre um banco novo
        Assert.True(File.Exists(report.SetAsidePath));
    }

    private DbContextOptions<AipmDbContext> OpcoesPara(string path)
    {
        Directory.CreateDirectory(_root);
        return new DbContextOptionsBuilder<AipmDbContext>()
            .UseSqlite($"Data Source={path}").Options;
    }

    /// <summary>
    /// O retrato mais novo nem sempre é o melhor: muitas vezes é o de uma abertura em
    /// que o banco já estava vazio, e restaurá-lo apagava de vez os provedores. Entre
    /// retratos que abrem sem erro, o que tem provedor ganha.
    /// </summary>
    [Fact]
    public async Task Restauracao_prefere_o_retrato_que_tem_provedor()
    {
        Directory.CreateDirectory(_root);
        var bom = Path.Combine(_root, "bom.db");
        var vazio = Path.Combine(_root, "vazio.db");

        await using (var db = new AipmDbContext(OpcoesPara(bom)))
        {
            await db.Database.MigrateAsync();
            db.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 });
            await db.SaveChangesAsync();
        }
        DatabaseInitializer.Checkpoint(bom);

        await using (var db = new AipmDbContext(OpcoesPara(vazio)))
            await db.Database.MigrateAsync();
        DatabaseInitializer.Checkpoint(vazio);

        Directory.CreateDirectory(BackupDir);
        File.Copy(bom, Path.Combine(BackupDir, "aipm-20260101-000000.db"));
        File.Copy(vazio, Path.Combine(BackupDir, "aipm-20260102-000000.db"));

        File.WriteAllText(DbFile(), "isto não é um banco sqlite");

        var report = await DatabaseInitializer.PrepareAsync(DbFile(), BackupDir);

        Assert.True(report.RestoredFromBackup);
        await using var conferencia = new AipmDbContext(OpcoesPara(DbFile()));
        Assert.Equal("Provedor Gama", conferencia.Providers.Single().Name);
    }

    /// <summary>
    /// Banco que abre vazio não pode virar retrato quando já existe um com provedor:
    /// são cinco guardados, então poucas aberturas vazias apagavam o único bom.
    /// </summary>
    [Fact]
    public async Task Banco_vazio_nao_gera_retrato_quando_ja_existe_um_com_provedor()
    {
        Directory.CreateDirectory(_root);

        var bom = Path.Combine(_root, "bom.db");
        await using (var db = new AipmDbContext(OpcoesPara(bom)))
        {
            await db.Database.MigrateAsync();
            db.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 });
            await db.SaveChangesAsync();
        }
        DatabaseInitializer.Checkpoint(bom);

        Directory.CreateDirectory(BackupDir);
        var retratoBom = Path.Combine(BackupDir, "aipm-20200101-000000.db");
        File.Copy(bom, retratoBom);
        // Antigo o bastante para não barrar o retrato novo pelo intervalo mínimo.
        File.SetLastWriteTime(retratoBom, DateTime.Now.AddHours(-2));

        await using (var db = new AipmDbContext(Options()))
            await DatabaseInitializer.InitializeAsync(db, BackupDir);

        Assert.Single(Backups());
        Assert.True(File.Exists(retratoBom));
    }

    /// <summary>
    /// Desligar o Windows com o app aberto tem de deixar o arquivo inteiro: o que
    /// estava só no WAL passa para o <c>aipm.db</c> e a próxima abertura não vê um
    /// banco "malformado" (que era o começo da história dos provedores sumidos).
    /// </summary>
    [Fact]
    public async Task Checkpoint_aplica_o_wal_no_arquivo()
    {
        await using (var db = new AipmDbContext(Options()))
        {
            await DatabaseInitializer.InitializeAsync(db);
            db.Providers.Add(new Provider { Name = "Provedor Gama", BaseUrl = "https://gama.exemplo.com/v1", Priority = 1 });
            await db.SaveChangesAsync();
        }

        DatabaseInitializer.Checkpoint(DbFile());

        var wal = DbFile() + "-wal";
        Assert.False(File.Exists(wal) && new FileInfo(wal).Length > 0);

        // Sem o WAL por perto, o arquivo principal tem de bastar.
        var copia = Path.Combine(_root, "copia.db");
        File.Copy(DbFile(), copia);
        await using var conferencia = new AipmDbContext(OpcoesPara(copia));
        Assert.Equal("Provedor Gama", conferencia.Providers.Single().Name);
    }

    private string DbFile() => Path.Combine(_root, "aipm.db");

    [Fact]
    public async Task Backups_antigos_sao_podados()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(BackupDir);
        for (var i = 0; i < 9; i++)
        {
            // Nomes no formato usado pela poda (ordem alfabética = cronológica).
            var name = $"aipm-2026010{i + 1}-120000.db";
            File.WriteAllText(Path.Combine(BackupDir, name), "backup");
        }

        await using var db = new AipmDbContext(Options());
        await DatabaseInitializer.InitializeAsync(db, BackupDir);

        Assert.Equal(DatabaseInitializer.BackupsToKeep, Backups().Length);
    }
}
