using System.Diagnostics;
using System.IO;
using System.Windows;
using AIPM.Core.Contracts;

namespace AIPM.Desktop.ViewModels;

/// <summary>
/// Gera o MSI (via scripts/build-msi.ps1) e o EXE portátil (dotnet publish)
/// a partir da raiz do projeto AIPM, com log ao vivo na interface.
/// </summary>
public sealed class BuildViewModel : ObservableObject
{
    private readonly ISettingsStore _settings;
    private string _projectRoot = string.Empty;
    private string _version = "1.0.0";
    private string _status = string.Empty;
    private string _log = string.Empty;
    private string _lastMsiPath = string.Empty;
    private string _lastExePath = string.Empty;
    private bool _isBuilding;

    public BuildViewModel(ISettingsStore settings)
    {
        _settings = settings;
        BuildMsiCommand = new RelayCommand(async () => await BuildMsiAsync(), () => !IsBuilding);
        BuildExeCommand = new RelayCommand(async () => await BuildExeAsync(), () => !IsBuilding);
        OpenOutputFolderCommand = new RelayCommand(async () => await OpenOutputFolderAsync());
        RefreshCommand = new RelayCommand(async () => await RefreshAsync());
    }

    public string ProjectRoot { get => _projectRoot; set => SetProperty(ref _projectRoot, value); }
    public string Version { get => _version; set => SetProperty(ref _version, value); }
    public string Status { get => _status; set => SetProperty(ref _status, value); }
    public string Log { get => _log; set => SetProperty(ref _log, value); }
    public string LastMsiPath { get => _lastMsiPath; set => SetProperty(ref _lastMsiPath, value); }
    public string LastExePath { get => _lastExePath; set => SetProperty(ref _lastExePath, value); }
    public bool IsBuilding { get => _isBuilding; set => SetProperty(ref _isBuilding, value); }

    public RelayCommand BuildMsiCommand { get; }
    public RelayCommand BuildExeCommand { get; }
    public RelayCommand OpenOutputFolderCommand { get; }
    public RelayCommand RefreshCommand { get; }

    /// <summary>
    /// Sobe a árvore a partir de <paramref name="startDirectory"/> procurando
    /// <c>scripts/build-msi.ps1</c> (raiz do projeto AIPM). Retorna null se não achar.
    /// </summary>
    public static string? DetectProjectRoot(string startDirectory)
    {
        var dir = new DirectoryInfo(startDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "scripts", "build-msi.ps1")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    public async Task RefreshAsync()
    {
        var saved = await _settings.GetAsync("build:projectRoot");
        if (!string.IsNullOrWhiteSpace(saved) && File.Exists(Path.Combine(saved, "scripts", "build-msi.ps1")))
        {
            ProjectRoot = saved;
        }
        else
        {
            var detected = DetectProjectRoot(AppContext.BaseDirectory);
            if (detected is not null)
            {
                ProjectRoot = detected;
                await _settings.SetAsync("build:projectRoot", detected);
            }
        }

        var savedVersion = await _settings.GetAsync("build:version");
        if (!string.IsNullOrWhiteSpace(savedVersion)) Version = savedVersion;
    }

    public async Task BuildMsiAsync()
    {
        if (IsBuilding) return;
        if (!ValidateRoot(out var error)) { Status = error; return; }
        var script = Path.Combine(ProjectRoot, "scripts", "build-msi.ps1");
        if (!File.Exists(script)) { Status = $"Script não encontrado: {script}"; return; }

        await _settings.SetAsync("build:version", Version);
        IsBuilding = true;
        AppendLog($"==> Gerando MSI {Version} ...");
        try
        {
            var exit = await RunProcessAsync(
                "powershell",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" -Version \"{Version}\"",
                ProjectRoot);
            var msi = Path.Combine(ProjectRoot, $"AIPM-{Version}.msi");
            if (exit == 0 && File.Exists(msi))
            {
                LastMsiPath = msi;
                Status = $"MSI gerado: {msi}";
                AppendLog(Status);
            }
            else
            {
                Status = exit == 0 ? $"MSI não encontrado após o build: {msi}" : $"Falha ao gerar MSI (exit {exit}).";
                AppendLog(Status);
            }
        }
        catch (Exception ex)
        {
            Status = $"Erro ao gerar MSI: {ex.Message}";
            AppendLog(Status);
        }
        finally { IsBuilding = false; }
    }

    public async Task BuildExeAsync()
    {
        if (IsBuilding) return;
        if (!ValidateRoot(out var error)) { Status = error; return; }
        var csproj = Path.Combine(ProjectRoot, "src", "AIPM.Desktop", "AIPM.Desktop.csproj");
        if (!File.Exists(csproj)) { Status = $"Projeto não encontrado: {csproj}"; return; }

        var outputDir = Path.Combine(ProjectRoot, "output", "AIPM-exe");
        Directory.CreateDirectory(outputDir);
        AppendLog($"==> Publicando EXE (win-x64, self-contained) em {outputDir} ...");
        IsBuilding = true;
        try
        {
            var exit = await RunProcessAsync(
                "dotnet",
                $"publish \"{csproj}\" -c Release -r win-x64 --self-contained true -o \"{outputDir}\" -p:Version={Version}",
                ProjectRoot);
            var exe = Path.Combine(outputDir, "AIPM.exe");
            if (exit == 0 && File.Exists(exe))
            {
                LastExePath = exe;
                Status = $"EXE gerado: {exe}";
                AppendLog(Status);
            }
            else
            {
                Status = exit == 0 ? $"EXE não encontrado após o publish: {exe}" : $"Falha ao publicar EXE (exit {exit}).";
                AppendLog(Status);
            }
        }
        catch (Exception ex)
        {
            Status = $"Erro ao gerar EXE: {ex.Message}";
            AppendLog(Status);
        }
        finally { IsBuilding = false; }
    }

    public Task OpenOutputFolderAsync()
    {
        var folder = !string.IsNullOrEmpty(LastMsiPath) ? Path.GetDirectoryName(LastMsiPath)
            : !string.IsNullOrEmpty(LastExePath) ? Path.GetDirectoryName(LastExePath)
            : !string.IsNullOrEmpty(ProjectRoot) ? Path.Combine(ProjectRoot, "output") : null;
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            Status = "Nada gerado ainda (ou pasta de saída inexistente).";
            return Task.CompletedTask;
        }
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        Status = $"Pasta aberta: {folder}";
        return Task.CompletedTask;
    }

    private bool ValidateRoot(out string error)
    {
        if (string.IsNullOrWhiteSpace(ProjectRoot) || !Directory.Exists(ProjectRoot))
        {
            error = "Raiz do projeto inválida. Informe o caminho da pasta AIPM (onde fica scripts/build-msi.ps1).";
            return false;
        }
        if (string.IsNullOrWhiteSpace(Version) || Version.Contains('/') || Version.Contains('\\') || Version.Contains(' '))
        {
            error = "Versão inválida (ex.: 1.0.0).";
            return false;
        }
        error = string.Empty;
        return true;
    }

    private async Task<int> RunProcessAsync(string fileName, string arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(fileName, arguments)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(startInfo)!;
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) AppendLog(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) AppendLog(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    private void AppendLog(string line)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(() => AppendLogCore(line));
            return;
        }
        AppendLogCore(line);
    }

    private void AppendLogCore(string line)
    {
        var combined = string.IsNullOrEmpty(Log) ? line : Log + Environment.NewLine + line;
        // Mantém o log enxuto: últimas 3000 linhas.
        var lines = combined.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > 3000)
            lines = lines.Skip(lines.Length - 3000).ToArray();
        Log = string.Join(Environment.NewLine, lines);
    }
}
