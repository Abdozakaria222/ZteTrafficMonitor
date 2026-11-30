using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>
/// Notification-area icon. Started at Windows logon with "--tray" so alerts are shown even
/// when the dashboard window is closed (the Windows service itself cannot show desktop UI).
/// </summary>
public sealed class TrayAgent : IDisposable
{
    private readonly System.Windows.Forms.NotifyIcon _icon;
    private readonly DispatcherTimer _timer;
    private readonly Action _showWindow;
    private readonly Action _exit;
    private bool _polling;

    public TrayAgent(Action showWindow, Action exit)
    {
        _showWindow = showWindow;
        _exit = exit;
        _icon = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = AppInfo.ProductName,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => _showWindow();
        _icon.BalloonTipClicked += (_, _) => _showWindow();
        BuildMenu();

        if (AppState.Preferences.LastNotifiedAlertId < 0)
        {
            // First run: do not replay old alerts.
            AppState.Preferences.LastNotifiedAlertId = SafeLatestAlertId();
            AppState.Preferences.Save();
        }

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _timer.Tick += async (_, _) => await PollAsync();
        _timer.Start();
    }

    public void BuildMenu()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("Tray_Open"), null, (_, _) => _showWindow());
        menu.Items.Add(Loc.T("Tray_Pause"), null, async (_, _) => await PauseAsync(15));
        menu.Items.Add(Loc.T("Tray_Resume"), null, async (_, _) => await ResumeAsync());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Loc.T("Tray_Exit"), null, (_, _) => _exit());
        var old = _icon.ContextMenuStrip;
        _icon.ContextMenuStrip = menu;
        old?.Dispose();
    }

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (info?.Stream is not null)
            {
                using var stream = info.Stream;
                return new System.Drawing.Icon(stream);
            }
        }
        catch (IOException)
        {
        }
        catch (ArgumentException)
        {
        }

        return System.Drawing.SystemIcons.Application;
    }

    private static long SafeLatestAlertId()
    {
        try
        {
            return AppState.Store.GetLatestAlertId();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static async Task PauseAsync(int minutes)
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Pause(TimeSpan.FromMinutes(minutes));
            return;
        }

        await AppState.Service.CommandAsync(IpcCommands.PauseCollection, new PausePayload { Minutes = minutes });
    }

    private static async Task ResumeAsync()
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Resume();
            return;
        }

        await AppState.Service.CommandAsync(IpcCommands.ResumeCollection);
    }

    private async Task PollAsync()
    {
        if (_polling || !AppState.Settings.Alerts.DesktopNotifications)
        {
            return;
        }

        _polling = true;
        try
        {
            var after = AppState.Preferences.LastNotifiedAlertId;
            List<NotificationDto>? items = null;
            if (AppState.Portable is null)
            {
                items = await AppState.Service.GetNotificationsAsync(after);
            }

            if (items is null)
            {
                // Service not reachable (portable/simulation mode): read the shared database directly.
                items = AppState.Store.GetAlertsAfter(after)
                    .Where(a => !a.Acknowledged)
                    .Select(a => new NotificationDto { Id = a.Id, Title = a.Title, Message = a.Message, Severity = (int)a.Severity, Kind = a.Kind })
                    .ToList();
            }

            foreach (var n in items.OrderBy(n => n.Id).Take(3))
            {
                Show(n.Title, n.Message, n.Severity);
            }

            if (items.Count > 0)
            {
                AppState.Preferences.LastNotifiedAlertId = Math.Max(after, items.Max(n => n.Id));
                AppState.Preferences.Save();
            }
        }
        catch (Exception)
        {
            // Never let the notifier crash the application.
        }
        finally
        {
            _polling = false;
        }
    }

    public void Show(string title, string message, int severity)
    {
        var icon = severity switch
        {
            2 => System.Windows.Forms.ToolTipIcon.Error,
            1 => System.Windows.Forms.ToolTipIcon.Warning,
            _ => System.Windows.Forms.ToolTipIcon.Info,
        };
        var text = message.Length > 250 ? message.Substring(0, 247) + "..." : message;
        _icon.ShowBalloonTip(10000, (AppState.SimulationMode ? "[SIMULATION] " : string.Empty) + title, text, icon);
    }

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.Dispose();
    }
}
