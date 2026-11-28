using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace PharmaDocShare.Client.Views;

public partial class DesktopReminderToast : Window
{
    private readonly DispatcherTimer _autoCloseTimer;
    private readonly string _title;
    private readonly string _message;
    private readonly string _fileName;
    private readonly string _reminderType;
    private readonly Action? _onOpen;
    private readonly Action? _onDismiss;

    public DesktopReminderToast(string title, string message, string fileName, string reminderType, Action? onOpen, Action? onDismiss)
    {
        InitializeComponent();
        _title = title;
        _message = message;
        _fileName = fileName;
        _reminderType = reminderType;
        _onOpen = onOpen;
        _onDismiss = onDismiss;

        TxtTitle.Text = title;
        TxtMessage.Text = message;
        TxtFileName.Text = fileName;
        if (string.Equals(fileName, "Personal Reminder", StringComparison.OrdinalIgnoreCase))
        {
            BtnOpen.Content = "⏰ View Reminders";
        }

        bool isExpiry = reminderType.Equals("Expiry", StringComparison.OrdinalIgnoreCase);

        if (isExpiry)
        {
            TxtTypeIcon.Text = "🚨";
            ToastCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
            ToastCard.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB));
            TxtTitle.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            BtnOpen.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26));
        }
        else
        {
            TxtTypeIcon.Text = "📋";
            ToastCard.BorderBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ToastCard.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFE, 0xF5));
            TxtTitle.Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            BtnOpen.Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
        }

        Loaded += DesktopReminderToast_Loaded;

        _autoCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };
        _autoCloseTimer.Start();
    }

    private void DesktopReminderToast_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - ActualWidth - 20;
            Top = workArea.Bottom - ActualHeight - 44;
            System.Media.SystemSounds.Exclamation.Play();
        }
        catch { }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Close();
        _onOpen?.Invoke();
    }

    private void Snooze_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Close();

        var snoozeTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        snoozeTimer.Tick += (_, _) =>
        {
            snoozeTimer.Stop();
            ShowToast(_title, _message, _fileName, _reminderType, _onOpen, _onDismiss);
        };
        snoozeTimer.Start();
    }

    private void Dismiss_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Close();
        _onDismiss?.Invoke();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        _autoCloseTimer.Stop();
        Close();
        _onDismiss?.Invoke();
    }

    public static void ShowToast(string title, string message, string fileName, string reminderType, Action? onOpen, Action? onDismiss)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var toast = new DesktopReminderToast(title, message, fileName, reminderType, onOpen, onDismiss);
                toast.Show();
            }
            catch { }
        });
    }
}
