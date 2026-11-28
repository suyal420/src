using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;

namespace PharmaDocShare.Client.Views;

/// <summary>
/// Admin dialog to create a new employee account directly.
/// </summary>
public partial class CreateUserDialog : Window
{
    public UserCreateRequest? ResultRequest { get; private set; }

    public CreateUserDialog()
    {
        InitializeComponent();
        // Do not pre-fill automated password; admin enters password manually
        TxtPassword.Text = string.Empty;
    }

    private void GeneratePassword_Click(object sender, RoutedEventArgs e)
    {
        GenerateRandomPassword();
    }

    private void GenerateRandomPassword()
    {
        TxtPassword.Text = $"Pharma@{Random.Shared.Next(100000, 999999)}!";
    }

    private void Create_Click(object sender, RoutedEventArgs e)
    {
        string fullName = TxtFullName.Text.Trim();
        string username = TxtUsername.Text.Trim();
        string password = TxtPassword.Text.Trim();

        if (string.IsNullOrWhiteSpace(fullName))
        {
            ShowError("Please enter the employee's full name.");
            return;
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            ShowError("Please enter a username or employee ID.");
            return;
        }

        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
        {
            ShowError("Password must be at least 6 characters.");
            return;
        }

        string department = (CmbDepartment.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Quality Control (QC)";
        string roleStr = (CmbRole.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Staff";

        UserRole role = UserRole.Staff;
        if (roleStr.Contains("Manager", StringComparison.OrdinalIgnoreCase)) role = UserRole.Manager;
        else if (roleStr.Contains("Auditor", StringComparison.OrdinalIgnoreCase)) role = UserRole.Auditor;
        else if (roleStr.Contains("Admin", StringComparison.OrdinalIgnoreCase)) role = UserRole.Admin;

        ResultRequest = new UserCreateRequest
        {
            FullName = fullName,
            Username = username,
            Password = password,
            Department = department,
            Role = role,
            Email = $"{username.ToLowerInvariant()}@company.local"
        };

        DialogResult = true;
    }

    private void ShowError(string message)
    {
        TxtError.Text = message;
        TxtError.Visibility = Visibility.Visible;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }
}
