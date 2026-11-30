using System;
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
        CredentialStateText.Text = configured ? Loc.T("Router_CredsSaved") : Loc.T("Router_CredsMissing");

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
            Log(Loc.T("Router_Testing") + " " + host);
            var outcome = await Task.Run(async () =>
            {
                using var session = new ZteSession(new ZteSessionOptions { Host = host, UseHttps = https });
                var family = await session.DetectFamilyAsync(CancellationToken.None);
                var result = await session.LoginAsync(creds.Username, creds.Password, CancellationToken.None);
                if (result.Success)
                {
                    await session.LogoutAsync(CancellationToken.None);
                }

                return (family, result);
            });
            Log(Loc.T("Router_Console") + ": " + outcome.family);
            Log((outcome.result.Success ? "✓ " : "✗ ") + outcome.result.Message);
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
