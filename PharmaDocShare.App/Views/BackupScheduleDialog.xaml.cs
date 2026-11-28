using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Views;

public partial class BackupScheduleDialog : Window
{
    private readonly ServerConfig _config;

    public BackupScheduleDialog(ServerConfig config)
    {
        InitializeComponent();
        _config = config;

        ChkAutoBackup.IsChecked = config.AutoBackupEnabled;
        TxtMorningTime.Text = string.IsNullOrWhiteSpace(config.BackupMorningTime) ? "10:00" : config.BackupMorningTime;
        TxtEveningTime.Text = string.IsNullOrWhiteSpace(config.BackupEveningTime) ? "18:00" : config.BackupEveningTime;
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string m = TxtMorningTime.Text.Trim();
        string ev = TxtEveningTime.Text.Trim();

        if (!IsValidTime(m))
        {
            ModernMessageBox.Show(this, "Please enter a valid morning time in 24-hour format (e.g. 10:00).", "Invalid Time", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!IsValidTime(ev))
        {
            ModernMessageBox.Show(this, "Please enter a valid evening time in 24-hour format (e.g. 18:00).", "Invalid Time", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _config.AutoBackupEnabled = ChkAutoBackup.IsChecked == true;
        _config.BackupMorningTime = m;
        _config.BackupEveningTime = ev;
        App.SaveConfig();

        DialogResult = true;
    }

    private static bool IsValidTime(string timeStr)
    {
        if (string.IsNullOrWhiteSpace(timeStr)) return false;
        var parts = timeStr.Split(':');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out int h) || h < 0 || h > 23) return false;
        if (!int.TryParse(parts[1], out int min) || min < 0 || min > 59) return false;
        return true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
