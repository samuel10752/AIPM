using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AIPM.Desktop.Services;

/// <summary>
/// Uma sessão do Claude Code (ou do Codex) que está aberta agora, com o endpoint
/// que ela realmente tem no ambiente.
/// </summary>
public sealed record OpenSession(
    string Program,
    string Where,
    int Pid,
    DateTime Started,
    string Endpoint,
    bool UsesGateway,
    string Detail)
{
    public string State => UsesGateway ? "Usando o gateway" : "Fora do gateway";

    public string StartedLabel => Started.ToString("HH:mm:ss");
}

/// <summary>
/// Lê, dos processos em execução, para onde cada sessão está apontando.
///
/// A configuração no disco diz uma coisa; o processo que já está rodando pode ter
/// sido iniciado antes dela e continuar batendo no endereço antigo — ou, no caso
/// do app Claude Desktop, apontar direto para o provedor. Sem ler o ambiente do
/// processo não há como ver isso de fora.
/// </summary>
public sealed class SessionInspector
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;

    // Offsets x64 do Windows 10/11: PEB -> ProcessParameters -> Environment.
    private const int PebProcessParameters = 0x20;
    private const int ProcessParametersEnvironment = 0x80;
    private const int ProcessParametersEnvironmentSize = 0x3F0;

    /// <summary>
    /// Sessões abertas, do endereço para o mais próximo: as que não passam pelo
    /// gateway aparecem primeiro, que é o que precisa ser visto.
    /// </summary>
    public IReadOnlyList<OpenSession> FindOpenSessions(string gatewayUrl)
    {
        var sessions = new List<OpenSession>();
        foreach (var (pid, started, path) in EnumerateCliProcesses())
        {
            var program = DescribeProgram(path, out var where);
            if (program is null) continue;

            string endpoint;
            bool usesGateway;
            try
            {
                var env = ReadEnvironment(pid);
                var anthropic = Get(env, "ANTHROPIC_BASE_URL");
                var openai = Get(env, "OPENAI_BASE_URL");
                endpoint = anthropic ?? openai ?? "(padrão da Anthropic)";
                usesGateway = PointsTo(endpoint, gatewayUrl);
            }
            catch (Exception ex)
            {
                endpoint = $"(sem acesso ao processo: {ex.GetType().Name})";
                usesGateway = false;
            }

            sessions.Add(new OpenSession(program, where, pid, started, endpoint, usesGateway, path ?? "—"));
        }

        return sessions
            .OrderBy(s => s.UsesGateway)
            .ThenBy(s => s.Program)
            .ToList();
    }

    private static IEnumerable<(int Pid, DateTime Started, string? Path)> EnumerateCliProcesses()
    {
        foreach (var process in Process.GetProcesses())
        {
            string? path;
            try
            {
                if (process.ProcessName is not ("claude" or "codex")) continue;
                path = process.MainModule?.FileName;
            }
            catch
            {
                process.Dispose();
                continue;
            }

            // O app Claude Desktop também tem um "Claude.exe" (Electron): esse não é
            // sessão nenhuma, as sessões dele são os claude.exe filhos.
            if (path is not null && path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            {
                process.Dispose();
                continue;
            }

            DateTime started;
            try { started = process.StartTime; }
            catch
            {
                process.Dispose();
                continue;
            }

            yield return (process.Id, started, path);
            process.Dispose();
        }
    }

    private static string? DescribeProgram(string? path, out string where)
    {
        where = "—";
        if (path is null) return null;

        if (path.Contains(@"\extensions\anthropic.claude-code", StringComparison.OrdinalIgnoreCase))
        {
            where = "Extensão do VS Code";
            return "Claude Code";
        }
        if (path.Contains(@"\Claude-3p\claude-code\", StringComparison.OrdinalIgnoreCase))
        {
            where = "App Claude Desktop";
            return "Claude Code";
        }
        if (path.EndsWith(@"\codex.exe", StringComparison.OrdinalIgnoreCase))
        {
            where = "Codex";
            return "Codex";
        }

        where = "Terminal";
        return "Claude Code";
    }

    /// <summary>O endpoint da sessão é o mesmo host/porta do gateway?</summary>
    public static bool PointsTo(string endpoint, string gatewayUrl)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var candidate)) return false;
        if (!Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var gateway)) return false;
        if (candidate.Port != gateway.Port) return false;
        // localhost, 127.0.0.1 e ::1 são o mesmo lugar — o gateway escuta em 127.0.0.1
        // e o Claude Code costuma ser configurado com localhost.
        return (IsLoopback(candidate.Host) && IsLoopback(gateway.Host))
               || candidate.Host.Equals(gateway.Host, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLoopback(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
           || host == "127.0.0.1"
           || host == "::1"
           || host == "[::1]";

    private static string? Get(IReadOnlyDictionary<string, string> env, string key)
        => env.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static IReadOnlyDictionary<string, string> ReadEnvironment(int pid)
    {
        var handle = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException($"OpenProcess falhou (erro {Marshal.GetLastWin32Error()}).");

        try
        {
            var info = new ProcessBasicInformation();
            if (NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) != 0)
                throw new InvalidOperationException("NtQueryInformationProcess falhou.");

            var parameters = ReadPointer(handle, info.PebBaseAddress + PebProcessParameters);
            var environment = ReadPointer(handle, parameters + ProcessParametersEnvironment);
            var size = (int)ReadPointer(handle, parameters + ProcessParametersEnvironmentSize).ToInt64();
            if (environment == IntPtr.Zero || size <= 0 || size > 4 * 1024 * 1024)
                throw new InvalidOperationException("Bloco de ambiente vazio.");

            var buffer = new byte[size];
            if (!ReadProcessMemory(handle, environment, buffer, size, out var read) || read <= 0)
                throw new InvalidOperationException("ReadProcessMemory do ambiente falhou.");

            return Parse(buffer, read);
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
            if (entry[0] == '=') continue;
            var split = entry.IndexOf('=');
            if (split <= 0) continue;
            result[entry[..split]] = entry[(split + 1)..];
        }
        return result;
    }

    private static IntPtr ReadPointer(IntPtr handle, IntPtr address)
    {
        var buffer = new byte[IntPtr.Size];
        if (!ReadProcessMemory(handle, address, buffer, buffer.Length, out var read) || read != buffer.Length)
            throw new InvalidOperationException($"ReadProcessMemory em 0x{address:X} falhou.");
        return IntPtr.Size == 8 ? (IntPtr)BitConverter.ToInt64(buffer) : (IntPtr)BitConverter.ToInt32(buffer);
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
