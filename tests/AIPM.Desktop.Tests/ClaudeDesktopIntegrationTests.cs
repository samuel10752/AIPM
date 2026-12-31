using System.IO;
using System.Text.Json.Nodes;
using AIPM.Desktop.Services;
using Xunit;

namespace AIPM.Desktop.Tests;

/// <summary>
/// O app Claude Desktop guarda o provedor num JSON próprio. Estes testes usam uma
/// pasta temporária no lugar de %LOCALAPPDATA% — nada toca a configuração de verdade.
/// </summary>
public class ClaudeDesktopIntegrationTests : IDisposable
{
    private const string Gateway = "http://127.0.0.1:8765";
    private const string Provedor = "https://api.exemplo.com";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "aipm-desktop-" + Guid.NewGuid().ToString("N"));
    private readonly ClaudeDesktopIntegrationService _service;

    public ClaudeDesktopIntegrationTests()
    {
        // isAppRunning fixo: num teste, o Claude Desktop aberto na máquina não pode
        // mudar o resultado.
        _service = new ClaudeDesktopIntegrationService(_root, () => false);
        Directory.CreateDirectory(_service.ConfigDirectory);
        File.WriteAllText(ConfigFile(), new JsonObject
        {
            ["inferenceProvider"] = "gateway",
            ["inferenceGatewayBaseUrl"] = Provedor,
            ["inferenceGatewayApiKey"] = "chave-do-provedor",
            ["inferenceCredentialKind"] = "static",
        }.ToJsonString());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string ConfigFile() => Path.Combine(_service.ConfigDirectory, "a2806656.json");

    private JsonNode Read() => JsonNode.Parse(File.ReadAllText(ConfigFile()))!;

    [Fact]
    public void Enxerga_que_o_app_aponta_para_o_provedor_e_nao_para_o_gateway()
    {
        Assert.True(_service.IsInstalled());
        Assert.Equal(Provedor, _service.CurrentGatewayUrl());
        Assert.False(_service.IsConfigured(Gateway));
        Assert.True(_service.PointsSomewhereElse(Gateway));
    }

    [Fact]
    public void Apontar_para_o_gateway_grava_endereco_e_chave_e_preserva_o_resto()
    {
        var result = _service.Apply(Gateway, "chave-local");

        Assert.True(result.Success);
        var json = Read();
        Assert.Equal(Gateway, json["inferenceGatewayBaseUrl"]!.GetValue<string>());
        Assert.Equal("chave-local", json["inferenceGatewayApiKey"]!.GetValue<string>());
        Assert.Equal("static", json["inferenceCredentialKind"]!.GetValue<string>()); // não é nosso: intacto
        Assert.True(_service.IsConfigured(Gateway));
    }

    [Fact]
    public void Restaurar_devolve_a_configuracao_anterior()
    {
        _service.Apply(Gateway, "chave-local");
        Assert.Equal(Gateway, Read()["inferenceGatewayBaseUrl"]!.GetValue<string>());

        var restore = _service.Restore();

        Assert.True(restore.Success);
        Assert.Equal(Provedor, Read()["inferenceGatewayBaseUrl"]!.GetValue<string>());
        Assert.Equal("chave-do-provedor", Read()["inferenceGatewayApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void Restaurar_sem_backup_avisa_em_vez_de_estourar()
    {
        var result = _service.Restore();

        Assert.False(result.Success);
        Assert.Contains("backup", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sem_o_app_instalado_nao_faz_nada()
    {
        var semApp = new ClaudeDesktopIntegrationService(Path.Combine(_root, "outro"), () => false);

        Assert.False(semApp.IsInstalled());
        Assert.Empty(semApp.ConfigFiles());
        Assert.False(semApp.Apply(Gateway, "chave").Success);
    }

    /// <summary>
    /// Com o app aberto ele regrava o JSON por cima (aconteceu de verdade: a
    /// configuração voltou para o provedor antigo segundos depois). Melhor recusar.
    /// </summary>
    [Fact]
    public void Com_o_app_aberto_recusa_em_vez_de_gravar_a_toa()
    {
        var aberto = new ClaudeDesktopIntegrationService(_root, () => true);

        var result = aberto.Apply(Gateway, "chave-local");

        Assert.False(result.Success);
        Assert.Contains("feche o app", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Provedor, Read()["inferenceGatewayBaseUrl"]!.GetValue<string>());
    }

    [Fact]
    public void Restaurar_com_o_app_aberto_tambem_recusa()
    {
        _service.Apply(Gateway, "chave-local");
        var aberto = new ClaudeDesktopIntegrationService(_root, () => true);

        Assert.False(aberto.Restore().Success);
        Assert.Equal(Gateway, Read()["inferenceGatewayBaseUrl"]!.GetValue<string>());
    }

    /// <summary>
    /// O JSON diz o que está gravado; o log do app diz o que ele usou no último
    /// início. Mostrar os dois é o que separa "apliquei" de "aplicou de verdade".
    /// </summary>
    [Fact]
    public void Le_do_log_do_app_o_endereco_que_ele_esta_usando()
    {
        Directory.CreateDirectory(_service.LogDirectory);
        File.WriteAllText(Path.Combine(_service.LogDirectory, "main.log"),
            "2026-12-31 12:05:30 [info] [custom-3p] inference apiHost=http://127.0.0.1:8765/\n"
            + "2026-12-31 12:09:30 [info] [custom-3p] inference apiHost=https://api.exemplo.com/\n");

        Assert.Equal("https://api.exemplo.com", _service.AppliedHost());
    }

    [Fact]
    public void Sem_log_nao_inventa_endereco()
    {
        Assert.Null(_service.AppliedHost());
    }

    [Fact]
    public void Configuracao_sem_provedor_de_gateway_fica_intacta()
    {
        File.WriteAllText(ConfigFile(), new JsonObject { ["inferenceProvider"] = "anthropic" }.ToJsonString());

        var result = _service.Apply(Gateway, "chave-local");

        Assert.False(result.Success);
        Assert.Equal("anthropic", Read()["inferenceProvider"]!.GetValue<string>());
    }
}
