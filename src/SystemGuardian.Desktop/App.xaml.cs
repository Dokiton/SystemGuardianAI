using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using SystemGuardian.Core.Services;
using SystemGuardian.Desktop.ViewModels;
using SystemGuardian.Desktop.Views;
using SystemGuardian.Desktop.Views.Pages;

namespace SystemGuardian.Desktop;

public partial class App : Application
{
    private ServiceProvider? _services;
    private TrayIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, _) => RestorePrioritiesSafe();

        var services = new ServiceCollection();

        // Core
        services.AddSingleton<SettingsService>();
        services.AddSingleton<Database>(_ => new Database());
        services.AddSingleton<HardwareMonitorService>();
        services.AddSingleton<ProcessOptimizerService>();
        services.AddSingleton<TelegramAlertService>();
        services.AddSingleton<AiAnalystService>();
        services.AddSingleton<TelegramBotService>();
        services.AddSingleton<StressTestService>();

        // ViewModels
        services.AddSingleton<DashboardViewModel>();
        services.AddSingleton<ProfilesViewModel>();
        services.AddSingleton<SessionsViewModel>();
        services.AddSingleton<ChatViewModel>();
        services.AddSingleton<DiagnosticsViewModel>();
        services.AddSingleton<SettingsViewModel>();

        // Views (NavigationView resolves pages from this container)
        services.AddSingleton<DashboardPage>();
        services.AddSingleton<ProfilesPage>();
        services.AddSingleton<DiagnosticsPage>();
        services.AddSingleton<SettingsPage>();
        services.AddSingleton<MainWindow>();

        _services = services.BuildServiceProvider();

        var hardware = _services.GetRequiredService<HardwareMonitorService>();
        var optimizer = _services.GetRequiredService<ProcessOptimizerService>();
        var ai = _services.GetRequiredService<AiAnalystService>();
        _services.GetRequiredService<TelegramAlertService>(); // subscribes to metrics in ctor

        // Zero AI overhead while gaming: free the VRAM used by a local Ollama model.
        optimizer.ProfileActivated += profile => { _ = ai.UnloadModelAsync(); };

        hardware.Start();
        optimizer.Start();
        _services.GetRequiredService<TelegramBotService>().Restart(); // no-op unless enabled in settings

        var window = _services.GetRequiredService<MainWindow>();
        window.RootNavigation.SetServiceProvider(_services);
        window.Loaded += (_, _) => window.RootNavigation.Navigate(typeof(DashboardPage));

        _tray = new TrayIcon(window, _services.GetRequiredService<SettingsService>(), ExitApplication);
        window.Show();
    }

    private void ExitApplication()
    {
        _tray?.Dispose();
        _tray = null;
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // Disposing the optimizer ends the active session and restores process priorities.
        _tray?.Dispose();
        _services?.Dispose();
        base.OnExit(e);
    }

    private void RestorePrioritiesSafe()
    {
        try { _services?.GetService<ProcessOptimizerService>()?.StopActiveSession(); } catch { }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppPaths.DataDirectory, "errors.log"), $"[{DateTime.Now:O}] {e.Exception}\n\n");
        }
        catch { }

        System.Windows.MessageBox.Show(e.Exception.Message, "SystemGuardian — ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
