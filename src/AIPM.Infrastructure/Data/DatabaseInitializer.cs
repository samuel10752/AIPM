using AIPM.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace AIPM.Infrastructure.Data;

/// <summary>
/// O que <see cref="DatabaseInitializer.PrepareAsync"/> encontrou no arquivo.
/// </summary>
/// <param name="HadProblem">O <c>quick_check</c> reclamou de alguma coisa.</param>
/// <param name="Repaired">Foi consertado no lugar (índices refeitos).</param>
/// <param name="RestoredFromBackup">O arquivo foi trocado por um retrato anterior.</param>
/// <param name="SetAsidePath">Onde ficou o arquivo ruim (nunca é apagado).</param>
/// <param name="Problem">O texto que o SQLite devolveu.</param>
public sealed record DatabaseReport(
    bool HadProblem,
    bool Repaired,
    bool RestoredFromBackup,
    string? SetAsidePath,
    string? Problem)
{
    public static readonly DatabaseReport NoFile = new(false, false, false, null, null);
    public static readonly DatabaseReport Healthy = new(false, false, false, null, null);
}

/// <summary>
/// Aplica migrations pendentes (criando o arquivo SQLite se necessário) e guarda um
/// retrato do banco a cada abertura.
///
/// O retrato é o que salva o dia quando os provedores "somem": em 31/12 o banco
/// amanheceu com 0 provedores para o usuário e **não havia backup nenhum do dia**,
/// porque só se copiava o arquivo quando havia migration pendente. Agora:
/// <list type="bullet">
/// <item>o retrato é feito com <c>VACUUM INTO</c>, que enxerga o WAL — copiar só o
/// <c>aipm.db</c> com <c>File.Copy</c> deixava de fora justamente o que foi gravado
/// desde o último checkpoint (os provedores recém-cadastrados, por exemplo);</item>
/// <item>não faz mais que um a cada <see cref="MinimumBackupInterval"/> minutos, então
/// reiniciar dez vezes seguidas não enche a pasta;</item>
/// <item>ficam os <see cref="BackupsToKeep"/> mais novos.</item>
/// </list>
/// </summary>
public static class DatabaseInitializer
{
    /// <summary>Quantos backups ficam guardados.</summary>
    public const int BackupsToKeep = 5;

    /// <summary>Distância mínima entre dois retratos de abertura.</summary>
    public static readonly TimeSpan MinimumBackupInterval = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Confere e conserta o arquivo antes de qualquer leitura.
    ///
    /// Em 31/12 o banco amanheceu com <c>SQLite Error 11: database disk image is
    /// malformed</c> — o índice da chave de <c>ProviderHealths</c> estava com o número
    /// errado de entradas. Toda leitura daquela tabela falhava e o Dashboard aparecia
    /// com 0 provedores, como se o banco estivesse vazio. Índice quebrado se conserta
    /// com <c>REINDEX</c>; se o arquivo estiver perdido de verdade, ele é posto de
    /// lado e o retrato mais novo que abre sem erro volta para o lugar.
    /// </summary>
    public static async Task<DatabaseReport> PrepareAsync(string dbPath, string? backupDirectory)
    {
        if (!File.Exists(dbPath)) return DatabaseReport.NoFile;

        var problem = await QuickCheckAsync(dbPath);
        if (problem is null) return DatabaseReport.Healthy;

        // Índice inconsistente: dá para reconstruir sem perder linha nenhuma.
        try
        {
            await ExecuteAsync(dbPath, "REINDEX");
            if (await QuickCheckAsync(dbPath) is null) return new DatabaseReport(true, true, false, null, problem);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { /* arquivo ilegível: cai na restauração */ }

        // Arquivo perdido: guarda ao lado (nunca apaga) e devolve o retrato mais novo.
        // O pool do SQLite ainda pode estar com o arquivo aberto — sem soltar, o
        // Windows recusa o move ("being used by another process").
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var sidePath = await SetAsideAsync(dbPath);
        var backup = backupDirectory is null ? null : NewestHealthyBackup(backupDirectory);
        if (backup is null) return new DatabaseReport(true, false, false, sidePath, problem);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Copy(backup, dbPath, overwrite: true);
        return new DatabaseReport(true, false, true, sidePath, problem);
    }

    /// <summary>Retorna o problema relatado pelo <c>quick_check</c>, ou null quando está tudo bem.</summary>
    private static async Task<string?> QuickCheckAsync(string dbPath)
    {
        try
        {
            var rows = await QueryAsync(dbPath, "PRAGMA quick_check");
            // Banco saudável responde uma linha só: "ok".
            return rows.Count == 1 && rows[0].Equals("ok", StringComparison.OrdinalIgnoreCase)
                ? null
                : string.Join("; ", rows.Take(3));
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            return ex.Message;
        }
    }

    private static async Task<List<string>> QueryAsync(string dbPath, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
        return rows;
    }

    private static async Task ExecuteAsync(string dbPath, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Tira o arquivo do caminho, sem apagar: fica ao lado com carimbo.</summary>
    private static Task<string> SetAsideAsync(string dbPath)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var folder = Path.Combine(Path.GetDirectoryName(dbPath)!, $"corrompido-{stamp}");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, "aipm-corrompido.db");
        File.Move(dbPath, target, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var extra = dbPath + suffix;
            if (File.Exists(extra)) File.Delete(extra);
        }
        return Task.FromResult(target);
    }

    /// <summary>
    /// Retrato para restaurar: o mais novo que abre e passa no <c>quick_check</c>,
    /// mas com preferência para um que tenha provedor cadastrado.
    ///
    /// Pegar simplesmente o mais novo da pasta era o que fazia os provedores
    /// sumirem de vez: o retrato mais recente costumava ser justamente o de uma
    /// abertura em que o banco já estava vazio, então restaurá-lo apagava o pouco
    /// que ainda existia. Um retrato vazio só volta quando não há outro.
    /// </summary>
    private static string? NewestHealthyBackup(string backupDirectory)
    {
        if (!Directory.Exists(backupDirectory)) return null;

        var saudaveis = Directory.GetFiles(backupDirectory, "aipm-*.db")
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .Where(f => QuickCheckAsync(f).GetAwaiter().GetResult() is null)
            .ToList();

        return saudaveis.FirstOrDefault(f => ProviderCountInFile(f) > 0) ?? saudaveis.FirstOrDefault();
    }

    /// <summary>
    /// Aplica o WAL no arquivo e trunca o diário — em outras palavras, fecha o banco
    /// de verdade.
    ///
    /// Sem isto, desligar ou reiniciar o Windows com o app aberto deixava o que foi
    /// gravado só no <c>aipm.db-wal</c>. Quando o desligamento não era gentil, a
    /// abertura seguinte achava o arquivo malformado, punha de lado e restaurava o
    /// retrato mais novo — e o usuário via os provedores sumirem.
    /// </summary>
    public static void Checkpoint(string dbPath)
    {
        if (!File.Exists(dbPath)) return;

        // Conexão parada no pool segura o arquivo e o checkpoint volta "busy".
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            command.ExecuteNonQuery();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    /// <summary>
    /// Quantos provedores há dentro de um arquivo; 0 quando não dá para ler (retrato
    /// de uma versão antiga, sem a tabela, ou arquivo quebrado). Só leitura: abrir um
    /// retrato em modo de escrita poderia mexer no que está guardado.
    /// </summary>
    private static long ProviderCountInFile(string path)
    {
        try
        {
            var builder = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
            };
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Providers";
            return Convert.ToInt64(command.ExecuteScalar() ?? 0L);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>Quantos provedores o banco aberto tem; null quando não deu para contar.</summary>
    private static async Task<long?> ProviderCountAsync(AipmDbContext db)
    {
        try
        {
            var connection = db.Database.GetDbConnection();
            var abrir = connection.State != System.Data.ConnectionState.Open;
            if (abrir) await connection.OpenAsync();
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM Providers";
                return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L);
            }
            finally
            {
                if (abrir) await connection.CloseAsync();
            }
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            return null;
        }
    }

    public static async Task InitializeAsync(AipmDbContext db, string? backupDirectory = null)
    {
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (pending.Count > 0)
        {
            // Antes de migrar: se a migration der errado, o retrato é o caminho de volta.
            await BackupAsync(db, backupDirectory, dueOnly: false);
            await db.Database.MigrateAsync();
        }
        else
        {
            // Banco já no formato: um SELECT é o suficiente para abrir e é rápido.
            await db.Database.ExecuteSqlRawAsync("SELECT 1");
        }

        await BackupAsync(db, backupDirectory, dueOnly: true);
        if (backupDirectory is not null) Prune(backupDirectory);
    }

    /// <summary>
    /// Grava o retrato do banco. <paramref name="dueOnly"/> respeita o intervalo mínimo
    /// (usado na abertura normal, que acontece toda vez que o Windows liga).
    /// </summary>
    private static async Task BackupAsync(AipmDbContext db, string? backupDirectory, bool dueOnly)
    {
        if (backupDirectory is null) return;

        var dbPath = db.Database.GetDbConnection().DataSource;
        if (string.IsNullOrEmpty(dbPath) || !File.Exists(dbPath)) return;

        Directory.CreateDirectory(backupDirectory);
        if (dueOnly && !IsDue(backupDirectory)) return;

        // Retrato de rotina de um banco vazio não ajuda ninguém e ainda empurra os
        // bons para fora: são cinco retratos guardados, então cinco aberturas com o
        // banco vazio apagavam o único que tinha os provedores do usuário. O retrato
        // de antes da migration continua sem essa poda — ele é rede de segurança.
        if (dueOnly
            && await ProviderCountAsync(db) == 0
            && NewestHealthyBackup(backupDirectory) is { } existente
            && ProviderCountInFile(existente) > 0)
        {
            return;
        }

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var target = Path.Combine(backupDirectory, $"aipm-{stamp}.db");
        // Dois "iniciar" no mesmo segundo não podem estourar por causa do nome.
        if (File.Exists(target)) return;

        try
        {
            // VACUUM INTO grava uma cópia consistente, já com o conteúdo do WAL.
            // O caminho vai entre aspas simples; aspas do próprio caminho são dobradas.
            // VACUUM INTO não aceita parâmetro, e o caminho é nosso (pasta de backup).
#pragma warning disable EF1002 // SQL montado com caminho interno já escapado
            await db.Database.ExecuteSqlRawAsync($"VACUUM INTO '{target.Replace("'", "''")}'");
#pragma warning restore EF1002
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // Retrato é higiene: se falhar (disco cheio, arquivo travado), o app abre do mesmo jeito.
            try
            {
                if (!File.Exists(target)) File.Copy(dbPath, target, overwrite: false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Já existe retrato novo o bastante para pular este.</summary>
    private static bool IsDue(string directory)
    {
        try
        {
            var newest = Directory.GetFiles(directory, "aipm-*.db")
                .Select(File.GetLastWriteTime)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
            return DateTime.Now - newest >= MinimumBackupInterval;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static void Prune(string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            var old = Directory.GetFiles(directory, "aipm-*.db")
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .Skip(BackupsToKeep);
            foreach (var file in old) File.Delete(file);
        }
        catch (IOException) { /* poda é higiene: nunca impede o app de abrir */ }
        catch (UnauthorizedAccessException) { }
    }
}
