using System.Text.Json.Nodes;
using AIPM.Desktop.Services;
using Xunit;

namespace AIPM.Desktop.Tests;

public class ClaudeCodeIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aipm-desktop-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _home;
    private readonly string _appData;
    private readonly ClaudeCodeIntegrationService _service;

    public ClaudeCodeIntegrationTests()
    {
        _home = Path.Combine(_root, "home");
        _appData = Path.Combine(_root, "appdata");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_appData);
        _service = new ClaudeCodeIntegrationService(_home, _appData);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// A lista de modelos do Claude Code é fixa (Default/Opus/Sonnet/Haiku/Fable): ela
    /// não mostra os modelos do provedor. O que dá para fazer é apontar cada família
    /// para o modelo equivalente do provedor ativo — foi o que fez "Opus" mandar
    /// `claude-opus-5.5` (nome da Beta) em vez de `claude-opus-5-6` e voltar 404.
    /// </summary>
    [Fact]
    public void Mapa_de_familias_escolhe_o_melhor_modelo_de_cada_uma()
    {
        var provider = new AIPM.Core.Entities.Provider
        {
            Name = "Provedor Beta",
            BaseUrl = "https://beta.exemplo.com/v1",
            PrimaryModel = "claude-sonnet-5.5",
        };
        var models = new[]
        {
            "claude-opus-4.6", "claude-opus-5", "claude-opus-5.5", "opus-5.5",
            "claude-sonnet-5.5", "claude-haiku-5.5", "claude-fable-5.2", "gpt-6.3-astra",
        }.Select(id => new AIPM.Core.Entities.ProviderModel { ProviderId = provider.Id, ModelId = id, IsEnabled = true })
         .ToList();

        var map = ProviderModelFamilies.Map(provider, models).ToDictionary(v => v.Name, v => v.Value);

        // ANTHROPIC_MODEL fica fora de propósito: vazaria para o app Claude Desktop.
        Assert.False(map.ContainsKey("ANTHROPIC_MODEL"));
        Assert.Equal("claude-opus-5.5", map["ANTHROPIC_DEFAULT_OPUS_MODEL"]);
        Assert.Equal("claude-sonnet-5.5", map["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("claude-haiku-5.5", map["ANTHROPIC_DEFAULT_HAIKU_MODEL"]);
        Assert.Equal("claude-fable-5.2", map["ANTHROPIC_DEFAULT_FABLE_MODEL"]);
    }

    [Fact]
    public void Familia_que_o_provedor_nao_tem_fica_de_fora()
    {
        var provider = new AIPM.Core.Entities.Provider { Name = "Só token", PrimaryModel = "gpt-6.3-astra" };
        var models = new[] { "gpt-6.3-astra", "gpt-6.2-sol" }
            .Select(id => new AIPM.Core.Entities.ProviderModel { ProviderId = provider.Id, ModelId = id })
            .ToList();

        var map = ProviderModelFamilies.Map(provider, models).ToDictionary(v => v.Name, v => v.Value);

        Assert.False(map.ContainsKey("ANTHROPIC_MODEL"));
        Assert.False(map.ContainsKey("ANTHROPIC_DEFAULT_OPUS_MODEL"));
        Assert.Empty(map);
    }

    [Fact]
    public void Aplicar_no_VS_Code_grava_as_familias_nos_dois_lugares_e_limpa_as_antigas()
    {
        var destino = Path.Combine(_appData, "Code", "User", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
        File.WriteAllText(destino, """
            { "claudeCode.environmentVariables": [
                { "name": "ANTHROPIC_DEFAULT_OPUS_MODEL", "value": "claude-opus-4.6" },
                { "name": "OUTRA_COISA", "value": "fica" } ] }
            """);

        var vars = new (string, string)[]
        {
            ("ANTHROPIC_DEFAULT_OPUS_MODEL", "claude-opus-5.5"),
            ("ANTHROPIC_DEFAULT_SONNET_MODEL", "claude-sonnet-5.5"),
        };
        var result = _service.ApplyVsCode("http://127.0.0.1:8765", "chave-local-123", null, vars);

        Assert.True(result.Success);
        var json = JsonNode.Parse(File.ReadAllText(destino))!;
        var lista = json["claudeCode.environmentVariables"]!.AsArray()
            .Select(o => (o!["name"]!.GetValue<string>(), o["value"]!.GetValue<string>()))
            .ToDictionary(t => t.Item1, t => t.Item2);

        Assert.Equal("claude-opus-5.5", lista["ANTHROPIC_DEFAULT_OPUS_MODEL"]); // trocado
        Assert.Equal("claude-sonnet-5.5", lista["ANTHROPIC_DEFAULT_SONNET_MODEL"]);
        Assert.Equal("fica", lista["OUTRA_COISA"]);                            // preservado
        Assert.Equal("http://127.0.0.1:8765", lista["ANTHROPIC_BASE_URL"]);

        var terminal = json["terminal.integrated.env.windows"]!.AsObject();
        Assert.Equal("claude-opus-5.5", terminal["ANTHROPIC_DEFAULT_OPUS_MODEL"]!.GetValue<string>());
        // Família que não veio desta vez sai do arquivo, senão fica apontando para outro provedor.
        Assert.False(terminal.ContainsKey("ANTHROPIC_DEFAULT_HAIKU_MODEL"));
    }

    [Fact]
    public void Aplicar_no_Claude_Code_grava_as_familias_no_env()
    {
        var vars = new (string, string)[] { ("ANTHROPIC_DEFAULT_OPUS_MODEL", "claude-opus-5.5") };

        _service.ApplyClaudeCode("http://127.0.0.1:8765", "chave-local-123", vars);

        var env = JsonNode.Parse(File.ReadAllText(Path.Combine(_home, ".claude", "settings.json")))!["env"]!;
        Assert.Equal("claude-opus-5.5", env["ANTHROPIC_DEFAULT_OPUS_MODEL"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:8765", env["ANTHROPIC_BASE_URL"]!.GetValue<string>());
    }

    /// <summary>
    /// Cada "Aplicar" grava um backup; sem poda a pasta do VS Code acumulou 10
    /// cópias do mesmo settings.json num único dia de testes.
    /// </summary>
    [Fact]
    public void Backups_antigos_sao_podados()
    {
        var dir = Path.Combine(_home, ".claude");
        Directory.CreateDirectory(dir);
        var settings = Path.Combine(dir, "settings.json");
        File.WriteAllText(settings, """{"theme":"dark"}""");

        // Backups de dias anteriores, com carimbos distintos.
        for (var dia = 1; dia <= 8; dia++)
            File.WriteAllText(Path.Combine(dir, $"settings.aipm-backup-2026120{dia}-120000.json"), "{}");

        _service.ApplyClaudeCode("http://127.0.0.1:8765", "chave-local-123");

        var backups = Directory.GetFiles(dir, "settings.aipm-backup-*.json");
        Assert.Equal(5, backups.Length);
        // O mais recente é o que "Restaurar backup" usa: tem de ser o de agora.
        var maisRecente = backups.OrderByDescending(f => f, StringComparer.Ordinal).First();
        Assert.Contains("theme", File.ReadAllText(maisRecente));
    }

    [Fact]
    public void Apply_preserva_configuracoes_alheias_e_faz_backup()
    {
        var dir = Path.Combine(_home, ".claude");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"),
            """{"theme":"dark","env":{"FOO":"bar"}}""");

        var result = _service.ApplyClaudeCode("http://127.0.0.1:8765", "chave-local-123");

        Assert.True(result.Success);
        var root = JsonNode.Parse(File.ReadAllText(_service.ClaudeCodeSettingsPath))!.AsObject();
        Assert.Equal("dark", root["theme"]!.GetValue<string>());
        Assert.Equal("bar", root["env"]!["FOO"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:8765", root["env"]!["ANTHROPIC_BASE_URL"]!.GetValue<string>());
        Assert.Equal("chave-local-123", root["env"]!["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>());
        Assert.Single(Directory.GetFiles(dir, "settings.aipm-backup-*.json"));
    }

    [Fact]
    public void Restore_volta_ao_estado_anterior()
    {
        var dir = Path.Combine(_home, ".claude");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "settings.json"), """{"theme":"dark"}""");

        Assert.True(_service.ApplyClaudeCode("http://127.0.0.1:8765", "chave-1").Success);
        var restored = _service.RestoreClaudeCode();

        Assert.True(restored.Success);
        var root = JsonNode.Parse(File.ReadAllText(_service.ClaudeCodeSettingsPath))!.AsObject();
        Assert.Equal("dark", root["theme"]!.GetValue<string>());
        Assert.Null(root["env"]);
    }

    [Fact]
    public void Apply_vscode_usa_terminal_integrado_sem_chave_externa()
    {
        var result = _service.ApplyVsCode("http://127.0.0.1:8765", "chave-local-123");

        Assert.True(result.Success);
        var root = JsonNode.Parse(File.ReadAllText(_service.VsCodeSettingsPath))!.AsObject();
        var env = root["terminal.integrated.env.windows"]!.AsObject();
        Assert.Equal("http://127.0.0.1:8765", env["ANTHROPIC_BASE_URL"]!.GetValue<string>());
        Assert.Equal("chave-local-123", env["ANTHROPIC_AUTH_TOKEN"]!.GetValue<string>());
        Assert.Null(root["env"]);
    }

    [Fact]
    public void IsClaudeCodeConfigured_detecta_apontamento()
    {
        Assert.False(_service.IsClaudeCodeConfigured("http://127.0.0.1:8765"));
        _service.ApplyClaudeCode("http://127.0.0.1:8765", "chave-1");
        Assert.True(_service.IsClaudeCodeConfigured("http://127.0.0.1:8765"));
        Assert.False(_service.IsClaudeCodeConfigured("http://127.0.0.1:9999"));
    }

    [Fact]
    public void Apply_vscode_configura_a_extensao_do_claude_code_e_preserva_o_resto()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_service.VsCodeSettingsPath)!);
        File.WriteAllText(_service.VsCodeSettingsPath,
            """{"editor.fontSize":14,"claudeCode.environmentVariables":[{"name":"MEU_TOKEN","value":"x"}]}""");

        var result = _service.ApplyVsCode("http://127.0.0.1:8765", "chave-local-123");

        Assert.True(result.Success);
        var root = JsonNode.Parse(File.ReadAllText(_service.VsCodeSettingsPath))!.AsObject();
        Assert.Equal(14, root["editor.fontSize"]!.GetValue<int>());

        var list = root["claudeCode.environmentVariables"]!.AsArray();
        Assert.Contains(list, n => n!["name"]!.GetValue<string>() == "MEU_TOKEN");
        Assert.Contains(list, n => n!["name"]!.GetValue<string>() == "ANTHROPIC_BASE_URL"
                                   && n["value"]!.GetValue<string>() == "http://127.0.0.1:8765");
        Assert.Contains(list, n => n!["name"]!.GetValue<string>() == "ANTHROPIC_AUTH_TOKEN"
                                   && n["value"]!.GetValue<string>() == "chave-local-123");
        Assert.True(_service.IsVsCodeConfigured("http://127.0.0.1:8765"));
    }

    [Fact]
    public void Apply_vscode_duas_vezes_nao_duplica_variaveis()
    {
        _service.ApplyVsCode("http://127.0.0.1:8765", "chave-1");
        _service.ApplyVsCode("http://127.0.0.1:8765", "chave-2");

        var root = JsonNode.Parse(File.ReadAllText(_service.VsCodeSettingsPath))!.AsObject();
        var names = root["claudeCode.environmentVariables"]!.AsArray()
            .Select(n => n!["name"]!.GetValue<string>()).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void Apply_vscode_grava_o_bloco_do_codex_apontando_para_o_gateway()
    {
        var result = _service.ApplyVsCode("http://127.0.0.1:8765", "chave-local-123");

        Assert.True(result.Success);
        Assert.True(File.Exists(_service.CodexConfigPath));
        var toml = File.ReadAllText(_service.CodexConfigPath);
        Assert.Contains("[model_providers.aipm]", toml, StringComparison.Ordinal);
        Assert.Contains("base_url = \"http://127.0.0.1:8765/v1\"", toml, StringComparison.Ordinal);
        // A chave vai no cabeçalho, não em env_key — ver SettingsViewModelTests.
        Assert.Contains("http_headers = { \"Authorization\" = \"Bearer chave-local-123\" }", toml, StringComparison.Ordinal);
        Assert.True(_service.IsCodexConfigured("http://127.0.0.1:8765"));
    }

    [Fact]
    public void Restore_remove_so_o_bloco_do_codex_e_mantem_o_resto()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_service.CodexConfigPath)!);
        File.WriteAllText(_service.CodexConfigPath, "model = \"gpt-6.3-astra\"\n");

        _service.ApplyVsCode("http://127.0.0.1:8765", "chave-1");
        Assert.True(_service.RemoveCodexConfig());

        var toml = File.ReadAllText(_service.CodexConfigPath);
        Assert.Contains("model = \"gpt-6.3-astra\"", toml, StringComparison.Ordinal);
        Assert.DoesNotContain("[model_providers.aipm]", toml, StringComparison.Ordinal);
        Assert.False(_service.RemoveCodexConfig());
    }

    [Fact]
    public void Apply_vscode_recupera_settings_corrompido_sem_perder_o_original()
    {
        var dir = Path.GetDirectoryName(_service.VsCodeSettingsPath)!;
        Directory.CreateDirectory(dir);
        File.WriteAllText(_service.VsCodeSettingsPath, "isto nao e json");

        var result = _service.ApplyVsCode("http://127.0.0.1:8765", "chave-1");

        Assert.True(result.Success);
        Assert.Single(Directory.GetFiles(dir, "settings.corrupt-*.bak"));
        Assert.True(_service.IsVsCodeConfigured("http://127.0.0.1:8765"));
        Assert.True(_service.IsCodexConfigured("http://127.0.0.1:8765"));
    }
}
