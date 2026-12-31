using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using AIPM.Core.Entities;
using AIPM.Desktop.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace AIPM.Desktop;

public partial class MainWindow : Window
{
    public static readonly ProviderProtocol[] ProviderProtocolValues = Enum.GetValues<ProviderProtocol>();

    /// <summary>Liga o modo escuro nativo na barra de título — ver <see cref="WindowChrome"/>.</summary>
    public MainWindow(IServiceProvider services)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        Closing += OnClosing;
        var dashboard = services.GetRequiredService<DashboardViewModel>();
        var providers = services.GetRequiredService<ProvidersViewModel>();
        var routing = services.GetRequiredService<RoutingViewModel>();
        var monitoring = services.GetRequiredService<MonitoringViewModel>();
        var logs = services.GetRequiredService<LogsViewModel>();
        var settings = services.GetRequiredService<SettingsViewModel>();
        _apiSwitcher = services.GetRequiredService<ApiSwitcherViewModel>();

        // O DataContext do TabItem propaga para os bindings da aba.
        var tabs = MainTabs.Items.OfType<TabItem>().ToList();
        tabs[0].DataContext = dashboard;
        tabs[1].DataContext = providers;
        tabs[2].DataContext = routing;
        tabs[3].DataContext = monitoring;
        tabs[4].DataContext = logs;
        tabs[5].DataContext = settings;
        HeaderBar.DataContext = dashboard;
        _logs = logs;
        _settings = settings;
        _routing = routing;

        // PasswordBox não aceita binding de Password; o espelho é feito à mão.
        providers.PropertyChanged += SyncPasswordBox;

        SizeChanged += (_, e) => UpdateProvidersLayout(e.NewSize.Width);
        Loaded += (_, _) => UpdateProvidersLayout(ActualWidth);

        Loaded += async (_, _) =>
        {
            await dashboard.RefreshAsync();
            await providers.RefreshAsync();
            await routing.LoadAsync();
            await monitoring.RefreshAsync();
            await logs.RefreshAsync();
            await settings.RefreshAsync();
        };
    }

    /// <summary>
    /// O X da janela esconde para a bandeja em vez de encerrar: o gateway tem de
    /// continuar atendendo o Claude Code e o VS Code. Sair é pelo menu do ícone.
    /// </summary>
    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (App.IsShuttingDown) return;
        e.Cancel = true;
        Hide();
    }

    /// <summary>Pinta a barra de título com o tema escuro (ver <see cref="WindowChrome"/>).</summary>
    private void ApplyDarkTitleBar() => WindowChrome.ApplyDarkTitleBar(this);

    private readonly ApiSwitcherViewModel _apiSwitcher;
    private readonly LogsViewModel _logs;
    private readonly SettingsViewModel _settings;
    private readonly RoutingViewModel _routing;

    /// <summary>
    /// Ao entrar em Logs a grade relê na hora e passa a reler a cada poucos
    /// segundos; ao sair, a releitura para. Em Configurações o mesmo para as
    /// sessões abertas, que mudam quando o VS Code reinicia o claude.exe.
    /// </summary>
    private async void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainTabs)) return;
        if (MainTabs.SelectedIndex == 4)
        {
            await _logs.RefreshAsync();
            _logs.StartAutoRefresh();
        }
        else
        {
            _logs.StopAutoRefresh();
        }

        // Roteamento depende da lista de provedores: cadastrar um provedor na aba ao lado
        // deixava a prévia da fila e os combos de "provedor por programa" vazios até
        // reiniciar o app. Ao entrar na aba, relê.
        if (MainTabs.SelectedIndex == 2 && _routing is not null)
            await _routing.RefreshAsync();

        if (MainTabs.SelectedIndex == 5 && _settings is not null)
            _settings.RefreshSessions();
    }

    private void OpenApiSwitcher_Click(object sender, RoutedEventArgs e)
    {
        var window = new ApiSwitcherWindow(_apiSwitcher) { Owner = this };
        window.ShowDialog();
    }

    // PasswordBox.Password não é DependencyProperty: binding não funciona.
    // O evento alimenta o ApiKey do ViewModel da aba (DataContext herdado).
    private void ApiKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box && box.DataContext is ProvidersViewModel vm)
            vm.ApiKey = box.Password;
    }

    /// <summary>
    /// O caminho inverso do ApiKeyPasswordChanged: quando o ViewModel carrega a
    /// chave do cofre (ou limpa o formulário), o PasswordBox precisa acompanhar
    /// — sem isso a chave salva aparecia como campo vazio.
    /// </summary>
    private void SyncPasswordBox(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProvidersViewModel.ApiKey)) return;
        if (ApiKeyBox.DataContext is not ProvidersViewModel vm) return;
        if (ApiKeyBox.Password == vm.ApiKey) return;
        ApiKeyBox.Password = vm.ApiKey;
    }

    private async void ProvidersGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is System.Windows.Controls.DataGrid grid && grid.SelectedItem is Provider provider
            && grid.DataContext is ProvidersViewModel vm)
        {
            vm.Edit(provider);
            await vm.LoadForSelectedAsync();
        }
    }

    /// <summary>
    /// Abaixo desta largura de janela a lista e o formulário de Provedores não
    /// cabem lado a lado sem a grade perder as colunas de protocolo e prioridade:
    /// a aba passa a empilhar (lista em cima, formulário embaixo).
    /// </summary>
    private const double ProvidersCompactWidth = 1200;

    /// <summary>null = ainda não aplicado, para o primeiro cálculo sempre valer.</summary>
    private bool? _providersCompact;

    private void UpdateProvidersLayout(double width)
    {
        if (width <= 0) return;

        var compact = width < ProvidersCompactWidth;
        if (_providersCompact == compact) return;
        _providersCompact = compact;

        if (compact)
        {
            ProvColGap.Width = new GridLength(0);
            ProvColEditor.Width = new GridLength(0);
            ProvColEditor.MinWidth = 0;
            ProvColEditor.MaxWidth = double.PositiveInfinity;

            ProvRowList.Height = new GridLength(1.2, GridUnitType.Star);
            ProvRowEditor.Height = new GridLength(1, GridUnitType.Star);

            Grid.SetColumn(ProvList, 0);
            Grid.SetColumnSpan(ProvList, 3);
            ProvList.MinHeight = 170;

            Grid.SetRow(ProvEditor, 2);
            Grid.SetColumn(ProvEditor, 0);
            Grid.SetColumnSpan(ProvEditor, 3);
            ProvEditor.Margin = new Thickness(0, 14, 0, 0);
            ProvEditor.MinHeight = 220;
        }
        else
        {
            ProvColGap.Width = new GridLength(18);
            ProvColEditor.Width = new GridLength(1, GridUnitType.Star);
            ProvColEditor.MinWidth = 320;
            ProvColEditor.MaxWidth = 400;

            ProvRowList.Height = new GridLength(1, GridUnitType.Star);
            ProvRowEditor.Height = new GridLength(0);
            ProvList.MinHeight = 0;

            Grid.SetColumn(ProvList, 0);
            Grid.SetColumnSpan(ProvList, 1);

            Grid.SetRow(ProvEditor, 1);
            Grid.SetColumn(ProvEditor, 2);
            Grid.SetColumnSpan(ProvEditor, 1);
            ProvEditor.Margin = new Thickness(0);
            ProvEditor.MinHeight = 0;
        }
    }
}
