using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>
/// Self test used by the build pipeline: <c>ZteTrafficMonitor.exe --smoke-test</c> opens every
/// page in English/light and Arabic/dark with SIMULATED data in a temporary folder (never the real
/// history), writes smoke-test.txt and exits with code 0 when every page loaded, otherwise 1.
/// </summary>
public static class SmokeTest
{
    private static readonly string[] PageKeys =
    {
        "dashboard", "live", "consumption", "devices", "device", "daily", "monthly", "reports",
        "prediction", "router", "service", "alerts", "database", "settings",
    };

    public static void Run(Application app)
    {
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable)))
        {
            AppPaths.OverrideRoot(Path.Combine(Path.GetTempPath(), "ZteTrafficMonitor-smoke-test"));
        }

        var log = new List<string> { AppInfo.ProductName + " " + AppInfo.BuildVersion };
        var failures = 0;
        app.DispatcherUnhandledException += (_, args) =>
        {
            failures++;
            log.Add("FAIL unhandled: " + args.Exception);
            args.Handled = true;
        };

        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                AppState.Initialize(simulation: true);
                await Task.Run(() => SimulationHistoryGenerator.Generate(AppState.Store, AppState.Settings, 3, null, CancellationToken.None));
                AppState.ReloadSettings();
                AppState.Portable = PortableCollector.CreateSimulation(AppState.Store, () => AppState.Settings);
                AppState.Portable.Start();
                var deviceId = AppState.Store.GetDevices().Select(d => (long?)d.Id).FirstOrDefault();
                log.Add("Simulated devices: " + AppState.Store.GetDevices().Count);

                foreach (var (language, theme) in new[] { ("en", "Light"), ("ar", "Dark") })
                {
                    ThemeManager.Apply(theme);
                    Loc.Apply(language);
                    var window = new MainWindow();
                    window.Show();
                    await Task.Delay(1500);
                    foreach (var key in PageKeys)
                    {
                        try
                        {
                            window.Navigate(key, key == "device" ? deviceId : null);
                            await Task.Delay(700);
                            window.UpdateLayout();
                            log.Add("OK   " + language + "/" + theme + " " + key);
                        }
                        catch (Exception ex)
                        {
                            failures++;
                            log.Add("FAIL " + language + "/" + theme + " " + key + ": " + ex);
                        }
                    }

                    window.CloseForExit();
                }
            }
            catch (Exception ex)
            {
                failures++;
                log.Add("FAIL start-up: " + ex);
            }
            finally
            {
                AppState.Portable?.Stop();
            }

            log.Add(failures == 0 ? "SMOKE TEST PASSED" : "SMOKE TEST FAILED (" + failures + " problem(s))");
            try
            {
                Directory.CreateDirectory(AppPaths.Root);
                File.WriteAllLines(Path.Combine(AppPaths.Root, "smoke-test.txt"), log);
            }
            catch (IOException)
            {
            }

            app.Shutdown(failures == 0 ? 0 : 1);
        });
    }
}
