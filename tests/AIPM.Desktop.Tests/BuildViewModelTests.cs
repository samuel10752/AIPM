using AIPM.Core.Contracts;
using AIPM.Desktop.ViewModels;
using Xunit;

namespace AIPM.Desktop.Tests;

public class BuildViewModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aipm-build-" + Guid.NewGuid().ToString("N"));
    private readonly InMemorySettings _settings = new();
    private readonly BuildViewModel _viewModel;

    public BuildViewModelTests()
    {
        _viewModel = new BuildViewModel(_settings);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void DetectProjectRoot_acha_scripts_build_msi_subindo_a_arvore()
    {
        var scriptsDir = Path.Combine(_root, "scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(scriptsDir, "build-msi.ps1"), "# stub");
        var deep = Path.Combine(_root, "src", "AIPM.Desktop", "bin");
        Directory.CreateDirectory(deep);

        Assert.Equal(_root, BuildViewModel.DetectProjectRoot(deep));
    }

    [Fact]
    public void DetectProjectRoot_sem_script_retorna_null()
    {
        Directory.CreateDirectory(_root);
        Assert.Null(BuildViewModel.DetectProjectRoot(_root));
    }

    [Fact]
    public async Task BuildMsi_sem_raiz_valida_informa_erro()
    {
        _viewModel.ProjectRoot = string.Empty;
        await _viewModel.BuildMsiAsync();
        Assert.Contains("Raiz do projeto", _viewModel.Status);
        Assert.False(_viewModel.IsBuilding);
    }

    [Fact]
    public async Task BuildExe_sem_raiz_valida_informa_erro()
    {
        _viewModel.ProjectRoot = Path.Combine(_root, "inexistente");
        await _viewModel.BuildExeAsync();
        Assert.Contains("Raiz do projeto", _viewModel.Status);
    }

    [Fact]
    public async Task BuildMsi_sem_script_informa_erro()
    {
        Directory.CreateDirectory(_root);
        _viewModel.ProjectRoot = _root;
        await _viewModel.BuildMsiAsync();
        Assert.Contains("Script não encontrado", _viewModel.Status);
    }

    [Fact]
    public async Task BuildExe_sem_csproj_informa_erro()
    {
        Directory.CreateDirectory(_root);
        _viewModel.ProjectRoot = _root;
        await _viewModel.BuildExeAsync();
        Assert.Contains("Projeto não encontrado", _viewModel.Status);
    }

    [Fact]
    public async Task Refresh_restaura_raiz_e_versao_salvas()
    {
        var scriptsDir = Path.Combine(_root, "scripts");
        Directory.CreateDirectory(scriptsDir);
        File.WriteAllText(Path.Combine(scriptsDir, "build-msi.ps1"), "# stub");
        _settings.Values["build:projectRoot"] = _root;
        _settings.Values["build:version"] = "2.3.4";

        await _viewModel.RefreshAsync();

        Assert.Equal(_root, _viewModel.ProjectRoot);
        Assert.Equal("2.3.4", _viewModel.Version);
    }

    private sealed class InMemorySettings : ISettingsStore
    {
        public Dictionary<string, string> Values { get; } = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(Values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { Values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync() => Task.FromResult<IReadOnlyDictionary<string, string>>(Values);
    }
}
