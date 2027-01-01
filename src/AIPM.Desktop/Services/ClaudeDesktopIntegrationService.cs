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
    private readonly Func<string?> _executablePath;

    public string ConfigDirectory { get; }
    public string LogDirectory { get; }

    /// <param name="localAppDataDirectory">Só para teste: raiz no lugar de %LocalAppData%.</param>
    /// <param name="isAppRunning">Só para teste: como saber se o app está aberto.</param>
    /// <param name="executablePath">Só para teste: caminho do Claude.exe.</param>
    public ClaudeDesktopIntegrationService(
        string? localAppDataDirectory = null,
        Func<bool>? isAppRunning = null,
        Func<string?>? executablePath = null)
    {
        var localAppData = localAppDataDirectory
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        ConfigDirectory = Path.Combine(localAppData, "Claude-3p", "configLibrary");
        LogDirectory = Path.Combine(localAppData, "Claude-3p", "logs");
        _isAppRunning = isAppRunning ?? IsAppProcessRunning;
        _executablePath = executablePath ?? DefaultExecutablePath;
    }

    public bool IsInstalled() => Directory.Exists(ConfigDirectory);

    /// <summary>Há um Claude Desktop aberto agora (o de bandeja conta).</summary>
    public bool IsAppRunning() => _isAppRunning();

    /// <summary>
    /// Caminho do executável do Claude Desktop instalado (pacote MSIX em
    /// <c>WindowsApps\Claude_…</c>). Null quando o app não está instalado.
    /// </summary>
    public string? InstalledExecutablePath() => _executablePath();

    private static string? DefaultExecutablePath()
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
    /// Encerra o Claude Desktop (inclusive o da bandeja) e só devolve <c>true</c>
    /// quando não sobrou processo nenhum.
    ///
    /// Tem de ser teimoso: o app se reabre sozinho depois de salvar credenciais
    /// (<c>quit_cause: 'restart'</c>), então uma passada única fechava uma instância
    /// e deixava outra viva para regravar o arquivo por cima.
    /// </summary>
    public bool CloseApp()
    {
        var limite = DateTime.UtcNow.AddSeconds(25);
        try
        {
            while (IsAppRunning() && DateTime.UtcNow < limite)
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
                            if (!process.WaitForExit(6000))
                            {
                                try { process.Kill(entireProcessTree: true); } catch { }
                                process.WaitForExit(3000);
                            }
                        }
                        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                        {
                            // Processo de outro usuário ou já encerrado: ignora.
                        }
                    }
                }
                Thread.Sleep(700);
            }
        }
        catch
        {
            return false;
        }

        if (IsAppRunning()) return false;

        // Com o app fechado, ele ainda pode estar terminando de gravar: espera o
        // arquivo parar de mudar antes de escrevermos por cima.
        WaitForQuietConfig(TimeSpan.FromSeconds(6));
        return true;
    }

    /// <summary>Espera os arquivos de configuração pararem de mudar.</summary>
    private void WaitForQuietConfig(TimeSpan timeout)
    {
        var limite = DateTime.UtcNow + timeout;
        var anterior = NewestConfigWrite();
        while (DateTime.UtcNow < limite)
        {
            Thread.Sleep(600);
            var agora = NewestConfigWrite();
            if (agora == anterior) return;
            anterior = agora;
        }
    }

    private DateTime NewestConfigWrite()
    {
        var newest = DateTime.MinValue;
        foreach (var file in ConfigFiles())
        {
            try
            {
                var written = File.GetLastWriteTimeUtc(file);
                if (written > newest) newest = written;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return newest;
    }

    /// <summary>
    /// Reabre o Claude Desktop. Devolve <c>true</c> quando conseguiu.
    ///
    /// É app MSIX: <c>Process.Start</c> no .exe do pacote não abre (o Windows
    /// devolve acesso negado e nada aparece). O caminho que funciona é pedir ao
    /// shell para ativar o app pela identidade dele.
    /// </summary>
    public bool OpenApp()
    {
        if (TryOpenViaShell()) return true;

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
    /// Ativa o pacote MSIX pelo shell: <c>shell:AppsFolder\&lt;família&gt;!&lt;AppId&gt;</c>.
    /// A família vem do nome da pasta do pacote (<c>Claude_1.2.3.0_x64__&lt;id&gt;</c> → 
    /// <c>Claude_&lt;id&gt;</c>) e o AppId, do manifesto do pacote.
    /// </summary>
    private bool TryOpenViaShell()
    {
        var exe = InstalledExecutablePath();
        if (exe is null) return false;

        var packageDir = Path.GetDirectoryName(Path.GetDirectoryName(exe));
        if (packageDir is null) return false;

        var familia = PackageFamilyName(Path.GetFileName(packageDir));
        var appId = ApplicationId(Path.Combine(packageDir, "AppxManifest.xml"));
        if (familia is null || appId is null) return false;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $@"shell:AppsFolder\{familia}!{appId}")
            {
                UseShellExecute = true,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary><c>Claude_20.12914.0.0_x64__pzs8sxrjxfjjc</c> → <c>Claude_pzs8sxrjxfjjc</c>.</summary>
    private static string? PackageFamilyName(string packageFolderName)
    {
        var parts = packageFolderName.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0]}_{parts[^1]}" : null;
    }

    /// <summary>Primeiro <c>Application Id</c> do manifesto do pacote.</summary>
    private static string? ApplicationId(string manifestPath)
    {
        try
        {
            if (!File.Exists(manifestPath)) return null;
            var doc = System.Xml.Linq.XDocument.Load(manifestPath);
            return doc.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "Application")
                ?.Attribute("Id")?.Value;
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException)
        {
            return null;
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

    /// <summary>
    /// Aponta o app para um provedor: endereço e chave são os **do provedor**.
    ///
    /// Antes gravávamos aqui o endereço do gateway local e a chave local. O app
    /// então falava com o AIPM, e a tela dele mostrava uma URL e uma chave que não
    /// eram as do provedor escolhido.
    /// </summary>
    public IntegrationResult Apply(string baseUrl, string apiKey, string? authScheme = null)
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
            node["inferenceGatewayBaseUrl"] = baseUrl;
            node["inferenceGatewayApiKey"] = apiKey;
            if (!string.IsNullOrWhiteSpace(authScheme)) node["inferenceGatewayAuthScheme"] = authScheme;
            Write(file, node);
            changed++;
        }

        return changed == 0
            ? new IntegrationResult(false, "A configuração do app não usa provedor do tipo gateway — nada alterado.")
            : new IntegrationResult(true,
                $"App Claude Desktop apontado para {baseUrl}. Abra o app agora: ele lê esse endereço ao iniciar.");
    }

    public IntegrationResult ApplyAndRestart(string baseUrl, string apiKey, string? authScheme = null)
    {
        var estavaAberto = IsAppRunning();
        IntegrationResult? gravado = null;

        for (var tentativa = 1; tentativa <= MaxWriteAttempts; tentativa++)
        {
            if (IsAppRunning() && !CloseApp())
                return new IntegrationResult(false,
                    "Não consegui fechar o Claude Desktop (inclusive o da bandeja). "
                    + "Feche-o manualmente e tente de novo.");

            var result = Apply(baseUrl, apiKey, authScheme);
            if (!result.Success)
            {
                if (estavaAberto) OpenApp();
                return result;
            }
            gravado = result;

            // Ninguém para o app do lado de fora: se ele regravou por cima, insiste.
            if (ConfigPointsTo(baseUrl)) break;

            if (tentativa == MaxWriteAttempts)
                return new IntegrationResult(false,
                    "O Claude Desktop regravou a configuração por cima da troca. "
                    + "Feche-o pelo menu do ícone na bandeja e tente de novo.");

            Thread.Sleep(1200);
        }

        if (!OpenApp())
            return new IntegrationResult(true,
                gravado!.Message + " (configuração gravada; não consegui reabrir o Claude Desktop automaticamente).");

        // O app valida a configuração ao abrir; se ele voltar para o provedor antigo,
        // é melhor dizer isso do que comemorar uma troca que não ficou.
        if (!WaitForConfig(baseUrl, TimeSpan.FromSeconds(15)))
            return new IntegrationResult(false,
                "O Claude Desktop reabriu, mas voltou para o provedor anterior. "
                + "Confira a URL e a chave em Configurações → Conexão do app.");

        return new IntegrationResult(true,
            gravado!.Message.Replace(" Abra o app agora: ele lê esse endereço ao iniciar.", string.Empty)
            + " Claude Desktop foi reiniciado com o novo provedor.");
    }

    /// <summary>Quantas vezes insistir na gravação antes de admitir a derrota.</summary>
    private const int MaxWriteAttempts = 4;

    /// <summary>A configuração gravada aponta para este gateway?</summary>
    private bool ConfigPointsTo(string baseUrl) => IsConfigured(baseUrl);

    /// <summary>Espera a configuração ficar estável no endereço pedido.</summary>
    private bool WaitForConfig(string baseUrl, TimeSpan timeout)
    {
        var limite = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < limite)
        {
            if (ConfigPointsTo(baseUrl)) return true;
            Thread.Sleep(500);
        }
        return ConfigPointsTo(baseUrl);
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
