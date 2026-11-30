using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private EventWaitHandle? _showEvent;
    private TrayAgent? _tray;
    private MainWindow? _main;
    private volatile bool _exiting;

    public static App Instance => (App)Current;

    public TrayAgent? Tray => _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase)))
        {
            SmokeTest.Run(this);
            return;
        }

        var trayOnly = e.Args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        var simulation = e.Args.Any(a => string.Equals(a, "--simulation", StringComparison.OrdinalIgnoreCase));

        // Single instance: a second launch just brings the existing window to the front.
        var mutexName = simulation ? @"Local\ZteTrafficMonitor.Desktop.Simulation" : @"Local\ZteTrafficMonitor.Desktop";
        _mutex = new Mutex(true, mutexName, out _ownsMutex);
        var eventName = mutexName + ".Show";
        if (!_ownsMutex)
        {
            if (!trayOnly)
            {
                try
                {
                    using var existing = EventWaitHandle.OpenExisting(eventName);
                    existing.Set();
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                }
            }

            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
        var listener = new Thread(() =>
        {
            while (_showEvent.WaitOne())
            {
                if (_exiting)
                {
                    break;
                }

                Dispatcher.Invoke(ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "ShowWindowListener",
        };
        listener.Start();

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show(args.Exception.GetBaseException().Message, AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        try
        {
            AppState.Initialize(simulation);
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show("The application database could not be opened:\n\n" + ex.GetBaseException().Message
                            + "\n\nIf the monitoring service is installed, run Install.bat again to repair folder permissions.",
                AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        ThemeManager.Apply(AppState.Settings.Ui.Theme);
        Loc.Apply(AppState.Settings.Ui.Language);

        if (simulation)
        {
            AppState.Portable = PortableCollector.CreateSimulation(AppState.Store, () => AppState.Settings);
            AppState.Portable.Start();
        }
        else if (SystemIntegration.QueryService() is null)
        {
            // Service not installed: collect while the app runs (portable mode) so Run.bat works on its own.
            StartPortableCollection();
        }

        _tray = new TrayAgent(ShowMainWindow, ExitApplication);
        if (!trayOnly)
        {
            ShowMainWindow();
        }
    }

    public void StartPortableCollection()
    {
        if (AppState.Portable is not null || AppState.SimulationMode)
        {
            return;
        }

        AppState.Portable = PortableCollector.CreateReal(AppState.Store, () => AppState.Settings);
        AppState.Portable.Start();
    }

    public void StopPortableCollection()
    {
        if (AppState.SimulationMode)
        {
            return;
        }

        AppState.Portable?.Stop();
        AppState.Portable = null;
    }

    public void ShowMainWindow()
    {
        if (_exiting)
        {
            return;
        }

        if (_main is null)
        {
            _main = new MainWindow();
            _main.Closed += (_, _) => _main = null;
        }

        _main.Show();
        if (_main.WindowState == WindowState.Minimized)
        {
            _main.WindowState = WindowState.Normal;
        }

        _main.Activate();
    }

    public void RefreshLanguage()
    {
        _tray?.BuildMenu();
    }

    /// <summary>Restarts the dashboard in (or out of) simulation mode.</summary>
    public void Restart(bool simulation)
    {
        var exe = Environment.ProcessPath;
        if (exe is not null)
        {
            if (_ownsMutex)
            {
                try
                {
                    _mutex?.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                }
            }

            _ownsMutex = false;
            _mutex?.Dispose();
            _mutex = null;
            Process.Start(new ProcessStartInfo { FileName = exe, Arguments = simulation ? "--simulation" : string.Empty, UseShellExecute = true });
        }

        ExitApplication();
    }

    public void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            AppState.Portable?.Stop();
        }
        catch (Exception ex)
        {
            LogCrash(ex);
        }

        _tray?.Dispose();
        _tray = null;
        _main?.CloseForExit();
        _showEvent?.Set();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        if (_ownsMutex)
        {
            try
            {
                _mutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
        }

        _mutex?.Dispose();
        base.OnExit(e);
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UserDataDir);
            File.AppendAllText(Path.Combine(AppPaths.UserDataDir, "desktop-errors.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " "
                + Core.Logging.Redactor.RedactSecrets(ex.ToString()) + Environment.NewLine);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
