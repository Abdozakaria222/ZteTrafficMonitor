using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record BackupViewRow(string Name, string FullPath, string Time, string Size);

public partial class DatabasePage : UserControl, IPage
{
    public DatabasePage()
    {
        InitializeComponent();
        LoadSettings();
    }

    public bool AutoRefresh => false;

    private BackupManager Backups => new(AppState.Database, AppPaths.BackupDir);

    private void LoadSettings()
    {
        var s = AppState.Settings;
        AutoBackupCheck.IsChecked = s.Backup.AutomaticBackup;
        BackupHoursBox.Text = s.Backup.IntervalHours.ToString(CultureInfo.InvariantCulture);
        KeepBox.Text = s.Backup.KeepCount.ToString(CultureInfo.InvariantCulture);
        RawDaysBox.Text = s.Collection.RawSampleRetentionDays.ToString(CultureInfo.InvariantCulture);
        IntervalDaysBox.Text = s.Collection.IntervalRetentionDays.ToString(CultureInfo.InvariantCulture);
    }

    public void Refresh()
    {
        var stats = AppState.Store.GetStats();
        PathText.Text = Loc.T("Db_Path") + ": " + AppState.Database.FilePath + (AppState.SimulationMode ? "  (SIMULATION)" : string.Empty);
        SizeText.Text = Loc.T("Db_Size") + ": " + ByteUnits.Format(stats.FileBytes, DisplayUnit.MB, 1);
        SchemaText.Text = Loc.T("Db_Schema") + ": " + stats.SchemaVersion.ToString(CultureInfo.InvariantCulture);
        CountsText.Text = Loc.F("Db_CountsFmt", stats.Devices, stats.Sources, stats.Samples, stats.Intervals, stats.Alerts, stats.Events);
        BackupsGrid.ItemsSource = Backups.ListBackups()
            .Select(f => new BackupViewRow(f.Name, f.FullName, f.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ByteUnits.Format(f.Length, DisplayUnit.MB, 1)))
            .ToList();
    }

    private async void Integrity_Click(object sender, RoutedEventArgs e)
    {
        CheckText.Text = Loc.T("Db_Checking");
        var result = await Task.Run(() => AppState.Database.IntegrityCheck());
        CheckText.Text = Loc.T("Db_IntegrityResult") + ": " + result;
    }

    private async void Consistency_Click(object sender, RoutedEventArgs e)
    {
        CheckText.Text = Loc.T("Db_Checking");
        var today = AppState.Usage.Today;
        var problems = await Task.Run(() => AppState.Store.VerifyAggregates(
            AppState.Store.WanTotalSourceId(), TimeUtil.DayKey(today.AddDays(-30)), TimeUtil.DayKey(today)));
        CheckText.Text = problems.Count == 0 ? Loc.T("Db_Consistent") : Loc.T("Db_Inconsistent") + "\n" + string.Join("\n", problems.Take(10));
    }

    private async void BackupNow_Click(object sender, RoutedEventArgs e)
    {
        BackupStatusText.Text = Loc.T("Db_Working");
        try
        {
            string? file;
            if (AppState.Portable is null && !AppState.SimulationMode && AppState.ServiceAvailable)
            {
                var (ok, result) = await AppState.Service.CommandWithTextAsync(IpcCommands.BackupNow);
                file = ok ? result : throw new InvalidOperationException(result);
            }
            else
            {
                file = await Task.Run(() => Backups.CreateBackup("manual"));
            }

            BackupStatusText.Text = Loc.T("Db_BackupDone") + " " + file;
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = Loc.T("Db_Failed") + " " + ex.GetBaseException().Message;
        }

        Refresh();
    }

    private async void Restore_Click(object sender, RoutedEventArgs e)
    {
        if (BackupsGrid.SelectedItem is not BackupViewRow row)
        {
            BackupStatusText.Text = Loc.T("Db_SelectBackup");
            return;
        }

        if (MessageBox.Show(Loc.F("Db_RestoreConfirmFmt", row.Name), AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        BackupStatusText.Text = Loc.T("Db_Working");
        try
        {
            if (AppState.Portable is null && !AppState.SimulationMode && AppState.ServiceAvailable)
            {
                var (ok, result) = await AppState.Service.CommandWithTextAsync(IpcCommands.RestoreBackup, new RestorePayload { BackupFile = row.FullPath }, 120000);
                BackupStatusText.Text = ok ? Loc.T("Db_RestoreDone") : Loc.T("Db_Failed") + " " + result;
            }
            else
            {
                AppState.Portable?.Host.Pause(TimeSpan.FromMinutes(2));
                await Task.Delay(1500);
                await Task.Run(() => AppState.Database.RestoreFrom(row.FullPath, AppPaths.BackupDir));
                AppState.Portable?.Host.Resume();
                AppState.Portable?.Host.RequestRebuild();
                BackupStatusText.Text = Loc.T("Db_RestoreDone");
            }

            AppState.ReloadSettings();
        }
        catch (Exception ex)
        {
            BackupStatusText.Text = Loc.T("Db_Failed") + " " + ex.GetBaseException().Message;
        }

        Refresh();
    }

    private async void SaveRetention_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        settings.Backup.AutomaticBackup = AutoBackupCheck.IsChecked == true;
        if (int.TryParse(BackupHoursBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours))
        {
            settings.Backup.IntervalHours = hours;
        }

        if (int.TryParse(KeepBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var keep))
        {
            settings.Backup.KeepCount = keep;
        }

        if (int.TryParse(RawDaysBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var raw))
        {
            settings.Collection.RawSampleRetentionDays = raw;
        }

        if (int.TryParse(IntervalDaysBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var intervals))
        {
            settings.Collection.IntervalRetentionDays = intervals;
        }

        await AppState.SaveSettingsAsync(settings);
        LoadSettings();
        BackupStatusText.Text = Loc.T("Common_Saved");
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        SystemIntegration.OpenFolder(Path.GetDirectoryName(AppState.Database.FilePath) ?? AppPaths.DataDir);

    private void OpenBackups_Click(object sender, RoutedEventArgs e) => SystemIntegration.OpenFolder(AppPaths.BackupDir);
}
