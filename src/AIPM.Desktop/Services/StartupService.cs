using System.IO;
using Microsoft.Win32;

namespace AIPM.Desktop.Services;

/// <summary>
/// Início automático com o Windows, por uma entrada em
/// <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.
///
/// Só o usuário atual é afetado (HKCU, não HKLM) e nada exige administrador.
/// O app entra na bandeja: o gateway precisa estar de pé para o Claude Code e o
/// VS Code funcionarem, então ele sobe junto com a sessão.
/// </summary>
public sealed class StartupService
{
    /// <summary>Argumento que faz o app subir só na bandeja, sem abrir a janela.</summary>
    public const string TrayArgument = "--tray";

    private const string DefaultRunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string DefaultValueName = "AIPM";

    private readonly string _runKeyPath;
    private readonly string _valueName;
    private readonly Func<string?> _executablePath;
    private readonly Func<RegistryKey?> _machineRunKey;

    public StartupService(
        string? runKeyPath = null,
        string? valueName = null,
        Func<string?>? executablePath = null,
        Func<RegistryKey?>? machineRunKey = null)
    {
        _runKeyPath = runKeyPath ?? DefaultRunKey;
        _valueName = valueName ?? DefaultValueName;
        _executablePath = executablePath ?? DefaultExecutablePath;
        // Injetável para teste: HKLM de verdade exige administrador.
        _machineRunKey = machineRunKey ?? (() => Registry.LocalMachine.OpenSubKey(_runKeyPath, writable: false));
    }

    /// <summary>Caminho do executável do próprio app.</summary>
    public string? ExecutablePath => _executablePath();

    /// <summary>Comando gravado no registro (entre aspas por causa dos espaços).</summary>
    public string? RegisteredCommand
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
                return key?.GetValue(_valueName) as string;
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// Entrada gravada pelo MSI em HKLM: vale para todos os usuários e é o que
    /// faz o app subir junto com o Windows desde a instalação.
    /// </summary>
    public string? MachineCommand
    {
        get
        {
            try
            {
                using var key = _machineRunKey();
                return key?.GetValue(_valueName) as string;
            }
            catch { return null; }
        }
    }

    /// <summary>O início automático vem do instalador (HKLM), não da caixa do app.</summary>
    public bool IsMachineLevel => PointsTo(MachineCommand, ExecutablePath);

    public bool IsEnabled => IsMachineLevel || PointsTo(RegisteredCommand, ExecutablePath);

    private static bool PointsTo(string? command, string? exe)
        => !string.IsNullOrWhiteSpace(command) && exe is not null
           && command.Contains(exe, StringComparison.OrdinalIgnoreCase);

    /// <summary>Liga o início automático. Devolve uma mensagem para a tela.</summary>
    public IntegrationResult Enable()
    {
        var exe = ExecutablePath;
        if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe))
            return new IntegrationResult(false, "Não foi possível localizar o executável do AIPM.");

        // Já vem ligado pelo instalador: não cria uma segunda entrada, senão dois
        // processos sobem e o segundo perde a porta 8765.
        if (IsMachineLevel)
            return new IntegrationResult(true,
                "O AIPM já abre com o Windows pela entrada criada na instalação.");

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_runKeyPath, writable: true);
            if (key is null) return new IntegrationResult(false, "Não foi possível abrir a chave de inicialização.");
            key.SetValue(_valueName, $"\"{exe}\" {TrayArgument}");
            return new IntegrationResult(true,
                "O AIPM vai abrir junto com o Windows, na bandeja. O gateway sobe junto.");
        }
        catch (Exception ex) { return new IntegrationResult(false, $"Falha ao gravar a inicialização: {ex.Message}"); }
    }

    /// <summary>Desliga o início automático (idempotente).</summary>
    public IntegrationResult Disable()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: true))
            {
                if (key?.GetValue(_valueName) is not null) key.DeleteValue(_valueName, throwOnMissingValue: false);
            }

            // A entrada do instalador fica em HKLM: só sai com administrador.
            if (IsMachineLevel)
                return new IntegrationResult(false,
                    "A entrada do usuário foi removida, mas a da instalação (todos os usuários) continua: " +
                    "para tirá-la é preciso reinstalar sem o início automático ou apagar " +
                    $@"HKLM\{_runKeyPath}\{_valueName} como administrador.");

            return new IntegrationResult(true, "O AIPM não abre mais sozinho com o Windows.");
        }
        catch (Exception ex) { return new IntegrationResult(false, $"Falha ao remover a inicialização: {ex.Message}"); }
    }

    private static string? DefaultExecutablePath()
    {
        try
        {
            // AppContext.BaseDirectory é a pasta do AIPM.exe — funciona tanto no
            // build de desenvolvimento quanto no MSI.
            var exe = Path.Combine(AppContext.BaseDirectory, "AIPM.exe");
            if (File.Exists(exe)) return exe;
            return Environment.ProcessPath;
        }
        catch { return null; }
    }
}
