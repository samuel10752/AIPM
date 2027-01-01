using System.IO;
using System.Windows;
using Serilog;
using AIPM.Core.Contracts;
using AIPM.Desktop.ViewModels;
using AIPM.Gateway;
using AIPM.Infrastructure.Data;
using AIPM.Infrastructure.Logging;
using AIPM.Infrastructure.Repositories;
using AIPM.Infrastructure.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AIPM.Desktop;

public partial class App : System.Windows.Application
{
    private WebApplication? _gatewayApp;

    /// <summary>Mantém o mutex vivo enquanto o app roda.</summary>
    private Mutex? _singleInstance;

    /// <summary>Banco em uso, para fechar direito no encerramento.</summary>
    private string? _dbPath;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // Uma instância só: com o início automático ligado é fácil abrir o
        // atalho sem saber que já existe uma cópia na bandeja — e a segunda
        // perderia a briga pela porta 8765 do gateway.
        _singleInstance = new Mutex(initiallyOwned: true, @"Local\AIPM.SingleInstance", out var isFirstInstance);
        if (!isFirstInstance)
        {
            System.Windows.MessageBox.Show(
                "O AIPM já está em execução. Procure o ícone dele na bandeja do Windows.",
                "AIPM", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIPM");
        Directory.CreateDirectory(dataDir);
        var dbPath = Path.Combine(dataDir, "aipm.db");
        _dbPath = dbPath;

        // Log em arquivo: sem isso não sobrou rastro nenhum quando o Dashboard
        // apareceu com 0 provedores depois de ligar o computador.
        var logDirectory = Path.Combine(dataDir, "logs");
        Log.Logger = AipmLogging.Configure(logDirectory).CreateLogger();
        Log.Information("AIPM iniciando (versão {Version})", typeof(App).Assembly.GetName().Version?.ToString() ?? "?");
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Fatal(args.ExceptionObject as Exception, "Exceção não tratada");
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Tarefa falhou sem ninguém observar");
            args.SetObserved();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Exceção na thread da interface");
            System.Windows.MessageBox.Show(
                $"Ocorreu um erro no AIPM:\n\n{args.Exception.Message}\n\nO detalhe ficou em {logDirectory}.",
                "AIPM", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        var services = new ServiceCollection();
        // Fábrica de contexto: cada operação abre o seu AipmDbContext. Um contexto
        // só para o app todo era usado ao mesmo tempo pelo gateway e pela janela,
        // e o EF Core não aceita duas operações no mesmo contexto.
        services.AddDbContextFactory<AipmDbContext>(options =>
            options.UseSqlite($"Data Source={dbPath}"));
        // Alguns trechos (gateway, inicializador) pedem o contexto direto; a
        // resolução vem da fábrica, então cada pedido é um contexto novo.
        services.AddScoped<AipmDbContext>(sp =>
            sp.GetRequiredService<IDbContextFactory<AipmDbContext>>().CreateDbContext());
        services.AddSingleton<ICredentialProtector, DpapiCredentialProtector>();
        services.AddSingleton<AIPM.Core.Contracts.IProviderRepository, EfProviderRepository>();
        services.AddSingleton<AIPM.Core.Contracts.ICredentialRepository, EfCredentialRepository>();
        services.AddSingleton<AIPM.Core.Contracts.IRequestLogRepository, EfRequestLogRepository>();
        services.AddSingleton<AIPM.Core.Contracts.IHealthTracker, EfHealthTracker>();
        services.AddSingleton<AIPM.Core.Contracts.ISettingsStore, EfSettingsStore>();
        services.AddSingleton<AIPM.Core.Contracts.IRoutingEngine, AIPM.Core.Routing.RoutingEngine>();
        services.AddSingleton<AIPM.Core.Contracts.IFailoverEngine, AIPM.Core.Failover.FailoverEngine>();
        services.AddSingleton<GatewayKeyProvider>();
        services.AddSingleton<AIPM.Gateway.AdapterFactory>(sp =>
            new AIPM.Gateway.AdapterFactory(AIPM.Gateway.AdapterFactory.CreateDefault()));
        services.AddSingleton<Services.ClaudeCodeIntegrationService>();
        services.AddSingleton<Services.StartupService>();
        services.AddSingleton<Services.SessionInspector>();
        services.AddSingleton<Services.ClaudeDesktopIntegrationService>();
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ProvidersViewModel>();
        services.AddSingleton<RoutingViewModel>();
        services.AddSingleton<MonitoringViewModel>();
        services.AddSingleton<LogsViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<ApiSwitcherViewModel>();

        var provider = services.BuildServiceProvider();

        // Duas entradas de início automático (a da instalação em HKLM e uma antiga em
        // HKCU apontando para a pasta de build) fazem dois AIPM subirem junto com o
        // Windows; o que perder a briga some na bandeja sem aviso. A entrada que não é
        // a da instalação sai daqui.
        try
        {
            if (provider.GetRequiredService<Services.StartupService>().RemoveStaleUserEntry())
                Log.Warning("Entrada de início automático apontava para outro executável e foi removida");
        }
        catch (Exception ex)
        {
            // Registro é higiene: nunca impede o app de abrir.
            Log.Warning(ex, "Falha ao conferir o início automático");
        }

        // Banco: confere o arquivo antes de qualquer leitura. Um índice quebrado
        // derrubava toda leitura de ProviderHealths e o Dashboard aparecia com 0
        // provedores, como se não houvesse nada cadastrado.
        var backupDirectory = Path.Combine(dataDir, "backups");
        var report = await DatabaseInitializer.PrepareAsync(dbPath, backupDirectory);
        if (report.HadProblem)
        {
            Log.Warning("Banco com problema: {Problem} · consertado={Repaired} · restaurado={Restored} · arquivo antigo em {Path}",
                report.Problem, report.Repaired, report.RestoredFromBackup, report.SetAsidePath);
            if (report.RestoredFromBackup)
                System.Windows.MessageBox.Show(
                    "O banco do AIPM estava corrompido e foi trocado pelo retrato mais recente que abria.\n\n"
                    + $"O arquivo com problema ficou em:\n{report.SetAsidePath}",
                    "AIPM", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        // Banco: backup antes da migração e aplica migrations.
        await using (var db = provider.GetRequiredService<IDbContextFactory<AipmDbContext>>().CreateDbContext())
        {
            await DatabaseInitializer.InitializeAsync(db, backupDirectory);
        }

        // O gateway local sobe em paralelo com a janela. Antes ele era awaited antes
        // de qualquer coisa aparecer na tela: no boot do Windows eram ~6 s de Kestrel
        // + migração com o usuário olhando para nada, com cara de "o AIPM não abriu".
        var gatewayTask = StartGatewayAsync(provider);

        // O gateway tem de continuar de pé mesmo sem janela: fechar a janela
        // esconde para a bandeja, e sair é só pelo menu do ícone. Se o app
        // encerrasse ao fechar a janela, o Claude Code e o VS Code perderiam o
        // provedor sem aviso.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Início automático com o Windows: sobe direto na bandeja.
        var startInTray = e.Args.Any(a =>
            string.Equals(a, Services.StartupService.TrayArgument, StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow(provider);
        _tray = new Services.TrayIcon(() =>
        {
            window.Show();
            window.WindowState = WindowState.Normal;
            window.Activate();
        });
        if (!startInTray) window.Show();

        try
        {
            await gatewayTask;
            Log.Information("Gateway no ar em {Url}", await AppGatewayUrlAsync(provider));
        }
        catch (Exception ex)
        {
            // Sem gateway o app não serve para nada: avisa em vez de ficar mudo na bandeja.
            Log.Error(ex, "Não foi possível subir o gateway em {Url}", await AppGatewayUrlAsync(provider));
            System.Windows.MessageBox.Show(
                $"Não foi possível subir o gateway em {await AppGatewayUrlAsync(provider)}.\n\n{ex.Message}",
                "AIPM", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // De volta à thread da interface: o cabeçalho já mostra "Gateway online" e a
        // tela de Dashboard não fica dizendo "offline" até alguém clicar em Atualizar.
        try
        {
            await provider.GetRequiredService<DashboardViewModel>().RefreshAsync();
        }
        catch (Exception ex)
        {
            // O Dashboard tem de dizer que falhou em ler, e não fingir que o banco está vazio.
            Log.Error(ex, "Falha ao atualizar o Dashboard na abertura");
        }
    }

    /// <summary>Sobe o Kestrel do gateway na URL configurada (padrão: loopback 8765).</summary>
    private async Task StartGatewayAsync(IServiceProvider provider)
    {
        var gateway = GatewayApp.Create(s =>
        {
            s.AddSingleton<AIPM.Core.Contracts.IProviderRepository>(provider.GetRequiredService<AIPM.Core.Contracts.IProviderRepository>());
            s.AddSingleton<AIPM.Core.Contracts.ICredentialRepository>(provider.GetRequiredService<AIPM.Core.Contracts.ICredentialRepository>());
            s.AddSingleton<AIPM.Core.Contracts.IHealthTracker>(provider.GetRequiredService<AIPM.Core.Contracts.IHealthTracker>());
            s.AddSingleton<AIPM.Core.Contracts.IRequestLogRepository>(provider.GetRequiredService<AIPM.Core.Contracts.IRequestLogRepository>());
            s.AddSingleton<AIPM.Core.Contracts.ISettingsStore>(provider.GetRequiredService<AIPM.Core.Contracts.ISettingsStore>());
            s.AddSingleton<GatewayKeyProvider>(provider.GetRequiredService<GatewayKeyProvider>());
        });
        gateway.Urls.Clear();
        gateway.Urls.Add(await AppGatewayUrlAsync(provider));
        await gateway.StartAsync();
        _gatewayApp = gateway;
    }

    /// <summary>URL do gateway salva nas configurações, ou o padrão de loopback.</summary>
    private static async Task<string> AppGatewayUrlAsync(IServiceProvider provider)
    {
        var saved = await provider.GetRequiredService<AIPM.Core.Contracts.ISettingsStore>().GetAsync("gateway:url");
        return string.IsNullOrWhiteSpace(saved) ? "http://127.0.0.1:8765" : saved;
    }

    private Services.TrayIcon? _tray;

    /// <summary>Diz à janela que o fechamento é definitivo (menu Sair da bandeja).</summary>
    public static bool IsShuttingDown { get; private set; }

    /// <summary>Encerra o app de verdade, usado só pelo menu da bandeja.</summary>
    public static void Quit()
    {
        IsShuttingDown = true;
        Current.Shutdown();
    }

    /// <summary>
    /// Desligar o Windows também fecha o banco direito. Sem isto, o que foi gravado
    /// ficava só no WAL e a abertura seguinte podia achar o arquivo malformado — o
    /// que terminava em restauração de retrato e em "0 provedores" na tela.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsShuttingDown = true;
        CloseDatabase();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _gatewayApp?.StopAsync().GetAwaiter().GetResult();
        _gatewayApp?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        CloseDatabase();
        try { _singleInstance?.ReleaseMutex(); } catch (ApplicationException) { /* não era o dono */ }
        _singleInstance?.Dispose();
        base.OnExit(e);
    }

    /// <summary>Aplica o WAL no arquivo e solta o banco (idempotente e silencioso).</summary>
    private void CloseDatabase()
    {
        if (_dbPath is null) return;
        try
        {
            DatabaseInitializer.Checkpoint(_dbPath);
            Log.Information("Banco fechado com o WAL aplicado");
        }
        catch (Exception ex)
        {
            // Encerramento: nunca vale a pena segurar o app por causa disto.
            Log.Warning(ex, "Falha ao fechar o banco no encerramento");
        }
    }
}
