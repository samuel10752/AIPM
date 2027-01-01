using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AIPM.Core.Contracts;
using AIPM.Core.Entities;
using AIPM.Desktop.Services;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using Xunit;

namespace AIPM.Desktop.Tests;

/// <summary>
/// O tema declara o estilo como <c>Style TargetType="Window"</c> e o WPF só aplica
/// estilo implícito ao tipo exato: numa janela derivada (<c>MainWindow</c>,
/// <c>ApiSwitcherWindow</c>) ele não valia, e todo TextBlock sem estilo próprio saía
/// com a cor padrão do Windows (preta) sobre o fundo escuro. A correção é pedir o
/// estilo na mão; este teste garante que ele continua sendo pedido.
/// </summary>
public class WindowThemeTests
{
    private static readonly Color TextPrimary = Color.FromRgb(0xE8, 0xEC, 0xF4);

    [Fact]
    public void Janela_secundaria_usa_a_cor_e_a_fonte_do_tema()
    {
        RunOnSta(() =>
        {
            var window = new ApiSwitcherWindow(CreateViewModel());

            Assert.Equal(TextPrimary, ((SolidColorBrush)window.Foreground).Color);
            Assert.Equal(13, window.FontSize);
        });
    }

    [Fact]
    public void Texto_sem_estilo_proprio_herda_a_cor_da_janela()
    {
        RunOnSta(() =>
        {
            var window = new ApiSwitcherWindow(CreateViewModel());
            var text = new TextBlock { Text = "Provedor Gama" };
            ((Grid)window.Content).Children.Add(text);

            // É o caso do nome da API ativa no alto da janela: sem Style nenhum.
            Assert.Equal(TextPrimary, ((SolidColorBrush)text.Foreground).Color);
        });
    }

    private sealed class EmptyCredentials : AIPM.Core.Contracts.ICredentialRepository
    {
        public Task<string?> GetKeyAsync(Guid providerId) => Task.FromResult<string?>(null);
        public Task SetKeyAsync(Guid providerId, string plainTextKey) => Task.CompletedTask;
        public Task DeleteAsync(Guid providerId) => Task.CompletedTask;
    }

    private static ApiSwitcherViewModel CreateViewModel()
    {
        var root = Path.Combine(Path.GetTempPath(), "aipm-tema-" + Guid.NewGuid().ToString("N"));
        return new ApiSwitcherViewModel(
            new EmptyProviders(),
            new MemorySettings(),
            new GatewayKeyProvider(new MemorySettings()),
            new ClaudeCodeIntegrationService(Path.Combine(root, "home"), Path.Combine(root, "appdata")),
            new ClaudeDesktopIntegrationService(Path.Combine(root, "appdata"), () => false, () => null),
            new EmptyCredentials());
    }

    /// <summary>
    /// O WPF exige STA para criar janela; o xUnit roda em MTA. Uma thread só para
    /// isso, e a exceção volta para o teste não passar em silêncio.
    /// </summary>
    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                // Carrega App.xaml (tema + conversores). O Application é único por processo,
                // e os recursos só entram com InitializeComponent — o Main gerado é que o chama.
                if (System.Windows.Application.Current is null)
                {
                    var app = new App();
                    app.InitializeComponent();
                }
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private sealed class EmptyProviders : IProviderRepository
    {
        public Task<IReadOnlyList<Provider>> GetAllAsync() => Task.FromResult<IReadOnlyList<Provider>>(Array.Empty<Provider>());
        public Task<Provider?> GetByIdAsync(Guid id) => Task.FromResult<Provider?>(null);
        public Task<Provider> AddAsync(Provider provider) => Task.FromResult(provider);
        public Task UpdateAsync(Provider provider) => Task.CompletedTask;
        public Task DeleteAsync(Guid id) => Task.CompletedTask;
        public Task<IReadOnlyList<ProviderModel>> GetModelsAsync(Guid providerId)
            => Task.FromResult<IReadOnlyList<ProviderModel>>(Array.Empty<ProviderModel>());
        public Task AddModelAsync(ProviderModel model) => Task.CompletedTask;
        public Task SetPrimaryModelAsync(Guid providerId, string modelId) => Task.CompletedTask;
    public Task ReplaceModelsAsync(Guid providerId, IReadOnlyList<string> modelIds) => Task.CompletedTask;
    }

    private sealed class MemorySettings : ISettingsStore
    {
        private readonly Dictionary<string, string> _values = new();
        public Task<string?> GetAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task SetAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string>> GetAllAsync()
            => Task.FromResult<IReadOnlyDictionary<string, string>>(_values);
    }
}
