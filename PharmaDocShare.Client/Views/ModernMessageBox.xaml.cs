using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PharmaDocShare.Views;

public partial class ModernMessageBox : Window
{
    public MessageBoxResult Result { get; private set; } = MessageBoxResult.None;

    public ModernMessageBox()
    {
        InitializeComponent();
        PreviewKeyDown += ModernMessageBox_PreviewKeyDown;
    }

    private void ModernMessageBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (BtnCancel.Visibility == Visibility.Visible)
            {
                Result = MessageBoxResult.Cancel;
                DialogResult = false;
            }
            else if (BtnNo.Visibility == Visibility.Visible)
            {
                Result = MessageBoxResult.No;
                DialogResult = false;
            }
            else
            {
                Result = MessageBoxResult.OK;
                DialogResult = true;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            if (BtnYes.Visibility == Visibility.Visible)
            {
                Result = MessageBoxResult.Yes;
                DialogResult = true;
            }
            else if (BtnOk.Visibility == Visibility.Visible)
            {
                Result = MessageBoxResult.OK;
                DialogResult = true;
            }
            e.Handled = true;
        }
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Cancel;
        DialogResult = false;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.OK;
        DialogResult = true;
    }

    private void BtnYes_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Yes;
        DialogResult = true;
    }

    private void BtnNo_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.No;
        DialogResult = false;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Result = MessageBoxResult.Cancel;
        DialogResult = false;
    }

    public static MessageBoxResult Show(string message, string title = "DocShare", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.Information)
    {
        Window? owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible)
                        ?? Application.Current?.MainWindow;
        return Show(owner, message, title, buttons, icon);
    }

    public static MessageBoxResult Show(Window? owner, string message, string title = "DocShare", MessageBoxButton buttons = MessageBoxButton.OK, MessageBoxImage icon = MessageBoxImage.Information)
    {
        if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
        {
            return Application.Current.Dispatcher.Invoke(() => Show(owner, message, title, buttons, icon));
        }

        var box = new ModernMessageBox();

        if (owner != null && owner.IsVisible)
        {
            box.Owner = owner;
            box.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            box.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        box.TxtTitle.Text = title;
        box.TxtMessage.Text = message;

        // Configure Icon and Header Style
        switch (icon)
        {
            case MessageBoxImage.Information:
                box.TxtIcon.Text = "ℹ️";
                box.IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF));
                box.IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
                box.HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
                break;
            case MessageBoxImage.Warning:
                box.TxtIcon.Text = "⚠️";
                box.IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xF3, 0xC7));
                box.IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFD, 0xE6, 0x8A));
                box.HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xFB, 0xEB));
                break;
            case MessageBoxImage.Error:
                box.TxtIcon.Text = "❌";
                box.IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2));
                box.IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFE, 0xCA, 0xCA));
                box.HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2));
                break;
            case MessageBoxImage.Question:
                box.TxtIcon.Text = "❓";
                box.IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xF3, 0xE8, 0xFF));
                box.IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE9, 0xD5, 0xFF));
                box.HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0xFA, 0xF5, 0xFF));
                break;
            default:
                if (message.Contains("✅") || message.Contains("success", StringComparison.OrdinalIgnoreCase))
                {
                    box.TxtIcon.Text = "✅";
                    box.IconBadge.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
                    box.IconBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(0xBB, 0xF7, 0xD0));
                    box.HeaderBorder.Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xFD, 0xF4));
                }
                break;
        }

        // Configure Buttons
        switch (buttons)
        {
            case MessageBoxButton.OK:
                box.BtnOk.Visibility = Visibility.Visible;
                box.BtnYes.Visibility = Visibility.Collapsed;
                box.BtnNo.Visibility = Visibility.Collapsed;
                box.BtnCancel.Visibility = Visibility.Collapsed;
                break;
            case MessageBoxButton.OKCancel:
                box.BtnOk.Visibility = Visibility.Visible;
                box.BtnCancel.Visibility = Visibility.Visible;
                box.BtnYes.Visibility = Visibility.Collapsed;
                box.BtnNo.Visibility = Visibility.Collapsed;
                break;
            case MessageBoxButton.YesNo:
                box.BtnOk.Visibility = Visibility.Collapsed;
                box.BtnCancel.Visibility = Visibility.Collapsed;
                box.BtnYes.Visibility = Visibility.Visible;
                box.BtnNo.Visibility = Visibility.Visible;
                break;
            case MessageBoxButton.YesNoCancel:
                box.BtnOk.Visibility = Visibility.Collapsed;
                box.BtnCancel.Visibility = Visibility.Visible;
                box.BtnYes.Visibility = Visibility.Visible;
                box.BtnNo.Visibility = Visibility.Visible;
                break;
        }

        box.ShowDialog();
        return box.Result;
    }
}
