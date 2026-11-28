using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Views;

public partial class AutoLockSettingsDialog : Window
{
    private readonly ServerConfig _config;

    public AutoLockSettingsDialog(ServerConfig config)
    {
        InitializeComponent();
        _config = config;

        int mins = config.AutoLockMinutes;
        if (mins <= 0)
        {
            ChkEnableAutoLock.IsChecked = false;
            CmbTimeoutMinutes.IsEnabled = false;
            PnlCustomDuration.Visibility = Visibility.Collapsed;
        }
        else
        {
            ChkEnableAutoLock.IsChecked = true;
            CmbTimeoutMinutes.IsEnabled = true;

            bool found = false;
            foreach (ComboBoxItem item in CmbTimeoutMinutes.Items)
            {
                if (item.Tag?.ToString() == mins.ToString())
                {
                    CmbTimeoutMinutes.SelectedItem = item;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                // Select custom
                foreach (ComboBoxItem item in CmbTimeoutMinutes.Items)
                {
                    if (item.Tag?.ToString() == "custom")
                    {
                        CmbTimeoutMinutes.SelectedItem = item;
                        TxtCustomMinutes.Text = mins.ToString();
                        PnlCustomDuration.Visibility = Visibility.Visible;
                        break;
                    }
                }
            }
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void ChkEnableAutoLock_Changed(object sender, RoutedEventArgs e)
    {
        if (CmbTimeoutMinutes != null)
        {
            CmbTimeoutMinutes.IsEnabled = ChkEnableAutoLock.IsChecked == true;
            if (PnlCustomDuration != null)
            {
                PnlCustomDuration.IsEnabled = ChkEnableAutoLock.IsChecked == true;
            }
        }
    }

    private void CmbTimeoutMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PnlCustomDuration == null) return;

        if (CmbTimeoutMinutes.SelectedItem is ComboBoxItem item && item.Tag?.ToString() == "custom")
        {
            PnlCustomDuration.Visibility = Visibility.Visible;
        }
        else
        {
            PnlCustomDuration.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        if (ChkEnableAutoLock.IsChecked != true)
        {
            _config.AutoLockMinutes = 0; // 0 = disabled
        }
        else
        {
            if (CmbTimeoutMinutes.SelectedItem is ComboBoxItem item)
            {
                string tag = item.Tag?.ToString() ?? "15";
                if (tag == "custom")
                {
                    if (!int.TryParse(TxtCustomMinutes.Text.Trim(), out int customMins) || customMins < 1 || customMins > 1440)
                    {
                        ModernMessageBox.Show(this, "Please enter a valid duration between 1 and 1440 minutes.", "Invalid Duration", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                    _config.AutoLockMinutes = customMins;
                }
                else if (int.TryParse(tag, out int mins))
                {
                    _config.AutoLockMinutes = mins;
                }
            }
        }

        App.SaveConfig();
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
