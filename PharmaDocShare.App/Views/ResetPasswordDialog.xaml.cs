using System.Windows;
using System.Windows.Input;

namespace PharmaDocShare.Views;

public partial class ResetPasswordDialog : Window
{
    public string NewPassword { get; private set; } = string.Empty;
    private bool _isPasswordVisible = false;

    public ResetPasswordDialog(string fullName, string username, string department, string role)
    {
        InitializeComponent();
        TxtEmployeeName.Text = fullName;
        TxtEmployeeDetails.Text = $"@{username} • {department} • {role}";
        TxtUserSubheader.Text = $"Set new password for {fullName} (@{username})";
        Loaded += (_, _) => TxtPasswordBox.Focus();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void ToggleShowPassword_Click(object sender, RoutedEventArgs e)
    {
        _isPasswordVisible = !_isPasswordVisible;
        if (_isPasswordVisible)
        {
            TxtPasswordPlain.Text = TxtPasswordBox.Password;
            TxtConfirmPlain.Text = TxtConfirmBox.Password;
            TxtPasswordPlain.Visibility = Visibility.Visible;
            TxtConfirmPlain.Visibility = Visibility.Visible;
            TxtPasswordBox.Visibility = Visibility.Collapsed;
            TxtConfirmBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtPasswordBox.Password = TxtPasswordPlain.Text;
            TxtConfirmBox.Password = TxtConfirmPlain.Text;
            TxtPasswordPlain.Visibility = Visibility.Collapsed;
            TxtConfirmPlain.Visibility = Visibility.Collapsed;
            TxtPasswordBox.Visibility = Visibility.Visible;
            TxtConfirmBox.Visibility = Visibility.Visible;
        }
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        string pass = _isPasswordVisible ? TxtPasswordPlain.Text : TxtPasswordBox.Password;
        string confirm = _isPasswordVisible ? TxtConfirmPlain.Text : TxtConfirmBox.Password;

        if (string.IsNullOrWhiteSpace(pass))
        {
            ShowError("Please enter a new password.");
            return;
        }

        if (pass.Length < 6)
        {
            ShowError("Password must be at least 6 characters long.");
            return;
        }

        if (pass != confirm)
        {
            ShowError("Passwords do not match. Please re-enter.");
            return;
        }

        NewPassword = pass;
        DialogResult = true;
    }

    private void ShowError(string message)
    {
        TxtError.Text = message;
        TxtError.Visibility = Visibility.Visible;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
