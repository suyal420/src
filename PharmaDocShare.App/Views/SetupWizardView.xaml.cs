using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Services;
using PharmaDocShare.Server;
using PharmaDocShare.Views;
using Serilog;

namespace PharmaDocShare.Views;

/// <summary>
/// First-run setup wizard that configures storage paths, creates the database,
/// seeds the Super Admin account, and generates a self-signed TLS certificate.
/// Supports two distinct flows:
///   Server Mode: Step 1 → Step 2 (Storage Config) → Step 3 (Admin Account) → Step 4 (Install)
///   Client Mode: Step 1 → Step 2 (Server Connection + Cache) → Step 4 (Install) [skips Step 3]
/// </summary>
public partial class SetupWizardView : UserControl
{
    private int _currentStep = 1;
    private bool _isServerMode = true;

    // Server mode has 4 steps; Client mode has 3 steps (skips Admin Account)
    private int TotalSteps => _isServerMode ? 4 : 3;

    /// <summary>
    /// Raised when setup completes and the main window should switch to normal mode.
    /// </summary>
    public event Action? SetupCompleted;

    public SetupWizardView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // Populate defaults from config
        if (string.IsNullOrWhiteSpace(App.Config.Server.DatabasePath) || !File.Exists(App.Config.Server.DatabasePath))
        {
            if (File.Exists(@"E:\TEST FILE SHARE\DATABASE\pharma.db"))
            {
                App.Config.Server.DatabasePath = @"E:\TEST FILE SHARE\DATABASE\pharma.db";
                App.Config.Server.StoragePath = @"E:\TEST FILE SHARE\DOCUMENT FOLDER";
                App.Config.Server.BackupPath = @"E:\TEST FILE SHARE\DOCUMENT BACKUP FOLDER";
            }
        }

        TxtDatabasePath.Text = App.Config.Server.DatabasePath;
        TxtStoragePath.Text = App.Config.Server.StoragePath;
        TxtBackupPath.Text = App.Config.Server.BackupPath;
        TxtServerPort.Text = App.Config.Server.Port.ToString();

        // Client defaults
        TxtClientServerIp.Text = App.Config.Client?.ServerAddress ?? "127.0.0.1";
        TxtClientServerPort.Text = (App.Config.Client?.ServerPort ?? 9845).ToString();
        TxtClientCachePath.Text = App.Config.Client?.CachePath
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare", "Cache");

        try
        {
            var net = NetworkInfoService.GetServerNetworkInfo(App.Config.Server.Port);
            TxtSetupLanIp.Text = net.LocalConnectionUrl;
            TxtSetupTailscaleIp.Text = net.HasTailscale ? net.TailscaleConnectionUrl : "Not Detected (Install Tailscale for remote access)";
            TxtSetupRadminIp.Text = net.HasRadminVpn ? net.RadminConnectionUrl : "Not Installed (Windows LAN only)";
        }
        catch { }

        UpdateStepUI();
    }

    // ── Navigation ──────────────────────────────────────────────

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        // On step 1, read the mode selection before validating/advancing
        if (_currentStep == 1)
        {
            _isServerMode = RbServer.IsChecked == true;
        }

        if (!ValidateCurrentStep()) return;

        if (_currentStep < TotalSteps)
        {
            _currentStep++;
            // Client mode: after step 2 (client config), jump straight to install (visual step 4)
            UpdateStepUI();
        }
    }

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        if (_currentStep > 1)
        {
            _currentStep--;
            UpdateStepUI();
        }
    }

    private void BtnFinish_Click(object sender, RoutedEventArgs e)
    {
        SetupCompleted?.Invoke();
    }

    // ── Step UI Management ──────────────────────────────────────

    /// <summary>
    /// Maps logical step number to the visible UI panel for each mode.
    /// Server: 1=Welcome, 2=ServerPaths, 3=Admin, 4=Install
    /// Client: 1=Welcome, 2=ClientPaths, 3=Install
    /// </summary>
    private void UpdateStepUI()
    {
        // Hide everything first
        WelcomeStep.Visibility = Visibility.Collapsed;
        PathsStep.Visibility = Visibility.Collapsed;
        ClientPathsStep.Visibility = Visibility.Collapsed;
        AdminStep.Visibility = Visibility.Collapsed;
        InstallStep.Visibility = Visibility.Collapsed;

        if (_isServerMode)
        {
            // Server flow: 1→Welcome, 2→ServerPaths, 3→Admin, 4→Install
            switch (_currentStep)
            {
                case 1: WelcomeStep.Visibility = Visibility.Visible; break;
                case 2: PathsStep.Visibility = Visibility.Visible; break;
                case 3: AdminStep.Visibility = Visibility.Visible; break;
                case 4: InstallStep.Visibility = Visibility.Visible; break;
            }

            // Step sidebar labels for Server mode
            Step2Label.Text = "Storage Paths";
            Step3Indicator.Visibility = Visibility.Visible;
        }
        else
        {
            // Client flow: 1→Welcome, 2→ClientPaths, 3→Install (no admin step)
            switch (_currentStep)
            {
                case 1: WelcomeStep.Visibility = Visibility.Visible; break;
                case 2: ClientPathsStep.Visibility = Visibility.Visible; break;
                case 3: InstallStep.Visibility = Visibility.Visible; break;
            }

            // Step sidebar labels for Client mode
            Step2Label.Text = "Server Connection";
            Step3Indicator.Visibility = Visibility.Collapsed;
        }

        // Show/hide nav buttons
        BtnBack.Visibility = _currentStep > 1 ? Visibility.Visible : Visibility.Collapsed;
        BtnNext.Visibility = _currentStep < TotalSteps ? Visibility.Visible : Visibility.Collapsed;

        // Update step indicators
        UpdateIndicator(Step2Circle, Step2Num, Step2Label, 2);
        if (_isServerMode)
        {
            UpdateIndicator(Step3Circle, Step3Num, Step3Label, 3);
        }

        // For step 4 indicator, map it differently for client mode
        int installIndicatorStep = _isServerMode ? 4 : 3;
        UpdateIndicator(Step4Circle, Step4Num, Step4Label, installIndicatorStep);

        // Step 1 indicator
        Step1Indicator.Background = _currentStep == 1
            ? new SolidColorBrush(Color.FromArgb(30, 0, 120, 212))
            : Brushes.Transparent;

        // Populate summary on install step
        bool isInstallStep = (_isServerMode && _currentStep == 4) || (!_isServerMode && _currentStep == 3);
        if (isInstallStep) PopulateSummary();
    }

    private void UpdateIndicator(Border circle, TextBlock num, TextBlock label, int step)
    {
        if (_currentStep == step)
        {
            circle.Background = (Brush)FindResource("PrimaryBrush");
            num.Foreground = Brushes.White;
            label.Foreground = (Brush)FindResource("TextWhiteBrush");
            label.FontWeight = FontWeights.SemiBold;
        }
        else if (_currentStep > step)
        {
            circle.Background = (Brush)FindResource("SuccessBrush");
            num.Text = "✓";
            num.Foreground = Brushes.White;
            label.Foreground = (Brush)FindResource("SidebarTextBrush");
            label.FontWeight = FontWeights.Normal;
        }
        else
        {
            circle.Background = (Brush)FindResource("SidebarHoverBrush");
            num.Text = step.ToString();
            num.Foreground = (Brush)FindResource("SidebarTextBrush");
            label.Foreground = (Brush)FindResource("SidebarTextBrush");
            label.FontWeight = FontWeights.Normal;
        }
    }

    // ── Validation ──────────────────────────────────────────────

    private bool ValidateCurrentStep()
    {
        if (_currentStep == 2 && _isServerMode)
        {
            // Server storage path validation
            if (string.IsNullOrWhiteSpace(TxtDatabasePath.Text))
            {
                ShowError("Please provide a database file path.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(TxtStoragePath.Text))
            {
                ShowError("Please provide a document storage path.");
                return false;
            }
            if (string.IsNullOrWhiteSpace(TxtBackupPath.Text))
            {
                ShowError("Please provide a backup path.");
                return false;
            }
            if (!int.TryParse(TxtServerPort.Text, out int port) || port < 1 || port > 65535)
            {
                ShowError("Please enter a valid port number (1-65535).");
                return false;
            }
            return true;
        }

        if (_currentStep == 2 && !_isServerMode)
        {
            // Client connection validation
            if (string.IsNullOrWhiteSpace(TxtClientServerIp.Text))
            {
                ShowError("Please provide the server IP address or hostname.");
                return false;
            }
            if (!int.TryParse(TxtClientServerPort.Text, out int cport) || cport < 1 || cport > 65535)
            {
                ShowError("Please enter a valid server port number (1-65535).");
                return false;
            }
            if (string.IsNullOrWhiteSpace(TxtClientCachePath.Text))
            {
                ShowError("Please provide a local cache folder path.");
                return false;
            }
            return true;
        }

        if (_currentStep == 3 && _isServerMode)
        {
            // Admin account validation (only for server mode)
            string pw = TxtAdminPassword.Password;
            string cpw = TxtConfirmPassword.Password;

            if (string.IsNullOrWhiteSpace(TxtAdminUsername.Text) || TxtAdminUsername.Text.Length < 3)
            {
                PasswordErrorText.Text = "Username must be at least 3 characters.";
                return false;
            }
            if (pw.Length < 8)
            {
                PasswordErrorText.Text = "Password must be at least 8 characters.";
                return false;
            }
            if (!pw.Any(char.IsUpper))
            {
                PasswordErrorText.Text = "Password must contain at least one uppercase letter.";
                return false;
            }
            if (!pw.Any(c => !char.IsLetterOrDigit(c)))
            {
                PasswordErrorText.Text = "Password must contain at least one special character.";
                return false;
            }
            if (pw != cpw)
            {
                PasswordErrorText.Text = "Passwords do not match.";
                return false;
            }
            PasswordErrorText.Text = "";
            return true;
        }

        return true;
    }

    private void ShowError(string message)
    {
        ModernMessageBox.Show(Window.GetWindow(this), message, "Validation Error", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ── Browse Buttons ──────────────────────────────────────────

    private void BtnBrowseDatabase_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Choose Database File Location",
            FileName = "pharma.db",
            DefaultExt = ".db",
            Filter = "SQLite Database (*.db)|*.db|All Files (*.*)|*.*",
            OverwritePrompt = false
        };
        if (!string.IsNullOrWhiteSpace(TxtDatabasePath.Text))
        {
            var dir = Path.GetDirectoryName(TxtDatabasePath.Text);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                dlg.InitialDirectory = dir;
        }
        if (dlg.ShowDialog() == true)
            TxtDatabasePath.Text = dlg.FileName;
    }

    private void BtnBrowseStorage_Click(object sender, RoutedEventArgs e)
    {
        BrowseFolder("Choose Document Storage Folder", TxtStoragePath);
    }

    private void BtnBrowseBackup_Click(object sender, RoutedEventArgs e)
    {
        BrowseFolder("Choose Backup Folder", TxtBackupPath);
    }

    private void BtnBrowseClientCache_Click(object sender, RoutedEventArgs e)
    {
        BrowseFolder("Choose Local Cache Folder", TxtClientCachePath);
    }

    private async void BtnAutoDetectServer_Click(object sender, RoutedEventArgs e)
    {
        BtnAutoDetectServer.IsEnabled = false;
        TxtClientDetectStatus.Text = "\uD83D\uDD0D Searching network for DocShare server...";

        try
        {
            int port = 9845;
            int.TryParse(TxtClientServerPort.Text, out port);

            var servers = await NetworkDiscoveryService.AutoDetectServersAsync(port);
            if (servers.Count > 0)
            {
                var s = servers[0];
                TxtClientServerIp.Text = s.BestIp;
                TxtClientServerPort.Text = s.Port.ToString();
                TxtClientDetectStatus.Text = $"✅ Auto-detected server: {s.ServerName} ({s.BestIp}:{s.Port})";
            }
            else
            {
                TxtClientDetectStatus.Text = "⚠️ No server automatically responded. You can enter the server IP manually.";
            }
        }
        catch (Exception ex)
        {
            TxtClientDetectStatus.Text = $"Error searching network: {ex.Message}";
        }
        finally
        {
            BtnAutoDetectServer.IsEnabled = true;
        }
    }

    private static void BrowseFolder(string description, TextBox target)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = description,
            Multiselect = false
        };
        if (!string.IsNullOrWhiteSpace(target.Text) && Directory.Exists(target.Text))
            dlg.InitialDirectory = target.Text;

        if (dlg.ShowDialog() == true)
            target.Text = dlg.FolderName;
    }

    // ── Industry Selection ─────────────────────────────────────

    private void CmbIndustrySetup_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TxtIndustrySetupPreview == null) return;
        if (CmbIndustrySetup?.SelectedItem is ComboBoxItem item && item.Tag != null)
        {
            string tag = item.Tag.ToString() ?? "Pharma";
            if (tag.Equals("Blank", StringComparison.OrdinalIgnoreCase))
            {
                TxtIndustrySetupPreview.Text = "✨ Blank Vault / Clean Slate: No automatic folders will be created. The workspace will remain completely clean so the Admin can manually create custom folders as needed.";
            }
            else
            {
                var folders = ServerApp.GetIndustryFolderCatalog(tag);
                TxtIndustrySetupPreview.Text = "Folders to create: " + string.Join(", ", folders);
            }
        }
    }

    // ── Summary ─────────────────────────────────────────────────

    private void PopulateSummary()
    {
        SumMode.Text = _isServerMode ? "\uD83D\uDDA5\uFE0F Server Mode" : "\uD83D\uDCBB Client Mode";

        if (_isServerMode)
        {
            // Show server rows, hide client rows
            RowServerDb.Visibility = Visibility.Visible;
            RowServerStorage.Visibility = Visibility.Visible;
            RowServerBackup.Visibility = Visibility.Visible;
            RowServerPort.Visibility = Visibility.Visible;
            RowServerIndustry.Visibility = Visibility.Visible;
            RowServerAdmin.Visibility = Visibility.Visible;
            RowClientServer.Visibility = Visibility.Collapsed;
            RowClientCache.Visibility = Visibility.Collapsed;

            SumDatabase.Text = TxtDatabasePath.Text;
            SumStorage.Text = TxtStoragePath.Text;
            SumBackup.Text = TxtBackupPath.Text;
            SumPort.Text = TxtServerPort.Text;
            string indDisplay = (CmbIndustrySetup?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Pharma";
            SumIndustry.Text = indDisplay;
            SumAdmin.Text = TxtAdminUsername.Text;
        }
        else
        {
            // Hide server rows, show client rows
            RowServerDb.Visibility = Visibility.Collapsed;
            RowServerStorage.Visibility = Visibility.Collapsed;
            RowServerBackup.Visibility = Visibility.Collapsed;
            RowServerPort.Visibility = Visibility.Collapsed;
            RowServerIndustry.Visibility = Visibility.Collapsed;
            RowServerAdmin.Visibility = Visibility.Collapsed;
            RowClientServer.Visibility = Visibility.Visible;
            RowClientCache.Visibility = Visibility.Visible;

            SumClientServer.Text = $"{TxtClientServerIp.Text}:{TxtClientServerPort.Text}";
            SumClientCache.Text = TxtClientCachePath.Text;
        }
    }

    // ── Installation ────────────────────────────────────────────

    private async void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        BtnInstall.IsEnabled = false;
        BtnBack.IsEnabled = false;
        BtnNext.Visibility = Visibility.Collapsed;
        SummaryCard.Visibility = Visibility.Collapsed;
        ProgressCard.Visibility = Visibility.Visible;

        try
        {
            if (_isServerMode)
            {
                await Task.Run(() => RunServerInstallation());
            }
            else
            {
                await Task.Run(() => RunClientInstallation());
            }

            // Show completion
            InstallSubtitle.Text = "Installation completed successfully!";
            ProgressTitle.Text = "Done!";
            CompletionCard.Visibility = Visibility.Visible;
            BtnInstall.Visibility = Visibility.Collapsed;
            BtnFinish.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Setup installation failed");
            AddProgressLine($"❌ Error: {ex.Message}", isError: true);
            BtnInstall.IsEnabled = true;
            BtnBack.IsEnabled = true;
        }
    }

    private void RunServerInstallation()
    {
        string dbPath = "";
        string storagePath = "";
        string backupPath = "";
        int port = 9845;
        string adminPassword = "";
        string selectedIndustry = "Pharma";

        // Gather values from UI thread
        Dispatcher.Invoke(() =>
        {
            dbPath = TxtDatabasePath.Text.Trim();
            storagePath = TxtStoragePath.Text.Trim();
            backupPath = TxtBackupPath.Text.Trim();
            int.TryParse(TxtServerPort.Text, out port);
            adminPassword = TxtAdminPassword.Password;
            if (CmbIndustrySetup?.SelectedItem is ComboBoxItem item && item.Tag != null)
            {
                selectedIndustry = item.Tag.ToString() ?? "Pharma";
            }
        });

        // Step 1: Create directories
        UpdateProgress(10, "Creating directories...");
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath) ?? storagePath);
        Directory.CreateDirectory(storagePath);
        Directory.CreateDirectory(backupPath);

        string certDir = Path.Combine(App.AppDataPath, "certs");
        Directory.CreateDirectory(certDir);
        Log.Information("Directories created: Storage={Storage}, Backup={Backup}", storagePath, backupPath);
        AddProgressLineThreadSafe("✅ Directories created");

        // Step 2: Create or upgrade database and seed data
        bool dbExisted = File.Exists(dbPath);
        UpdateProgress(30, dbExisted ? "Preserving and migrating existing database..." : "Creating database...");
        var dbManager = new DatabaseManager(dbPath);
        dbManager.Initialize(adminPassword);
        if (dbExisted && !string.IsNullOrWhiteSpace(adminPassword))
        {
            dbManager.UpdateSuperAdminPassword(adminPassword);
        }
        var fileRepo = new FileRepository(dbManager);
        fileRepo.SetAppSetting("SelectedIndustry", selectedIndustry);
        Log.Information("Database active at {DbPath} (Existing: {Existed}, Industry: {Industry})", dbPath, dbExisted, selectedIndustry);
        AddProgressLineThreadSafe(dbExisted
            ? "✅ Existing database verified: All users, files, and audit logs safely preserved!"
            : $"✅ Database created and seeded for {selectedIndustry}");

        // Step 3: Generate self-signed TLS certificate
        UpdateProgress(55, "Generating TLS certificate...");
        string certPath = Path.Combine(certDir, "server.pfx");
        string certPassword = GenerateSelfSignedCert(certPath);
        Log.Information("TLS certificate generated at {CertPath}", certPath);
        AddProgressLineThreadSafe("✅ TLS certificate generated");

        // Step 4: Save configuration
        UpdateProgress(80, "Saving configuration...");
        Dispatcher.Invoke(() =>
        {
            App.Config.AppMode = "Server";
            App.Config.IsConfigured = true;

            App.Config.Server.DatabasePath = dbPath;
            App.Config.Server.StoragePath = storagePath;
            App.Config.Server.BackupPath = backupPath;
            App.Config.Server.Port = port;
            App.Config.Server.CertificatePath = certPath;
            App.Config.Server.CertificatePassword = certPassword;

            App.Config.Security.CertificatePath = certPath;
            App.Config.Security.CertificatePassword = certPassword;

            App.Config.Client.ServerPort = port;

            App.SaveConfig();
        });
        Log.Information("Configuration saved");
        AddProgressLineThreadSafe("✅ Configuration saved");

        // Step 5: Create default sub-folders on disk
        UpdateProgress(90, "Creating workspace folder structure...");
        var defaultFolders = ServerApp.GetIndustryFolderCatalog(selectedIndustry);
        Directory.CreateDirectory(Path.Combine(storagePath, "Company Documents"));
        if (defaultFolders.Count > 0)
        {
            foreach (var folder in defaultFolders)
            {
                Directory.CreateDirectory(Path.Combine(storagePath, "Company Documents", folder));
            }
            AddProgressLineThreadSafe($"✅ Created {defaultFolders.Count} workspace folders for {selectedIndustry}");
        }
        else
        {
            AddProgressLineThreadSafe("⚪ Blank Vault: No automatic folders created. Admin can create workspaces manually.");
        }

        UpdateProgress(100, "Setup complete!");
        AddProgressLineThreadSafe("✅ Server installation finished successfully");
    }

    private void RunClientInstallation()
    {
        string serverIp = "";
        int serverPort = 9845;
        string cachePath = "";

        // Gather values from UI thread
        Dispatcher.Invoke(() =>
        {
            serverIp = TxtClientServerIp.Text.Trim();
            int.TryParse(TxtClientServerPort.Text, out serverPort);
            cachePath = TxtClientCachePath.Text.Trim();
        });

        // Step 1: Create local cache directory
        UpdateProgress(20, "Creating local cache directory...");
        Directory.CreateDirectory(cachePath);
        Log.Information("Client cache directory created at {CachePath}", cachePath);
        AddProgressLineThreadSafe("✅ Local cache directory created");

        // Step 2: Save client configuration
        UpdateProgress(60, "Saving client configuration...");
        Dispatcher.Invoke(() =>
        {
            App.Config.AppMode = "Client";
            App.Config.IsConfigured = true;

            App.Config.Client.ServerAddress = serverIp;
            App.Config.Client.ServerPort = serverPort;
            App.Config.Client.CachePath = cachePath;

            App.SaveConfig();
        });
        Log.Information("Client configuration saved: Server={Host}:{Port}", serverIp, serverPort);
        AddProgressLineThreadSafe("✅ Client configuration saved");

        // Step 3: Verify server reachability (best-effort, non-blocking)
        UpdateProgress(85, "Testing server connection...");
        try
        {
            using var tcpClient = new System.Net.Sockets.TcpClient();
            var connectResult = tcpClient.BeginConnect(serverIp, serverPort, null, null);
            bool connected = connectResult.AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(3));
            if (connected && tcpClient.Connected)
            {
                tcpClient.EndConnect(connectResult);
                AddProgressLineThreadSafe($"✅ Server at {serverIp}:{serverPort} is reachable");
            }
            else
            {
                AddProgressLineThreadSafe($"⚠️ Server at {serverIp}:{serverPort} not reachable right now (you can connect later)");
            }
        }
        catch
        {
            AddProgressLineThreadSafe($"⚠️ Could not verify server at {serverIp}:{serverPort} (you can connect later)");
        }

        UpdateProgress(100, "Setup complete!");
        AddProgressLineThreadSafe("✅ Client installation finished successfully");
    }

    // ── Helpers ──────────────────────────────────────────────────

    private void UpdateProgress(int value, string status)
    {
        Dispatcher.Invoke(() =>
        {
            InstallProgress.Value = value;
            ProgressTitle.Text = status;
        });
    }

    private void AddProgressLineThreadSafe(string text, bool isError = false)
    {
        Dispatcher.Invoke(() => AddProgressLine(text, isError));
    }

    private void AddProgressLine(string text, bool isError = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 13,
            Foreground = isError
                ? (Brush)FindResource("ErrorBrush")
                : (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        ProgressLog.Children.Add(tb);
    }

    private static string GenerateSelfSignedCert(string certPath)
    {
        string password = Guid.NewGuid().ToString("N")[..16];

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=PharmaDocShare Server, O=PharmaDocShare",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        // Add Subject Alternative Name for localhost
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddIpAddress(System.Net.IPAddress.Loopback);
        request.CertificateExtensions.Add(sanBuilder.Build());

        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                critical: true));

        var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddYears(5));

        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(certPath, pfxBytes);

        return password;
    }
}
