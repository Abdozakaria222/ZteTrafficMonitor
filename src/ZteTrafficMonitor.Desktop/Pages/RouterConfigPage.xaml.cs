using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Desktop.Services;
using ZteTrafficMonitor.RouterIntegration.Compatibility;
using ZteTrafficMonitor.RouterIntegration.Upnp;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record CapabilityViewRow(string Title, string Status, string Method, string Evidence, string Tested);

public partial class RouterConfigPage : UserControl, IPage
{
    private bool _busy;

    public RouterConfigPage()
    {
        InitializeComponent();
        ProtocolCombo.ItemsSource = new[] { "HTTP", "HTTPS" };
        LoadSettings();
    }

    public bool AutoRefresh => false;

    private void LoadSettings()
    {
        var r = AppState.Settings.Router;
        HostBox.Text = r.Host;
        ProtocolCombo.SelectedIndex = r.UseHttps ? 1 : 0;
        UserBox.Text = r.Username;
        WebCheck.IsChecked = r.EnableWebInterface;
        UpnpCheck.IsChecked = r.EnableUpnp;
        SnmpCheck.IsChecked = r.EnableSnmp;
        CommunityBox.Text = r.SnmpCommunity;
        LocalCheck.IsChecked = r.EnableLocalAdapter;
        ReleaseCheck.IsChecked = r.ReleaseSessionAfterEachPoll;
        EstimateCheck.IsChecked = r.EnableRateEstimation;
    }

    public void Refresh()
    {
        var serviceMode = AppState.Portable is null && !AppState.SimulationMode;
        var configured = serviceMode
            ? AppState.ServiceStatus?.CredentialsConfigured == true
            : CredentialVault.Exists(AppPaths.UserCredentialFile);
        var problem = serviceMode ? AppState.ServiceStatus?.CredentialProblem : null;
        CredentialStateText.Text = !configured
            ? Loc.T("Router_CredsMissing")
            : problem is not null ? Loc.T("Router_CredsUnreadable") + " " + problem : Loc.T("Router_CredsSaved");

        var router = AppState.Store.GetRouter(AppState.Settings.Router.Host);
        ModelText.Text = Loc.T("Router_Model") + ": " + (router?.Model ?? "-") + "   " + Loc.T("Router_Hardware") + ": " + (router?.HardwareVersion ?? "-");
        FirmwareText.Text = Loc.T("Router_Firmware") + ": " + (router?.SoftwareVersion ?? "-") + "   " + Loc.T("Router_Console") + ": " + (router?.UiFamily ?? "-");
        var profile = ZteProfile.FromJson(AppState.Store.GetValue(ZteProfile.SettingsKey));
        ProfileText.Text = profile is null
            ? Loc.T("Router_NoProfile")
            : Loc.F("Router_ProfileFmt", profile.Endpoints.Count, string.Join(", ", profile.Endpoints.Select(e => e.Purpose.ToString()).Distinct()), profile.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));

        var caps = AppState.Store.GetCapabilities();
        CapsGrid.ItemsSource = caps.Select(c => new CapabilityViewRow(c.Title ?? c.Feature, Fmt.Capability(c.Status), c.Method ?? "-", c.Evidence ?? string.Empty, Fmt.Time(c.TestedMs))).ToList();
        CapsNote.Text = caps.Count == 0 ? Loc.T("Router_NoCaps") : Loc.T("Router_CapsNote");
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        var r = settings.Router;
        r.Host = string.IsNullOrWhiteSpace(HostBox.Text) ? AppInfo.DefaultRouterHost : HostBox.Text.Trim();
        r.UseHttps = ProtocolCombo.SelectedIndex == 1;
        r.Username = string.IsNullOrWhiteSpace(UserBox.Text) ? "admin" : UserBox.Text.Trim();
        r.EnableWebInterface = WebCheck.IsChecked == true;
        r.EnableUpnp = UpnpCheck.IsChecked == true;
        r.EnableSnmp = SnmpCheck.IsChecked == true;
        r.SnmpCommunity = string.IsNullOrWhiteSpace(CommunityBox.Text) ? "public" : CommunityBox.Text.Trim();
        r.EnableLocalAdapter = LocalCheck.IsChecked == true;
        r.ReleaseSessionAfterEachPoll = ReleaseCheck.IsChecked == true;
        r.EnableRateEstimation = EstimateCheck.IsChecked == true;
        await AppState.SaveSettingsAsync(settings);

        var message = Loc.T("Router_SettingsSaved");
        if (PasswordInput.Password.Length > 0)
        {
            var creds = new RouterCredentials(r.Username, PasswordInput.Password);
            if (AppState.Portable is null && !AppState.SimulationMode)
            {
                var (ok, error) = await AppState.Service.CommandAsync(IpcCommands.SetCredentials, new SetCredentialsPayload { Username = creds.Username, Password = creds.Password });
                message = ok ? Loc.T("Router_CredsSavedService") : Loc.T("Router_CredsFailed") + " " + error;

                // Test connection and the diagnostic run in this window, so it keeps its own copy,
                // encrypted for this Windows user only.
                try
                {
                    CredentialVault.Save(creds, CredentialScope.CurrentUser, AppPaths.UserCredentialFile);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    message += " " + Loc.T("Router_CredsUserCopyFailed") + " " + ex.Message;
                }

                AppState.ServiceStatus = await AppState.Service.GetStatusAsync() ?? AppState.ServiceStatus;
            }
            else
            {
                CredentialVault.Save(creds, CredentialScope.CurrentUser, AppPaths.UserCredentialFile);
                AppState.Portable?.Host.RequestRebuild();
                message = Loc.T("Router_CredsSavedUser");
            }

            PasswordInput.Clear();
        }

        LogBox.Text = message;
        Refresh();
    }

    private async void ClearCredentials_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.Portable is null && !AppState.SimulationMode)
        {
            await AppState.Service.CommandAsync(IpcCommands.ClearCredentials);
        }

        CredentialVault.Delete(AppPaths.UserCredentialFile);
        LogBox.Text = Loc.T("Router_CredsCleared");
        Refresh();
    }

    private RouterCredentials? CredentialsForTesting()
    {
        var user = string.IsNullOrWhiteSpace(UserBox.Text) ? "admin" : UserBox.Text.Trim();
        if (PasswordInput.Password.Length > 0)
        {
            return new RouterCredentials(user, PasswordInput.Password);
        }

        return CredentialVault.Load(CredentialScope.CurrentUser, AppPaths.UserCredentialFile);
    }

    /// <summary>
    /// What the monitoring has been doing with the internet counters: the accounting source, any
    /// counter frozen at its 32-bit maximum, and recent accounting and internet-counter events.
    /// Events of device and LAN/Wi-Fi counters (which can carry device names) are left out.
    /// </summary>
    private static System.Collections.Generic.List<string> MonitoringState(Data.TrafficStore store)
    {
        var lines = new System.Collections.Generic.List<string>();
        try
        {
            string Local(long ms) => TimeUtil.FromMs(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var since = long.TryParse(store.GetValue("state.accounting_source_since_ms"), out var s) ? " (since " + Local(s) + ")" : string.Empty;
            lines.Add("Dashboard version: " + AppInfo.BuildVersion + "; monitoring service version: "
                      + (AppState.Portable is not null ? "none (the dashboard collects)" : AppState.ServiceStatus?.ServiceVersion ?? "not running"));
            lines.Add("Accounting source: " + (store.GetValue("state.accounting_source") ?? "none") + since);
            var disabled = store.GetValue("state.unusable_sources");
            lines.Add("Sources disabled for good: " + (string.IsNullOrEmpty(disabled) ? "none" : disabled));
            foreach (var source in store.GetSources().Where(x => x.Kind == CounterKind.Wan))
            {
                var frozen = long.TryParse(store.GetValue(Collection.CollectionEngine.StateFrozenPrefix + source.Key), out var f) ? "frozen at its 32-bit maximum since " + Local(f) : "counting";
                lines.Add("WAN counter " + source.Key + ": " + frozen + "; last sample " + (source.LastSampleMs is { } last ? Local(last) : "never"));
            }

            var wanEvents = store.GetEvents(3000)
                .Where(e => e.Kind is "accounting-source" or "router-reboot" or "diagnostic" or "service"
                            || (e.Kind == "counter" && (e.Detail ?? string.Empty).StartsWith("WAN", StringComparison.Ordinal)))
                .Take(40)
                .ToList();
            lines.Add("Recent events (" + wanEvents.Count + ", newest first):");
            lines.AddRange(wanEvents.Select(e => "  " + Local(e.TimestampMs) + "  " + e.Kind + ": " + e.Detail));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lines.Add("Monitoring state could not be read: " + ex.Message);
        }

        return lines;
    }

    /// <summary>
    /// Writes the result of "Test connection" to the diagnostics folder so it can be shared. It
    /// holds HTTP statuses, response formats and page markers only: no password, token or cookie value.
    /// </summary>
    private static string? SaveLoginTest(string host, bool https, string family, LoginOutcome result, System.Collections.Generic.List<string> trace,
        System.Collections.Generic.List<string> analysis)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DiagnosticsDir);
            var path = Path.Combine(AppPaths.DiagnosticsDir, "login-test-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
            var lines = new System.Collections.Generic.List<string>
            {
                AppInfo.ProductName + " " + AppInfo.BuildVersion + " - Test connection",
                "Time: " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", System.Globalization.CultureInfo.InvariantCulture),
                "Router: " + (https ? "https://" : "http://") + host,
                "Web console: " + family,
                "Result: " + (result.Success ? "logged in" : "not logged in") + " - " + Core.Logging.Redactor.RedactSecrets(result.Message),
                string.Empty,
                "Login trace (no passwords, tokens or cookie values):",
            };
            lines.AddRange(trace.Select(t => "  " + Core.Logging.Redactor.RedactSecrets(t)));
            lines.Add(string.Empty);
            lines.Add("Login page analysis (router firmware code, token values masked):");
            lines.AddRange(analysis.Select(a => "  " + a));
            File.WriteAllLines(path, lines);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Log(string line)
    {
        LogBox.AppendText(DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "  " + line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var creds = CredentialsForTesting();
        if (creds is null)
        {
            LogBox.Text = Loc.T("Router_EnterPassword");
            return;
        }

        _busy = true;
        LogBox.Clear();
        var host = string.IsNullOrWhiteSpace(HostBox.Text) ? AppInfo.DefaultRouterHost : HostBox.Text.Trim();
        var https = ProtocolCombo.SelectedIndex == 1;
        try
        {
            await PauseCollectorAsync();
            Log(AppInfo.ProductName + " " + AppInfo.BuildVersion);
            Log(Loc.T("Router_Testing") + " " + host);
            var outcome = await Task.Run(async () =>
            {
                using var session = new ZteSession(new ZteSessionOptions { Host = host, UseHttps = https });
                var family = await session.DetectFamilyAsync(CancellationToken.None);

                // How the router's own login page logs in (static page and scripts, read-only).
                var analysis = await LoginPageAnalyzer.AnalyzeAsync(session, CancellationToken.None);
                var result = await session.LoginAsync(creds.Username, creds.Password, CancellationToken.None);
                var trace = session.LoginTrace.ToList();
                if (result.Success)
                {
                    await session.LogoutAsync(CancellationToken.None);
                }

                return (family, result, trace, analysis);
            });
            Log(Loc.T("Router_Console") + ": " + outcome.family);
            Log((outcome.result.Success ? "✓ " : "✗ ") + outcome.result.Message);

            // The step-by-step trace has no password, token or cookie values (see ZteSession.Describe).
            foreach (var step in outcome.trace)
            {
                Log("    " + step);
            }

            var saved = SaveLoginTest(host, https, outcome.family, outcome.result, outcome.trace, outcome.analysis);
            if (saved is not null)
            {
                Log(Loc.T("Router_ReportSaved") + " " + saved);
            }
        }
        catch (Exception ex)
        {
            Log("✗ " + ex.GetBaseException().Message);
        }
        finally
        {
            await ResumeCollectorAsync();
            _busy = false;
        }
    }

    private async void Diagnostic_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var active = ActiveTestCheck.IsChecked == true;
        if (active && MessageBox.Show(Loc.T("Router_ActiveConfirm"), AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        var creds = CredentialsForTesting();
        if (creds is null && MessageBox.Show(Loc.T("Router_NoPasswordConfirm"), AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _busy = true;
        DiagButton.IsEnabled = false;
        LogBox.Clear();
        var settings = AppState.Settings;
        var options = new CompatibilityOptions
        {
            Host = string.IsNullOrWhiteSpace(HostBox.Text) ? AppInfo.DefaultRouterHost : HostBox.Text.Trim(),
            UseHttps = ProtocolCombo.SelectedIndex == 1,
            Credentials = creds,
            ActiveDownloadTest = active,
            TestSnmp = true,
            SnmpCommunity = string.IsNullOrWhiteSpace(CommunityBox.Text) ? "public" : CommunityBox.Text.Trim(),
            TestUpnp = true,
            Samples = 3,
            SampleIntervalSeconds = 15,
        };

        try
        {
            await PauseCollectorAsync();
            var progress = new Progress<string>(Log);
            var report = await Task.Run(() => new CompatibilityTester().RunAsync(options, progress, CancellationToken.None));
            if (!AppState.SimulationMode)
            {
                report.MonitoringState = MonitoringState(AppState.Store);
            }

            var files = ReportRenderer.WriteFiles(report, AppPaths.DiagnosticsDir);
            if (!AppState.SimulationMode)
            {
                if (report.Profile is not null && report.Profile.Endpoints.Count > 0)
                {
                    AppState.Store.SetValue(ZteProfile.SettingsKey, report.Profile.ToJson());
                }

                if (report.UpnpLocation is not null)
                {
                    AppState.Store.SetValue(UpnpSource.CachedLocationKey, report.UpnpLocation);
                }

                AppState.Store.SaveCapabilities(report.Results, TimeUtil.ToMs(DateTimeOffset.UtcNow));
                AppState.Store.AddEvent("diagnostic", "Compatibility diagnostic completed from the desktop app.");
                await AppState.Service.CommandAsync(IpcCommands.ReloadSettings);
                AppState.Portable?.Host.RequestRebuild();
            }

            Log("----");
            foreach (var r in report.Results)
            {
                Log(Fmt.Capability(r.Status).PadRight(28) + r.Title);
            }

            foreach (var rec in report.Recommendations)
            {
                Log("* " + rec);
            }

            Log(Loc.T("Router_ReportSaved") + " " + files.Markdown);
            Log(Loc.T("Router_ShareableSaved") + " " + files.Structure);
        }
        catch (Exception ex)
        {
            Log("✗ " + ex.GetBaseException().Message);
        }
        finally
        {
            await ResumeCollectorAsync();
            DiagButton.IsEnabled = true;
            _busy = false;
            Refresh();
        }
    }

    /// <summary>The router allows few admin sessions, so collection pauses while the diagnostic logs in.</summary>
    private static async Task PauseCollectorAsync()
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Pause(TimeSpan.FromMinutes(10));
        }
        else
        {
            await AppState.Service.CommandAsync(IpcCommands.PauseCollection, new PausePayload { Minutes = 10 });
        }

        await Task.Delay(2500);
    }

    private static async Task ResumeCollectorAsync()
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Resume();
        }
        else
        {
            await AppState.Service.CommandAsync(IpcCommands.ResumeCollection);
        }
    }

    private void OpenReports_Click(object sender, RoutedEventArgs e) => SystemIntegration.OpenFolder(AppPaths.DiagnosticsDir);
}
