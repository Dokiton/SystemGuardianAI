using System.Windows;
using SystemGuardian.Core.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace SystemGuardian.Desktop;

/// <summary>System tray icon. Closing the window hides it to tray (if enabled in settings); "Выход" really exits.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Window _window;
    private readonly Forms.NotifyIcon _icon;
    private bool _exiting;
    private bool _hintShown;

    public TrayIcon(Window window, SettingsService settings, Action exit)
    {
        _window = window;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => ShowWindow());
        menu.Items.Add("Выход", null, (_, _) =>
        {
            _exiting = true;
            exit();
        });

        _icon = new Forms.NotifyIcon
        {
            Text = "SystemGuardian",
            Icon = LoadIcon(),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => ShowWindow();

        _window.Closing += (_, e) =>
        {
            if (_exiting) return;
            if (!settings.Current.MinimizeToTray)
            {
                // Let the window close, then shut the app down (priorities are restored on exit).
                _exiting = true;
                _window.Dispatcher.BeginInvoke(exit);
                return;
            }
            e.Cancel = true;
            _window.Hide();
            if (!_hintShown)
            {
                _icon.ShowBalloonTip(3000, "SystemGuardian", "Мониторинг продолжает работать в трее", Forms.ToolTipIcon.Info);
                _hintShown = true;
            }
        };
    }

    private static Drawing.Icon LoadIcon()
    {
        try
        {
            if (Environment.ProcessPath is { } path)
                return Drawing.Icon.ExtractAssociatedIcon(path) ?? Drawing.SystemIcons.Shield;
        }
        catch { }
        return Drawing.SystemIcons.Shield;
    }

    private void ShowWindow()
    {
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public void Dispose()
    {
        _exiting = true;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
