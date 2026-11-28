using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PharmaDocShare.Client.ViewModels;

namespace PharmaDocShare.Client.Views;

public partial class LoginView : UserControl
{
    public LoginView()
    {
        InitializeComponent();
        Loaded += LoginView_Loaded;
        Unloaded += LoginView_Unloaded;
    }

    private static string GetAgreementFlagPath()
    {
        string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        System.IO.Directory.CreateDirectory(dir);
        return System.IO.Path.Combine(dir, "eula_accepted.flag");
    }

    private void LoginView_Loaded(object sender, RoutedEventArgs e)
    {
        CheckCapsLock();
        try
        {
            if (!System.IO.File.Exists(GetAgreementFlagPath()) && LegalAgreementOverlay != null)
                LegalAgreementOverlay.Visibility = Visibility.Visible;
        }
        catch { }

        if (Window.GetWindow(this) is Window parentWindow)
        {
            parentWindow.PreviewKeyDown += OnWindowPreviewKeyDown;
            parentWindow.PreviewKeyUp += OnWindowPreviewKeyUp;
        }
    }

    private void LoginView_Unloaded(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is Window parentWindow)
        {
            parentWindow.PreviewKeyDown -= OnWindowPreviewKeyDown;
            parentWindow.PreviewKeyUp -= OnWindowPreviewKeyUp;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        CheckCapsLock();
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        CheckCapsLock();
    }

    private void CheckCapsLock()
    {
        bool isCapsLock = Console.CapsLock || Keyboard.IsKeyToggled(Key.CapsLock);
        if (CapsLockWarning != null)
        {
            CapsLockWarning.Visibility = isCapsLock ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ChkAcceptAgreement_Changed(object sender, RoutedEventArgs e)
    {
        if (BtnAcceptAgreement != null)
            BtnAcceptAgreement.IsEnabled = ChkAcceptAgreement.IsChecked == true;
    }

    private void BtnAcceptAgreement_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.File.WriteAllText(GetAgreementFlagPath(), $"Accepted on {DateTime.UtcNow:O} by {Environment.UserName} on {Environment.MachineName}");
        }
        catch { }
        LegalAgreementOverlay.Visibility = Visibility.Collapsed;
    }

    private void BtnDeclineAgreement_Click(object sender, RoutedEventArgs e)
    {
        Application.Current?.Shutdown();
    }

    private void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (string.IsNullOrEmpty(PasswordInput.Password))
            {
                PasswordInput.Focus();
            }
            else
            {
                TriggerLogin();
            }
        }
    }

    private void PasswordInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TriggerLogin();
        }
    }

    private void TriggerLogin()
    {
        if (DataContext is LoginViewModel vm)
        {
            vm.Password = PasswordInput.Password;
            if (vm.LoginCommand.CanExecute(null))
            {
                vm.LoginCommand.Execute(null);
            }
        }
    }

    private void PasswordInput_PasswordChanged(object sender, RoutedEventArgs e)
    {
        CheckCapsLock();
        if (DataContext is LoginViewModel vm)
        {
            vm.Password = PasswordInput.Password;
        }
    }
}
