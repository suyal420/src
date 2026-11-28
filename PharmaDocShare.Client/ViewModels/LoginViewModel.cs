using System.Collections.ObjectModel;
using System.Windows.Input;
using PharmaDocShare.Client.Services;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Core.Services;
using PharmaDocShare.Views;

namespace PharmaDocShare.Client.ViewModels;

public sealed class LoginViewModel : BaseViewModel
{
    private readonly ConnectionService _connection;
    private readonly Action<LoginResponse> _onLoginSuccess;

    private string _autoDetectMessage = string.Empty;
    public string AutoDetectMessage
    {
        get => _autoDetectMessage;
        set
        {
            if (SetProperty(ref _autoDetectMessage, value))
            {
                OnPropertyChanged(nameof(HasAutoDetectMessage));
            }
        }
    }
    public bool HasAutoDetectMessage => !string.IsNullOrWhiteSpace(_autoDetectMessage);

    public ObservableCollection<string> AvailableDepartments { get; } =
    [
        "Quality Assurance (QA)",
        "Quality Control (QC)",
        "Production",
        "Research & Development (R&D)",
        "Regulatory & Compliance",
        "Warehouse & Logistics",
        "IT & Compliance",
        "Administration & Management"
    ];

    private string _serverAddress = LoadSavedServerAddress();
    public string ServerAddress
    {
        get => _serverAddress;
        set => SetProperty(ref _serverAddress, value);
    }

    private int _serverPort = LoadSavedServerPort();
    public int ServerPort
    {
        get => _serverPort;
        set => SetProperty(ref _serverPort, value);
    }

    private string _username = LoadSavedUsername();
    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    private string _password = string.Empty;
    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    private bool _rememberMe = true;
    public bool RememberMe
    {
        get => _rememberMe;
        set => SetProperty(ref _rememberMe, value);
    }

    // Sign Up Fields
    private bool _isSignUpMode;
    public bool IsSignUpMode
    {
        get => _isSignUpMode;
        set => SetProperty(ref _isSignUpMode, value);
    }

    private string _signUpFullName = string.Empty;
    public string SignUpFullName
    {
        get => _signUpFullName;
        set => SetProperty(ref _signUpFullName, value);
    }

    private string _signUpEmail = string.Empty;
    public string SignUpEmail
    {
        get => _signUpEmail;
        set => SetProperty(ref _signUpEmail, value);
    }

    private string _signUpDepartment = "Quality Control (QC)";
    public string SignUpDepartment
    {
        get => _signUpDepartment;
        set => SetProperty(ref _signUpDepartment, value);
    }

    private string _signUpUsername = string.Empty;
    public string SignUpUsername
    {
        get => _signUpUsername;
        set => SetProperty(ref _signUpUsername, value);
    }

    private string _signUpPassword = string.Empty;
    public string SignUpPassword
    {
        get => _signUpPassword;
        set => SetProperty(ref _signUpPassword, value);
    }

    private string? _successMessage;
    public string? SuccessMessage { get => _successMessage; set => SetProperty(ref _successMessage, value); }

    private string _updateNoticeMessage = string.Empty;
    public string UpdateNoticeMessage
    {
        get => _updateNoticeMessage;
        set
        {
            if (SetProperty(ref _updateNoticeMessage, value))
                OnPropertyChanged(nameof(HasUpdateNotice));
        }
    }
    public bool HasUpdateNotice => !string.IsNullOrWhiteSpace(_updateNoticeMessage);

    public ICommand LoginCommand { get; }
    public ICommand SignUpCommand { get; }
    public ICommand ToggleModeCommand { get; }
    public ICommand AutoDetectServerCommand { get; }

    public LoginViewModel(ConnectionService connection, AppConfig config, Action<LoginResponse> onLoginSuccess)
    {
        _connection = connection;
        _onLoginSuccess = onLoginSuccess;

        // If no registry address was found, use config if available
        if (string.IsNullOrWhiteSpace(_serverAddress) || _serverAddress == "127.0.0.1")
        {
            if (!string.IsNullOrWhiteSpace(config.Client?.ServerAddress))
                ServerAddress = config.Client.ServerAddress;
        }

        if (_serverPort <= 0 && config.Client?.ServerPort > 0)
            ServerPort = config.Client.ServerPort;

        LoginCommand = new AsyncRelayCommand(ExecuteLoginAsync);
        SignUpCommand = new AsyncRelayCommand(ExecuteSignUpAsync);
        AutoDetectServerCommand = new AsyncRelayCommand(_ => ExecuteAutoDetectServerAsync(isManual: true));
        ToggleModeCommand = new RelayCommand(_ =>
        {
            IsSignUpMode = !IsSignUpMode;
            ErrorMessage = null;
            SuccessMessage = null;
        });

        // Only auto-probe if address is default loopback
        if (ServerAddress == "127.0.0.1")
        {
            _ = Task.Run(() => ExecuteAutoDetectServerAsync(isManual: false));
        }
    }

    private async Task ExecuteAutoDetectServerAsync(bool isManual = false)
    {
        AutoDetectMessage = "\uD83D\uDD0D Scanning network for PharmaDocShare server...";
        try
        {
            var servers = await NetworkDiscoveryService.AutoDetectServersAsync(ServerPort);
            if (servers.Count > 0)
            {
                var s = servers[0];
                ServerAddress = s.BestIp;
                ServerPort = s.Port;
                AutoDetectMessage = $"✅ Server auto-detected: {s.ServerName} ({s.BestIp}:{s.Port})";
            }
            else
            {
                AutoDetectMessage = isManual ? "⚠️ Server not detected via broadcast. You can enter the server IP manually." : string.Empty;
            }
        }
        catch
        {
            AutoDetectMessage = string.Empty;
        }
    }

    private async Task ExecuteLoginAsync(object? parameter)
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (string.IsNullOrWhiteSpace(ServerAddress))
        {
            ErrorMessage = "Please enter the server address (LAN, Tailscale, or Radmin VPN IP).";
            return;
        }

        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Please enter both username and password.";
            return;
        }

        IsLoading = true;
        try
        {
            var result = await _connection.ConnectAndLoginAsync(ServerAddress.Trim(), ServerPort, Username.Trim(), Password);
            if (_connection.HasUpdateAvailable)
            {
                UpdateNoticeMessage = $"New version available (Server v{_connection.ServerVersion} • Your PC v{ConnectionService.GetClientVersion()}) — Please install the latest update.";
            }
            if (result.Success)
            {
                SaveLastUsername(Username.Trim());
                SaveLastServerAddress(ServerAddress.Trim(), ServerPort);
                RunOnUI(() => _onLoginSuccess(result));
            }
            else
            {
                ErrorMessage = result.ErrorMessage ?? "Login failed. Check server address and credentials.";
                bool isCapsLock = Console.CapsLock;
                string capsDetail = isCapsLock ? "\n\n\u26A0\uFE0F NOTE: Caps Lock is currently ON on your keyboard. Passwords are case-sensitive." : "";

                ModernMessageBox.Show(
                    $"{ErrorMessage}{capsDetail}",
                    "Login Failed",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Connection error: {ex.Message}";
            ModernMessageBox.Show(
                $"Could not connect to PharmaDocShare server:\n\n{ex.Message}\n\nPlease verify that the server is running and the IP address is correct.",
                "Server Connection Error",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static string LoadSavedServerAddress()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\PharmaDocShare");
            var addr = key?.GetValue("LastServerAddress")?.ToString();
            return !string.IsNullOrWhiteSpace(addr) ? addr : "127.0.0.1";
        }
        catch { return "127.0.0.1"; }
    }

    private static int LoadSavedServerPort()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\PharmaDocShare");
            if (int.TryParse(key?.GetValue("LastServerPort")?.ToString(), out var p) && p > 0)
                return p;
        }
        catch { }
        return 9845;
    }

    private static void SaveLastServerAddress(string address, int port)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\PharmaDocShare");
            key?.SetValue("LastServerAddress", address);
            key?.SetValue("LastServerPort", port.ToString());
        }
        catch { }
    }

    private static string LoadSavedUsername()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\PharmaDocShare");
            return key?.GetValue("LastUsername")?.ToString() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void SaveLastUsername(string username)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\PharmaDocShare");
            key?.SetValue("LastUsername", username);
        }
        catch { }
    }

    private async Task ExecuteSignUpAsync(object? parameter)
    {
        ErrorMessage = null;
        SuccessMessage = null;

        if (string.IsNullOrWhiteSpace(ServerAddress))
        {
            ErrorMessage = "Please enter the server address (LAN, Tailscale, or Radmin VPN IP).";
            return;
        }

        if (string.IsNullOrWhiteSpace(SignUpFullName) || string.IsNullOrWhiteSpace(SignUpUsername) || string.IsNullOrWhiteSpace(SignUpPassword))
        {
            ErrorMessage = "Full Name, Username, and Password are required.";
            return;
        }

        if (SignUpPassword.Length < 6)
        {
            ErrorMessage = "Password must be at least 6 characters long.";
            return;
        }

        if (string.IsNullOrWhiteSpace(SignUpDepartment))
        {
            ErrorMessage = "Please select a department.";
            return;
        }

        IsLoading = true;
        try
        {
            var req = new UserSignUpRequest
            {
                FullName = SignUpFullName.Trim(),
                Email = SignUpEmail.Trim(),
                Department = SignUpDepartment.Trim(),
                Username = SignUpUsername.Trim(),
                Password = SignUpPassword
            };

            var note = await _connection.SignUpAsync(ServerAddress.Trim(), ServerPort, req);

            SaveLastServerAddress(ServerAddress.Trim(), ServerPort);
            SaveLastUsername(SignUpUsername.Trim());
            Username = SignUpUsername.Trim();
            IsSignUpMode = false;
            SuccessMessage = note.Message ?? "Account created! Pending administrator approval.";
        }
        catch (Exception ex)
        {
            string msg = ex.Message;
            if (msg.StartsWith("Registration", StringComparison.OrdinalIgnoreCase))
                ErrorMessage = msg;
            else
                ErrorMessage = $"Registration failed: {msg}";
        }
        finally
        {
            IsLoading = false;
        }
    }
}
