using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AipmLive;

/// <summary>
/// Lê o bloco de ambiente de um processo já em execução.
///
/// Existe por um motivo específico: quando o VS Code (ou o terminal) abre uma sessão
/// do Claude Code, o CLI herda as variáveis do momento em que foi iniciado. Um processo
/// antigo continua batendo no endpoint antigo mesmo depois de o AIPM reescrever as
/// configurações, e não há como ver isso de fora sem ler o ambiente do processo.
///
/// Caminho x64: PEB -> ProcessParameters -> Environment / EnvironmentSize.
/// </summary>
internal static class ProcessEnv
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;

    // Offsets x64 do Windows 10/11.
    private const int PebProcessParameters = 0x20;
    private const int ProcessParametersEnvironment = 0x80;
    private const int ProcessParametersEnvironmentSize = 0x3F0;

    public static IReadOnlyDictionary<string, string> Read(int pid)
    {
        var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException($"OpenProcess falhou para o pid {pid} (erro {Marshal.GetLastWin32Error()}).");

        try
        {
            var info = new ProcessBasicInformation();
            var status = NtQueryInformationProcess(
                handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _);
            if (status != 0)
                throw new InvalidOperationException($"NtQueryInformationProcess falhou (status 0x{status:X}).");

            var parameters = ReadPointer(handle, info.PebBaseAddress + PebProcessParameters);
            var environment = ReadPointer(handle, parameters + ProcessParametersEnvironment);
            var size = (int)ReadPointer(handle, parameters + ProcessParametersEnvironmentSize).ToInt64();
            if (environment == IntPtr.Zero || size <= 0 || size > 4 * 1024 * 1024)
                throw new InvalidOperationException("Bloco de ambiente vazio ou fora do esperado.");

            var buffer = new byte[size];
            if (!ReadProcessMemory(handle, environment, buffer, size, out var read) || read <= 0)
                throw new InvalidOperationException($"ReadProcessMemory do ambiente falhou (erro {Marshal.GetLastWin32Error()}).");

            return Parse(buffer, (int)read);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static IReadOnlyDictionary<string, string> Parse(byte[] buffer, int length)
    {
        var text = Encoding.Unicode.GetString(buffer, 0, length);
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = entry.IndexOf('=');
            if (split <= 0) continue;
            // Variáveis que começam com '=' são o diretório atual da unidade (formato interno).
            if (entry[0] == '=') continue;
            result[entry[..split]] = entry[(split + 1)..];
        }
        return result;
    }

    private static IntPtr ReadPointer(IntPtr handle, IntPtr address)
    {
        var buffer = new byte[IntPtr.Size];
        if (!ReadProcessMemory(handle, address, buffer, buffer.Length, out var read) || read != buffer.Length)
            throw new InvalidOperationException($"ReadProcessMemory em 0x{address:X} falhou (erro {Marshal.GetLastWin32Error()}).");
        return IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(buffer) : (IntPtr)BitConverter.ToInt32(buffer);
    }

    /// <summary>Processos cujo executável é o CLI do Claude Code, com início e linha de comando.</summary>
    public static IEnumerable<(int Pid, DateTime Started, string? Path)> FindClaudeProcesses()
    {
        foreach (var process in Process.GetProcessesByName("claude"))
        {
            using (process)
            {
                DateTime started;
                string? path = null;
                try { started = process.StartTime; } catch { continue; }
                try { path = process.MainModule?.FileName; } catch { }
                yield return (process.Id, started, path);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr process, IntPtr address, byte[] buffer, int size, out int read);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr process, int klass, ref ProcessBasicInformation info, int size, out int returned);
}
