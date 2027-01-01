using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPM.Desktop.Services;

/// <summary>
/// Aponta o app **Claude Desktop** para o gateway local.
///
/// O app guarda o provedor dele num "config library": um JSON por configuração em
/// <c>%LOCALAPPDATA%\Claude-3p\configLibrary\*.json</c>, com
/// <c>inferenceProvider: "gateway"</c>, <c>inferenceGatewayBaseUrl</c> e
/// <c>inferenceGatewayApiKey</c>. Enquanto esse endereço for o do provedor, as sessões
/// do app falam direto com ele — não passam pelo AIPM, não aparecem nos Logs e não
/// obedecem ao roteamento.
///
/// É arquivo de outro programa: escrevemos com backup ao lado e sem tocar em nada
/// além dessas duas chaves.
///
/// **Só vale com o app fechado.** O app lê esse JSON ao iniciar e regrava o arquivo
/// inteiro com o que tem na memória quando salva qualquer coisa na tela dele (salvar
/// a chave, trocar modelo, sair). Já aconteceu de a configuração ser gravada aqui com
/// o app aberto e voltar para o provedor antigo ~8 segundos depois, quando o app
/// reiniciou sozinho depois de salvar a chave. Por isso <see cref="Apply"/> recusa
/// enquanto houver processo do app rodando.
/// </summary>
public sealed class ClaudeDesktopIntegrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly Regex ApiHostLine = new(
        @"\[custom-3p\] inference apiHost=(?<host>\S+)", RegexOptions.Compiled);

    private const string BackupMarker = ".aipm-backup-";
    private const string BackupPattern = "*.json.aipm-backup-*.json";

    private readonly Func<bool> _isAppRunning;

    public string ConfigDirectory { get; }
    public string LogDirectory { get; }

    /// <param name="localAppDataDirectory">Só para teste: raiz no lugar de %LocalAppData%.</param>
    /// <param name="isAppRunning">Só para teste: como saber se o app está aberto.</param>
    public ClaudeDesktopIntegrationService(string? localAppDataDirectory = null, Func<bool>? isAppRunning = null)
    {
        var localAppData = localAppDataDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        ConfigDirectory = Path.Combine(localAppData, "Claude-3p", "configLibrary");
        LogDirectory = Path.Combine(localAppData, "Claude-3p", "logs");
        _isAppRunning = isAppRunning ?? IsAppProcessRunning;
    }

    public bool IsInstalled() => Directory.Exists(ConfigDirectory);

    /// <summary>Há um Claude Desktop aberto agora (o de bandeja conta).</summary>
    public bool IsAppRunning() => _isAppRunning();

    /// <summary>
    /// Caminho do executável do Claude Desktop instalado (pacote MSIX em
    /// <c>WindowsApps\Claude_…</c>). Null quando o app não está instalado.
    /// </summary>
    public string? InstalledExecutablePath()
    {
        try
        {
            var windowsApps = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (!Directory.Exists(windowsApps)) return null;
            var package = Directory.GetDirectories(windowsApps, "Claude_*")
                .OrderByDescending(d => d, StringComparer.Ordinal)
                .FirstOrDefault();
            if (package is null) return null;
            var exe = Path.Combine(package, "app", "Claude.exe");
            return File.Exists(exe) ? exe : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Encerra o Claude Desktop (inclusive o da bandeja), sem reabrir. Devolve
    /// <c>true</c> quando conseguiu parar todos os processos.
    /// </summary>
    public bool CloseApp()
    {
        try
        {
            foreach (var process in Process.GetProcessesByName("claude"))
            {
                using (process)
                {
                    try
                    {
                        var path = process.MainModule?.FileName;
                        if (path is null) continue;
                        if (!path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                            || !path.Contains("Claude_", StringComparison.OrdinalIgnoreCase)) continue;
                        try { process.CloseMainWindow(); } catch { }
                        if (!process.WaitForExit(8000))
                        {
                            try { process.Kill(entireProcessTree: true); } catch { }
                            process.WaitForExit(4000);
                        }
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        // Processo de outro usuário ou já encerrado: ignora.
                    }
                }
            }
        }
        catch
        {
            return false;
        }
        Thread.Sleep(1500);
        return !IsAppRunning();
    }

    /// <summary>Reabre o Claude Desktop. Devolve <c>true</c> quando conseguiu.</summary>
    public bool OpenApp()
    {
        var exe = InstalledExecutablePath();
        if (exe is null) return false;
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// O processo do app chama <c>claude</c>, igual ao claude.exe do Claude Code —
    /// o que separa os dois é a pasta: o app é o pacote em <c>WindowsApps\Claude_…</c>.
    /// </summary>
    private static bool IsAppProcessRunning()
    {
        foreach (var process in Process.GetProcessesByName("claude"))
        {
            using (process)
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (path is null) continue;
                    if (path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)
                        && path.Contains("Claude_", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // Processo de outro usuário ou já encerrado: não é o app que procuramos.
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Endereço que o app está **de fato** usando, lido do log dele
    /// (<c>%LOCALAPPDATA%\Claude-3p\logs\main.log</c>, linha "inference apiHost=").
    /// O JSON diz o que está gravado; isto diz o que valeu no último início.
    /// </summary>
    public string? AppliedHost()
    {
        var log = Path.Combine(LogDirectory, "main.log");
        try
        {
            if (!File.Exists(log)) return null;
            using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            // A linha interessa é a última: o log de um dia inteiro passa de 1 MB.
            var start = Math.Max(0, stream.Length - 256 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var tail = reader.ReadToEnd();
            var matches = ApiHostLine.Matches(tail);
            return matches.Count == 0 ? null : matches[^1].Groups["host"].Value.TrimEnd('/');
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Arquivos de configuração do app (os nossos backups ficam de fora).</summary>
    public IReadOnlyList<string> ConfigFiles()
    {
        if (!IsInstalled()) return Array.Empty<string>();
        try
        {
            return Directory.GetFiles(ConfigDirectory, "*.json")
                .Where(f => !f.Contains(BackupMarker, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();
        }
        catch (IOException) { return Array.Empty<string>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>Endereço que o app está usando hoje, se houver um.</summary>
    public string? CurrentGatewayUrl()
    {
        foreach (var file in ConfigFiles())
        {
            var node = Read(file);
            var url = node?["inferenceGatewayBaseUrl"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(url)) return url;
        }
        return null;
    }

    public bool IsConfigured(string gatewayUrl)
    {
        var current = CurrentGatewayUrl();
        return current is not null && SameEndpoint(current, gatewayUrl);
    }

    /// <summary>O app usa um provedor próprio que não é este gateway.</summary>
    public bool PointsSomewhereElse(string gatewayUrl)
    {
        var current = CurrentGatewayUrl();
        return current is not null && !SameEndpoint(current, gatewayUrl);
    }

    public IntegrationResult Apply(string gatewayUrl, string localKey)
    {
        var files = ConfigFiles();
        if (files.Count == 0)
            return new IntegrationResult(false,
                "Não encontrei a configuração do app Claude Desktop nesta máquina.");

        // Com o app aberto a gravação não sobrevive: ele regrava este JSON com o que
        // tem na memória. Melhor recusar e dizer o que fazer do que dizer "pronto"
        // e a configuração voltar sozinha um minuto depois.
        if (IsAppRunning())
            return new IntegrationResult(false,
                "O Claude Desktop está aberto e ele regrava esse arquivo por cima: "
                + "feche o app (inclusive o ícone na bandeja) e clique de novo.");

        var changed = 0;
        foreach (var file in files)
        {
            var node = Read(file);
            if (node is null) continue;
            // Só mexe em configuração que já é de gateway; outras (login normal do app) ficam como estão.
            if (node["inferenceProvider"]?.GetValue<string>() is not "gateway"
                && node["inferenceGatewayBaseUrl"] is null) continue;

            Backup(file);
            node["inferenceProvider"] = "gateway";
            node["inferenceGatewayBaseUrl"] = gatewayUrl;
            node["inferenceGatewayApiKey"] = localKey;
            Write(file, node);
            changed++;
        }

        return changed == 0
            ? new IntegrationResult(false, "A configuração do app não usa provedor do tipo gateway — nada alterado.")
            : new IntegrationResult(true,
                $"App Claude Desktop apontado para {gatewayUrl}. Abra o app agora: ele lê esse endereço ao iniciar.");
    }

    /// <summary>
    /// Versão de <see cref="Apply"/> que não exige o app fechado: fecha-o, grava a
    /// configuração e o reabre, para que a troca passe a valer na hora.
    /// </summary>
    public IntegrationResult ApplyAndRestart(string gatewayUrl, string localKey)
    {
        var wasRunning = IsAppRunning();

        if (wasRunning && !CloseApp())
            return new IntegrationResult(false,
                "Não consegui fechar o Claude Desktop (inclusive o da bandeja). "
                + "Feche-o manualmente e tente de novo.");

        var result = Apply(gatewayUrl, localKey);
        if (!result.Success)
        {
            if (wasRunning) OpenApp();
            return result;
        }

        if (!OpenApp())
            return new IntegrationResult(true,
                result.Message + " (configuração gravada; não consegui reabrir o Claude Desktop automaticamente).");

        return new IntegrationResult(true,
            result.Message + " Claude Desktop foi reiniciado com o novo provedor.");
    }

    public IntegrationResult Restore()
    {
        var restored = 0;
        if (!IsInstalled()) return new IntegrationResult(false, "App Claude Desktop não encontrado.");
        if (IsAppRunning())
            return new IntegrationResult(false,
                "Feche o Claude Desktop antes de restaurar: com ele aberto o arquivo é regravado por cima.");

        try
        {
            foreach (var backup in Directory.GetFiles(ConfigDirectory, BackupPattern))
            {
                // nome: <arquivo>.aipm-backup-<carimbo>.json
                var name = Path.GetFileName(backup);
                var cut = name.IndexOf(BackupMarker, StringComparison.OrdinalIgnoreCase);
                if (cut <= 0) continue;
                var original = Path.Combine(ConfigDirectory, name[..cut]);
                File.Copy(backup, original, overwrite: true);
                File.Delete(backup);
                restored++;
            }
        }
        catch (IOException ex)
        {
            return new IntegrationResult(false, $"Falha ao restaurar: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new IntegrationResult(false, $"Sem permissão para restaurar: {ex.Message}");
        }

        return restored == 0
            ? new IntegrationResult(false, "Não há backup do app Claude Desktop para restaurar.")
            : new IntegrationResult(true, "Configuração do app Claude Desktop restaurada. Reabra o app para valer.");
    }

    /// <summary>O backup fica ao lado do original, com o mesmo nome + carimbo.</summary>
    private static void Backup(string path)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var target = $"{path}{BackupMarker}{stamp}.json";
        if (!File.Exists(target)) File.Copy(path, target, overwrite: false);

        try
        {
            var dir = Path.GetDirectoryName(path)!;
            var old = Directory.GetFiles(dir, BackupPattern)
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .Skip(3);
            foreach (var file in old) File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static JsonObject? Read(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException) { return null; }
        catch (IOException) { return null; }
    }

    private static void Write(string path, JsonObject node)
    {
        var temp = path + ".aipm-tmp";
        File.WriteAllText(temp, node.ToJsonString(JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    private static bool SameEndpoint(string a, string b)
    {
        if (!Uri.TryCreate(a, UriKind.Absolute, out var left)) return false;
        if (!Uri.TryCreate(b, UriKind.Absolute, out var right)) return false;
        return left.Port == right.Port
               && (IsLoopback(left.Host) && IsLoopback(right.Host)
                   || left.Host.Equals(right.Host, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLoopback(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || host == "127.0.0.1"
           || host == "::1"
           || host == "[::1]";
}
