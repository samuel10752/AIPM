using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using AIPM.Core.Entities;

namespace AIPM.Gateway;

/// <summary>
/// Descobre qual processo falou com o gateway.
///
/// Só o loopback conversa com ele, então a porta remota da conexão é a porta
/// local do socket do cliente: dá para achar o dono na tabela de TCP do Windows
/// e, a partir do processo, subir a árvore de pais — é isso que separa o Claude
/// Code rodando **dentro do VS Code** do mesmo Claude Code **no terminal**, que
/// mandam exatamente os mesmos cabeçalhos.
/// </summary>
public static class ClientIdentity
{
    /// <summary>
    /// Resolve o cliente pela conexão e, se a conexão já sumiu, pelo User-Agent.
    /// A porta é a remota vista pelo servidor (<c>HttpContext.Connection.RemotePort</c>).
    /// </summary>
    public static ClientInfo Resolve(IPAddress? address, int port, string? userAgent)
    {
        var pid = FindOwningProcess(port);
        if (pid != 0)
        {
            var info = Describe(pid);
            if (info is not null) return info;
        }

        return FromUserAgent(userAgent);
    }

    /// <summary>Fallback quando não há processo: o que o cliente se declara.</summary>
    public static ClientInfo FromUserAgent(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return ClientInfo.Unknown;
        var agent = userAgent.Trim();

        if (agent.Contains("claude-cli", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Claude Code", agent);
        if (agent.Contains("codex", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Codex", agent);
        if (agent.Contains("curl", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("curl", agent);
        if (agent.Contains("python", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Script Python", agent);
        if (agent.Contains("node", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Script Node", agent);
        if (agent.Contains("insomnia", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Insomnia", agent);
        if (agent.Contains("postman", StringComparison.OrdinalIgnoreCase)) return new ClientInfo("Postman", agent);

        var shortAgent = agent.Length > 48 ? agent[..48] : agent;
        return new ClientInfo(shortAgent, agent);
    }

    /// <summary>Nome amigável a partir do processo e da cadeia de pais.</summary>
    private static ClientInfo? Describe(int pid)
    {
        var chain = ParentChain(pid, depth: 5);
        if (chain.Count == 0) return null;

        var executable = chain[0].Name;
        var host = Classify(chain);      // VS Code, Terminal, Claude Desktop...
        var program = ProgramName(executable);

        var detail = host is null ? executable : $"{host} · {executable}";
        return new ClientInfo(program, detail);
    }

    private static string ProgramName(string executable) => executable.ToLowerInvariant() switch
    {
        "claude" => "Claude Code",
        "codex" or "codex-x86_64-pc-windows-msvc" => "Codex",
        "code" or "code-insiders" => "VS Code",
        "windows terminal" or "windowsterminal" or "wt" => "Terminal",
        _ => Path.GetFileNameWithoutExtension(executable),
    };

    /// <summary>
    /// Olha a cadeia inteira (o CLI é filho do terminal, que é filho do VS Code).
    /// </summary>
    private static string? Classify(IReadOnlyList<(int Pid, string Name)> chain)
    {
        foreach (var (_, name) in chain)
        {
            var lower = name.ToLowerInvariant();
            if (lower is "claude" && chain.Count == 1) return "Claude Desktop";
            if (lower is "code" or "code-insiders") return "VS Code";
            if (lower is "wt" or "windowsterminal" or "windows terminal") return "Terminal";
            if (lower is "cmd" or "powershell" or "pwsh" or "bash" or "wsl") return "Terminal";
        }

        // Sem pai reconhecível: se é o próprio Claude Desktop, diz isso.
        var first = chain[0].Name.ToLowerInvariant();
        return first == "claude" ? "Claude Desktop" : null;
    }

    // ------------------------------------------------------------------ Windows

    private static int FindOwningProcess(int port)
    {
        if (port <= 0) return 0;
        var buffer = IntPtr.Zero;
        try
        {
            var size = 0;
            var result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
            if (result != ErrorInsufficientBuffer) return 0;

            buffer = Marshal.AllocHGlobal(size);
            result = GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidConnections, 0);
            if (result != 0) return 0;

            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<TcpRowOwnerPid>();
            var row = IntPtr.Add(buffer, 4);
            for (var i = 0; i < count; i++, row = IntPtr.Add(row, rowSize))
            {
                var entry = Marshal.PtrToStructure<TcpRowOwnerPid>(row);
                // A porta vem em ordem de rede nos 16 bits baixos.
                var localPort = (ushort)IPAddress.NetworkToHostOrder((short)(entry.LocalPort & 0xFFFF));
                if (localPort == port) return (int)entry.OwningPid;
            }
            return 0;
        }
        catch { return 0; }
        finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>
    /// Processo e seus ancestrais (máximo <paramref name="depth"/>), do mais
    /// próximo para o mais distante.
    /// </summary>
    private static IReadOnlyList<(int Pid, string Name)> ParentChain(int pid, int depth)
    {
        var chain = new List<(int, string)>();
        var parents = Snapshot();
        var current = pid;

        for (var i = 0; i < depth && current > 0; i++)
        {
            var name = ProcessName(current);
            if (name is null) break;
            chain.Add((current, name));
            if (!parents.TryGetValue(current, out var parent)) break;
            current = parent;
        }
        return chain;
    }

    private static string? ProcessName(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch { return null; }
    }

    /// <summary>Mapa pid → pid do pai, por snapshot (não precisa de WMI).</summary>
    private static Dictionary<int, int> Snapshot()
    {
        var map = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(SnapshotProcesses, 0);
        if (snapshot == InvalidHandleValue) return map;

        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32First(snapshot, ref entry)) return map;
            do
            {
                map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                entry.Size = (uint)Marshal.SizeOf<ProcessEntry32>();
            }
            while (Process32Next(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }
        return map;
    }

    private const int AfInet = 2;
    private const int TcpTableOwnerPidConnections = 4;
    private const int ErrorInsufficientBuffer = 122;
    private const uint SnapshotProcesses = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddress;
        public uint LocalPort;
        public uint RemoteAddress;
        public uint RemotePort;
        public uint OwningPid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable, ref int size, bool order, int addressFamily, int tableClass, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
