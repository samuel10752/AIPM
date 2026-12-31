using AIPM.Desktop.Services;
using Microsoft.Win32;
using Xunit;

namespace AIPM.Desktop.Tests;

/// <summary>
/// O início automático é o que mantém o gateway de pé entre reinícios — sem
/// ele, o Claude Code e o VS Code ficam sem provedor depois de um boot.
/// Os testes usam uma subchave própria e apagam no fim.
/// </summary>
public class StartupServiceTests : IDisposable
{
    private readonly string _root;
    private readonly string _keyPath;
    private readonly string _exePath;
    private readonly StartupService _service;

    public StartupServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "aipm-startup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _exePath = Path.Combine(_root, "AIPM.exe");
        File.WriteAllText(_exePath, "stub");

        _keyPath = $@"Software\AIPM-Testes-{Guid.NewGuid():N}";
        _service = new StartupService(_keyPath, "AIPM", () => _exePath);
    }

    public void Dispose()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false); } catch { }
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    /// <summary>
    /// O MSI grava a entrada em HKLM (todos os usuários). Quando ela existe, o
    /// app não pode criar uma segunda em HKCU: dois processos disputariam a 8765.
    /// </summary>
    [Fact]
    public void Entrada_do_instalador_conta_como_ligada_e_nao_duplica()
    {
        var machineKeyPath = $@"Software\AIPM-Testes-Maq-{Guid.NewGuid():N}";
        using (var key = Registry.CurrentUser.CreateSubKey(machineKeyPath, writable: true))
            key!.SetValue("AIPM", $"\"{_exePath}\" {StartupService.TrayArgument}");

        try
        {
            var service = new StartupService(_keyPath, "AIPM", () => _exePath,
                () => Registry.CurrentUser.OpenSubKey(machineKeyPath, writable: false));

            Assert.True(service.IsMachineLevel);
            Assert.True(service.IsEnabled);

            var result = service.Enable();

            Assert.True(result.Success);
            Assert.Contains("instalação", result.Message);
            Assert.Null(service.RegisteredCommand);   // nada gravado em HKCU
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(machineKeyPath, throwOnMissingSubKey: false); } catch { }
        }
    }

    [Fact]
    public void Enable_grava_o_caminho_entre_aspas_com_o_argumento_de_bandeja()
    {
        Assert.False(_service.IsEnabled);

        var result = _service.Enable();

        Assert.True(result.Success);
        Assert.True(_service.IsEnabled);

        var command = _service.RegisteredCommand;
        Assert.NotNull(command);
        Assert.Equal($"\"{_exePath}\" {StartupService.TrayArgument}", command);
    }

    [Fact]
    public void Disable_remove_a_entrada_e_e_idempotente()
    {
        _service.Enable();
        Assert.True(_service.IsEnabled);

        Assert.True(_service.Disable().Success);
        Assert.False(_service.IsEnabled);

        // Segundo Disable não pode explodir.
        Assert.True(_service.Disable().Success);
    }

    [Fact]
    public void Enable_falha_quando_o_executavel_nao_existe()
    {
        var service = new StartupService(_keyPath, "AIPM", () => Path.Combine(_root, "nao-existe.exe"));

        var result = service.Enable();

        Assert.False(result.Success);
        Assert.False(service.IsEnabled);
    }

    [Fact]
    public void Entrada_de_outro_caminho_nao_conta_como_habilitada()
    {
        // Instalação antiga apontando para outra pasta: não é o app atual.
        using (var key = Registry.CurrentUser.CreateSubKey(_keyPath, writable: true))
            key!.SetValue("AIPM", "\"C:\\outra\\pasta\\AIPM.exe\" --tray");

        Assert.False(_service.IsEnabled);
    }
}
