using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPM.Desktop.Services;

/// <summary>Resultado de uma operação de integração.</summary>
public sealed record IntegrationResult(bool Success, string Message);

/// <summary>
/// Integração com Claude Code, VS Code e ChatGPT/Codex.
///
/// Escreve sempre com backup e preservando o que não é nosso:
/// <list type="bullet">
///   <item><c>~/.claude/settings.json</c> → <c>env.ANTHROPIC_*</c> (CLI, aba Code do app e extensão).</item>
///   <item><c>%APPDATA%\Code\User\settings.json</c> → <c>claudeCode.environmentVariables</c>
///         (extensão do Claude Code) e <c>terminal.integrated.env.windows</c> (terminais).</item>
///   <item><c>~/.codex/config.toml</c> → bloco <c>[model_providers.aipm]</c> para a extensão do ChatGPT.</item>
/// </list>
/// Só a chave local do gateway é gravada — nunca as chaves dos provedores.
/// </summary>
public sealed class ClaudeCodeIntegrationService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const string CodexBlockStart = "# >>> AIPM (gerado automaticamente) >>>";
    private const string CodexBlockEnd = "# <<< AIPM <<<";
    private const string CodexProviderId = "aipm";

    public string ClaudeCodeSettingsPath { get; }
    public string VsCodeSettingsPath { get; }
    public string CodexConfigPath { get; }

    public ClaudeCodeIntegrationService(string? homeDirectory = null, string? appDataDirectory = null)
    {
        var home = homeDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var appData = appDataDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        ClaudeCodeSettingsPath = Path.Combine(home, ".claude", "settings.json");
        VsCodeSettingsPath = Path.Combine(appData, "Code", "User", "settings.json");
        CodexConfigPath = Path.Combine(home, ".codex", "config.toml");
    }

    /// <summary>
    /// Claude Code está instalado se o settings existe, se o CLI está no PATH ou
    /// se a extensão do VS Code está instalada (o settings só nasce no primeiro uso).
    /// </summary>
    public bool IsClaudeCodeInstalled()
        => File.Exists(ClaudeCodeSettingsPath)
           || File.Exists(Path.Combine(Path.GetDirectoryName(ClaudeCodeSettingsPath)!, "settings.json"))
           || Directory.Exists(Path.Combine(Path.GetDirectoryName(ClaudeCodeSettingsPath)!, "projects"))
           || IsOnPath("claude") || IsOnPath("claude.cmd")
           || HasVsCodeExtension("anthropic.claude-code");

    public bool IsVsCodeInstalled() => File.Exists(VsCodeSettingsPath)
        || Directory.Exists(Path.GetDirectoryName(VsCodeSettingsPath)!);

    /// <summary>Extensão do ChatGPT/Codex instalada (ela lê o config.toml do Codex).</summary>
    public bool IsCodexInstalled() => File.Exists(CodexConfigPath)
        || Directory.Exists(Path.GetDirectoryName(CodexConfigPath)!)
        || HasVsCodeExtension("openai.chatgpt");

    // ------------------------------------------------------------------ Claude Code

    /// <summary>
    /// Aplica ANTHROPIC_BASE_URL e ANTHROPIC_AUTH_TOKEN no settings do Claude Code, mais
    /// o mapa de modelos da família (Opus/Sonnet/Haiku/Fable) para os nomes do provedor.
    /// </summary>
    public IntegrationResult ApplyClaudeCode(
        string gatewayUrl, string localKey, IReadOnlyList<(string Name, string Value)>? modelVariables = null)
    {
        try
        {
            var root = ReadOrCreate(ClaudeCodeSettingsPath);
            Backup(ClaudeCodeSettingsPath);

            var env = root["env"] as JsonObject ?? new JsonObject();
            env["ANTHROPIC_BASE_URL"] = gatewayUrl;
            env["ANTHROPIC_AUTH_TOKEN"] = localKey;
            // ANTHROPIC_API_KEY, quando presente, vence o AUTH_TOKEN: remover para
            // o Claude Code não tentar autenticar direto na Anthropic.
            env.Remove("ANTHROPIC_API_KEY");

            // Limpa o mapa antigo: um ANTHROPIC_DEFAULT_OPUS_MODEL apontando para um
            // modelo de outro provedor vira 404 na primeira mensagem.
            foreach (var name in ManagedModelVariables) env.Remove(name);
            foreach (var (name, value) in modelVariables ?? Array.Empty<(string, string)>())
                env[name] = value;

            root["env"] = env;

            WriteAtomic(ClaudeCodeSettingsPath, root);
            return new IntegrationResult(true,
                "Claude Code apontado para o gateway AIPM. Inicie uma nova sessão do Claude Code.");
        }
        catch (Exception ex) { return new IntegrationResult(false, $"Falha ao configurar Claude Code: {ex.Message}"); }
    }

    public IntegrationResult RestoreClaudeCode()
    {
        var backup = LatestBackup(ClaudeCodeSettingsPath, "settings.aipm-backup-*.json");
        if (backup is null) return new IntegrationResult(false, "Nenhum backup encontrado para restaurar.");
        try
        {
            File.Copy(backup, ClaudeCodeSettingsPath, overwrite: true);
            return new IntegrationResult(true, "Configuração do Claude Code restaurada do backup.");
        }
        catch (Exception ex) { return new IntegrationResult(false, $"Falha ao restaurar: {ex.Message}"); }
    }

    public bool IsClaudeCodeConfigured(string gatewayUrl)
    {
        if (!File.Exists(ClaudeCodeSettingsPath)) return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(ClaudeCodeSettingsPath)) as JsonObject;
            return root?["env"]?["ANTHROPIC_BASE_URL"]?.GetValue<string>() == gatewayUrl;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ VS Code

    /// <summary>
    /// Configura o VS Code inteiro: extensão do Claude Code, terminais integrados
    /// e o Codex (extensão do ChatGPT) via config.toml.
    /// </summary>
    public IntegrationResult ApplyVsCode(
        string gatewayUrl, string localKey, string? codexModel = null,
        IReadOnlyList<(string Name, string Value)>? modelVariables = null)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        try
        {
            var root = ReadOrCreate(VsCodeSettingsPath);
            Backup(VsCodeSettingsPath);

            // 1) Extensão do Claude Code: é esta lista que o processo da extensão herda.
            ApplyEnvironmentVariables(root, "claudeCode.environmentVariables", gatewayUrl, localKey, modelVariables);

            // 2) Terminais integrados: cobre `claude` e `codex` rodados na mão.
            ApplyEnvironmentVariables(root, "terminal.integrated.env.windows", gatewayUrl, localKey, modelVariables);

            WriteAtomic(VsCodeSettingsPath, root);
            steps.Add("VS Code: extensão do Claude Code e terminais");
        }
        catch (Exception ex) { errors.Add($"VS Code: {ex.Message}"); }

        try
        {
            WriteCodexConfig(gatewayUrl, codexModel, localKey);
            steps.Add("Codex/ChatGPT: ~/.codex/config.toml");
        }
        catch (Exception ex) { errors.Add($"Codex: {ex.Message}"); }

        if (errors.Count > 0)
            return new IntegrationResult(false,
                $"Configurado parcialmente ({string.Join("; ", steps)}). Falhas: {string.Join("; ", errors)}");

        return new IntegrationResult(true,
            $"Configurado: {string.Join("; ", steps)}. Feche e reabra o VS Code para valer.");
    }

    public IntegrationResult RestoreVsCode()
    {
        var messages = new List<string>();
        var backup = LatestBackup(VsCodeSettingsPath, "settings.aipm-backup-*.json");
        if (backup is not null)
        {
            try
            {
                File.Copy(backup, VsCodeSettingsPath, overwrite: true);
                messages.Add("settings.json restaurado");
            }
            catch (Exception ex) { messages.Add($"falha ao restaurar o VS Code: {ex.Message}"); }
        }

        try
        {
            if (RemoveCodexConfig()) messages.Add("bloco do AIPM removido do config.toml do Codex");
        }
        catch (Exception ex) { messages.Add($"falha ao limpar o Codex: {ex.Message}"); }

        return messages.Count == 0
            ? new IntegrationResult(false, "Nenhum backup do VS Code encontrado.")
            : new IntegrationResult(true, string.Join("; ", messages) + ".");
    }

    public bool IsVsCodeConfigured(string gatewayUrl)
        => IsVsCodeExtensionConfigured(gatewayUrl) || IsVsCodeTerminalConfigured(gatewayUrl);

    /// <summary>
    /// A extensão do Claude Code lê <c>claudeCode.environmentVariables</c>. É a
    /// checagem separada da do terminal porque são dois destinos diferentes no
    /// mesmo arquivo — o painel "onde está vinculado" mostra os dois.
    /// </summary>
    public bool IsVsCodeExtensionConfigured(string gatewayUrl)
        => HasVsCodeEnv(gatewayUrl, "claudeCode.environmentVariables");

    /// <summary>Terminal integrado do VS Code: <c>terminal.integrated.env.windows</c>.</summary>
    public bool IsVsCodeTerminalConfigured(string gatewayUrl)
        => HasVsCodeEnv(gatewayUrl, "terminal.integrated.env.windows");

    private bool HasVsCodeEnv(string gatewayUrl, string property)
    {
        if (!File.Exists(VsCodeSettingsPath)) return false;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(VsCodeSettingsPath)) as JsonObject;
            if (root?[property] is JsonArray list)
            {
                foreach (var item in list.OfType<JsonObject>())
                {
                    if (item["name"]?.GetValue<string>() == "ANTHROPIC_BASE_URL"
                        && item["value"]?.GetValue<string>() == gatewayUrl) return true;
                }
                return false;
            }
            if (root?[property] is JsonObject env)
                return env["ANTHROPIC_BASE_URL"]?.GetValue<string>() == gatewayUrl;
            return false;
        }
        catch { return false; }
    }

    public bool IsCodexConfigured(string gatewayUrl)
    {
        if (!File.Exists(CodexConfigPath)) return false;
        try
        {
            var text = File.ReadAllText(CodexConfigPath);
            return text.Contains(CodexBlockStart, StringComparison.Ordinal)
                   && text.Contains($"base_url = \"{BaseV1(gatewayUrl)}\"", StringComparison.Ordinal)
                   && text.Contains("http_headers", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------ Codex

    /// <summary>
    /// Grava (ou substitui) o bloco do AIPM no config.toml do Codex. O bloco é
    /// delimitado por marcadores, então dá para removê-lo sem tocar no resto.
    /// </summary>
    public void WriteCodexConfig(string gatewayUrl, string? model = null, string? localKey = null)
    {
        var dir = Path.GetDirectoryName(CodexConfigPath)!;
        Directory.CreateDirectory(dir);
        if (File.Exists(CodexConfigPath)) Backup(CodexConfigPath, "config.aipm-backup-*.toml");

        var existing = File.Exists(CodexConfigPath) ? File.ReadAllText(CodexConfigPath) : string.Empty;
        var withoutBlock = StripCodexBlock(existing);

        // Sem `model`, o Codex manda o modelo dele (gpt-*) e o provedor de
        // terceiro recusa. O gateway repassa o modelo do cliente, então quem
        // manda o nome certo é esta linha.
        var modelLine = string.IsNullOrWhiteSpace(model)
            ? string.Empty
            : $"model = \"{model}\"{Environment.NewLine}";

        // A chave vai em http_headers, não em env_key: a extensão do ChatGPT
        // não herda claudeCode.environmentVariables (isso é da extensão do
        // Claude Code) nem terminal.integrated.env.windows (isso é do
        // terminal). Com env_key o Codex acusa "OPENAI_API_KEY missing" e não
        // fala com o gateway; com o header ele autentica sozinho.
        var authLine = string.IsNullOrWhiteSpace(localKey)
            ? $"env_key = \"OPENAI_API_KEY\"{Environment.NewLine}"
            : $"http_headers = {{ \"Authorization\" = \"Bearer {localKey}\" }}{Environment.NewLine}";

        var block = new StringBuilder()
            .AppendLine(CodexBlockStart)
            .AppendLine($"model_provider = \"{CodexProviderId}\"")
            .Append(modelLine)
            .AppendLine()
            .AppendLine($"[model_providers.{CodexProviderId}]")
            .AppendLine("name = \"AIPM (gateway local)\"")
            .AppendLine($"base_url = \"{BaseV1(gatewayUrl)}\"")
            .AppendLine("# A chave local do gateway vai no cabeçalho: a extensão do ChatGPT não herda")
            .AppendLine("# claudeCode.environmentVariables nem o env do terminal integrado.")
            .Append(authLine)
            .AppendLine("# Sem `wire_api`: o Codex 0.180 recusa wire_api = \"chat\" e passa a dar")
            .AppendLine("# o config.toml inteiro como inválido. O padrão dele é a API Responses,")
            .AppendLine("# que o gateway também atende em POST /v1/responses.")
            .AppendLine(CodexBlockEnd)
            .ToString();

        var combined = withoutBlock.TrimEnd() + Environment.NewLine + Environment.NewLine + block;
        WriteTextAtomic(CodexConfigPath, combined);
    }

    /// <summary>Remove o bloco do AIPM; devolve true se havia algo para remover.</summary>
    public bool RemoveCodexConfig()
    {
        if (!File.Exists(CodexConfigPath)) return false;
        var existing = File.ReadAllText(CodexConfigPath);
        if (!existing.Contains(CodexBlockStart, StringComparison.Ordinal)) return false;
        WriteTextAtomic(CodexConfigPath, StripCodexBlock(existing).TrimEnd() + Environment.NewLine);
        return true;
    }

    private static string StripCodexBlock(string content)
    {
        var start = content.IndexOf(CodexBlockStart, StringComparison.Ordinal);
        if (start < 0) return content;
        var end = content.IndexOf(CodexBlockEnd, start, StringComparison.Ordinal);
        if (end < 0) return content[..start];
        end += CodexBlockEnd.Length;
        // Consome a quebra de linha que fecha o bloco.
        while (end < content.Length && (content[end] == '\r' || content[end] == '\n')) end++;
        return content[..start] + content[end..];
    }

    private static string BaseV1(string gatewayUrl) => $"{gatewayUrl.TrimEnd('/')}/v1";

    /// <summary>Variáveis de modelo que o AIPM escreve e precisa limpar antes de reescrever.</summary>
    private static readonly string[] ManagedModelVariables =
    {
        "ANTHROPIC_MODEL",
        "ANTHROPIC_DEFAULT_OPUS_MODEL",
        "ANTHROPIC_DEFAULT_SONNET_MODEL",
        "ANTHROPIC_DEFAULT_HAIKU_MODEL",
        "ANTHROPIC_DEFAULT_FABLE_MODEL",
    };

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Grava uma lista de variáveis de ambiente do VS Code no formato
    /// [{ "name": ..., "value": ... }] (o mesmo usado por
    /// claudeCode.environmentVariables) ou no formato objeto
    /// ({ "NOME": "valor" }) usado por terminal.integrated.env.windows.
    /// </summary>
    private static void ApplyEnvironmentVariables(
        JsonObject root, string key, string gatewayUrl, string localKey,
        IReadOnlyList<(string Name, string Value)>? modelVariables = null)
    {
        var values = new List<(string Name, string Value)>
        {
            ("ANTHROPIC_BASE_URL", gatewayUrl),
            ("ANTHROPIC_AUTH_TOKEN", localKey),
            ("OPENAI_BASE_URL", BaseV1(gatewayUrl)),
            ("OPENAI_API_KEY", localKey),
        };
        if (modelVariables is not null) values.AddRange(modelVariables);

        if (key == "claudeCode.environmentVariables")
        {
            var array = root[key] as JsonArray ?? new JsonArray();
            var names = values.Select(v => v.Name)
                .Concat(ManagedModelVariables)
                .ToHashSet(StringComparer.Ordinal);

            // Preserva o que o usuário configurou que não é nosso.
            var kept = array.OfType<JsonObject>()
                .Where(o => !names.Contains(o["name"]?.GetValue<string>() ?? string.Empty))
                .Select(o => o.DeepClone())
                .ToList();

            foreach (var (name, value) in values)
                kept.Add(new JsonObject { ["name"] = name, ["value"] = value });

            root[key] = new JsonArray(kept.ToArray());
            return;
        }

        var obj = root[key] as JsonObject ?? new JsonObject();
        // Apaga o mapa antigo de modelos: provedor novo, nomes novos.
        var written = values.Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var name in ManagedModelVariables)
        {
            if (!written.Contains(name)) obj.Remove(name);
        }
        foreach (var (name, value) in values) obj[name] = value;
        root[key] = obj;
    }

    private static bool IsOnPath(string fileName)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            return path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Any(dir => File.Exists(Path.Combine(dir, fileName)));
        }
        catch { return false; }
    }

    private static bool HasVsCodeExtension(string prefix)
    {
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var dir = Path.Combine(home, ".vscode", "extensions");
            return Directory.Exists(dir)
                   && Directory.EnumerateDirectories(dir, prefix + "*").Any();
        }
        catch { return false; }
    }

    private static JsonObject ReadOrCreate(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            // Settings corrompido: preserva o original antes de sobrescrever.
            var dir = Path.GetDirectoryName(path)!;
            File.Copy(path, Path.Combine(dir, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.bak"), overwrite: true);
            return new JsonObject();
        }
    }

    /// <summary>Quantos backups de cada arquivo ficam guardados.</summary>
    private const int BackupsToKeep = 5;

    private static void Backup(string path, string pattern = "settings.aipm-backup-*.json")
    {
        if (!File.Exists(path)) return;
        var dir = Path.GetDirectoryName(path)!;
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var target = Path.Combine(dir, pattern.Replace("*", stamp));
        // O carimbo tem resolução de segundo: dois "Aplicar" no mesmo segundo
        // batiam no mesmo nome e o File.Copy estourava com overwrite: false.
        if (!File.Exists(target)) File.Copy(path, target, overwrite: false);
        PruneBackups(dir, pattern);
    }

    /// <summary>
    /// Cada "Aplicar" grava um backup novo e nunca apagava os antigos: em um dia
    /// de testes ficaram 10 cópias do mesmo settings.json na pasta do VS Code e
    /// 9 do config.toml. Ficam as mais recentes — "Restaurar backup" usa a
    /// última, então o comportamento não muda.
    /// </summary>
    private static void PruneBackups(string dir, string pattern)
    {
        try
        {
            var old = Directory.GetFiles(dir, pattern)
                .OrderByDescending(f => f, StringComparer.Ordinal)
                .Skip(BackupsToKeep);
            foreach (var file in old) File.Delete(file);
        }
        catch (IOException) { /* poda é higiene: não pode impedir a integração */ }
        catch (UnauthorizedAccessException) { }
    }

    private static string? LatestBackup(string path, string pattern)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir is null || !Directory.Exists(dir)) return null;
        return Directory.GetFiles(dir, pattern)
            .OrderByDescending(f => f, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static void WriteAtomic(string path, JsonObject root)
        => WriteTextAtomic(path, root.ToJsonString(JsonOptions));

    private static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".{Path.GetFileName(path)}.tmp");
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
