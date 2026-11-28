using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PharmaDocShare.Client.Services;
using PharmaDocShare.Client.ViewModels;
using PharmaDocShare.Client.Views;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Server;
using PharmaDocShare.Services;
using PharmaDocShare.Views;
using Serilog;

namespace PharmaDocShare;

public partial class MainWindow : Window
{
    private ServerApp? _serverApp;
    private ConnectionService? _connectionService;
    private CacheService? _cacheService;
    private FileWatcherService? _fileWatcherService;
    private SyncService? _syncService;
    private DispatcherTimer? _statusTimer;
    private TrayService? _trayService;
    private bool _isExplicitExit = false;
    private ServerDashboardView? _serverDashboardView;
    private FileExplorerView? _adminExplorerView;
    private FileExplorerViewModel? _adminExplorerVm;
    private DispatcherTimer? _updateCheckTimer;
    private string? _availableUpdateVersion;
    private string? _availableUpdateUrl;
    private string? _availableMsiDownloadUrl;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;

        _updateCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _updateCheckTimer.Tick += async (_, _) => await CheckForAppUpdatesAsync();
        _updateCheckTimer.Start();
        _ = CheckForAppUpdatesAsync();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    private const int SC_RESTORE = 0xF120;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(handle);
        source?.AddHook(WindowProc);
    }

    private IntPtr WindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        else if (msg == WM_SYSCOMMAND)
        {
            int cmd = wParam.ToInt32() & 0xFFF0;
            // When taskbar icon is clicked while minimized, OS sends SC_RESTORE.
            // Route through RestoreFromTray so our black-screen fix and focus logic run.
            if (cmd == SC_RESTORE && App.Config.IsConfigured &&
                !string.Equals(App.Config.AppMode, "Setup", StringComparison.OrdinalIgnoreCase))
            {
                RestoreFromTray();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private static void WmGetMinMaxInfo(IntPtr hwnd, IntPtr lParam)
    {
        var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMonitor != IntPtr.Zero)
        {
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
            if (GetMonitorInfo(hMonitor, ref mi))
            {
                mmi.ptMaxPosition.x = Math.Abs(mi.rcWork.Left - mi.rcMonitor.Left);
                mmi.ptMaxPosition.y = Math.Abs(mi.rcWork.Top - mi.rcMonitor.Top);
                mmi.ptMaxSize.x = Math.Abs(mi.rcWork.Right - mi.rcWork.Left);
                mmi.ptMaxSize.y = Math.Abs(mi.rcWork.Bottom - mi.rcWork.Top);
            }
        }
        Marshal.StructureToPtr(mmi, lParam, true);
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        AdjustWindowToScreen();
        InitializeAppVersion();
        InitializeCurrentMode();
        StartStatusMonitoring();
        InitializeTrayService();

        string[] args = Environment.GetCommandLineArgs();
        if (args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase)))
        {
            // Delay hiding to tray so WPF fully renders content first.
            // Without this delay, restoring from tray shows a black window on Windows 10/Server 2022.
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                HideWindowToTray(isSilent: true);
                Log.Information("Application launched silently in background tray mode on Windows startup.");
            }));
        }
    }

    private void AdjustWindowToScreen()
    {
        try
        {
            var workArea = SystemParameters.WorkArea;
            // On standard laptops (e.g. 1366x768) or with Windows display scaling active:
            if (workArea.Width <= 1400 || workArea.Height <= 850)
            {
                // Fit cleanly within WorkArea without triggering WindowState=Maximized DWM black-screen glitch
                Left = workArea.Left;
                Top = workArea.Top;
                Width = workArea.Width;
                Height = workArea.Height;
            }
            else
            {
                Width = Math.Min(1240, workArea.Width * 0.88);
                Height = Math.Min(800, workArea.Height * 0.88);
                Left = (workArea.Width - Width) / 2 + workArea.Left;
                Top = (workArea.Height - Height) / 2 + workArea.Top;
            }
            MinWidth = Math.Min(800, workArea.Width * 0.7);
            MinHeight = Math.Min(500, workArea.Height * 0.7);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed auto-adjusting window size to screen");
        }
    }

    private void InitializeTrayService()
    {
        try
        {
            _trayService = new TrayService(
                this,
                onRestore: RestoreFromTray,
                onExit: ExitApplicationExplicitly,
                statusProvider: GetCurrentStatusText);
            _trayService.Initialize();

            // Connect Windows Notification Area alert delegate
            FileExplorerViewModel.WindowsNotificationHandler = (title, message) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _trayService?.ShowBalloon(title, message);
                });
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not initialize tray icon");
        }
    }

    private string GetCurrentStatusText()
    {
        if (_serverApp != null)
        {
            return $"\uD83D\uDFE2 Server Engine: Online (Port {App.Config.Server.Port})";
        }
        if (_connectionService != null && _connectionService.IsConnected)
        {
            return $"\uD83D\uDFE2 Connected with Admin ({_connectionService.ServerAddress}:{_connectionService.ServerPort})";
        }
        return "\uD83D\uDFE1 DocShare: Standby";
    }

    public void RestoreFromTray()
    {
        Dispatcher.Invoke(() =>
        {
            // Ensure window is visible and not minimized before activating
            if (!IsVisible)
                Show();
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;

            // Force redraw to prevent black-screen on Windows 10 / Server 2022 DWM glitch
            InvalidateVisual();

            Activate();
            Focus();

            // Bring to foreground via Win32 (WPF Activate() can be blocked by OS focus rules)
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
                SetForegroundWindow(hwnd);
        });
    }

    public void HideWindowToTray(bool isSilent = false)
    {
        Dispatcher.Invoke(() =>
        {
            Hide();
            ShowInTaskbar = false;

            if (!isSilent)
            {
                if (string.Equals(App.Config.AppMode, "Server", StringComparison.OrdinalIgnoreCase) || _serverApp != null)
                {
                    _trayService?.ShowBalloon(
                        "DocShare Server Active",
                        "Server is running in background. Client users can connect and work uninterrupted.");
                }
                else
                {
                    _trayService?.ShowBalloon(
                        "DocShare Running in Background",
                        "DocShare is minimized to system tray. Double-click tray icon to restore.");
                }
            }
        });
    }

    private void ExitApplicationExplicitly()
    {
        Dispatcher.Invoke(() =>
        {
            if (string.Equals(App.Config.AppMode, "Server", StringComparison.OrdinalIgnoreCase) || _serverApp != null)
            {
                var result = ModernMessageBox.Show(
                    this,
                    "Are you sure you want to stop the DocShare Server?\n\nStopping the server will disconnect all active client workstations from the document vault.",
                    "Confirm Server Shutdown",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (result != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            else
            {
                var result = ModernMessageBox.Show(
                    this,
                    "Are you sure you want to exit DocShare?",
                    "Confirm Exit",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            _isExplicitExit = true;
            Close();
        });
    }

    private void InitializeAppVersion()
    {
        // App version is displayed directly in active view status bars
    }

    private void InitializeCurrentMode()
    {
        if (!App.Config.IsConfigured || string.Equals(App.Config.AppMode, "Setup", StringComparison.OrdinalIgnoreCase))
        {
            StartSetupMode();
            return;
        }

        string mode = App.Config.AppMode;
        if (string.Equals(mode, "Server", StringComparison.OrdinalIgnoreCase))
        {
            StartServerMode();
        }
        else
        {
            StartClientMode();
        }
    }

    private void StartSetupMode()
    {
        ModeBadgeText.Text = "SETUP WIZARD";
        UpdateStatusSignal(false, "Setup Wizard Active (Mode Not Configured)");

        var wizard = new SetupWizardView();
        wizard.SetupCompleted += () =>
        {
            InitializeCurrentMode();
        };

        MainContentArea.Content = wizard;
        Log.Information("Started MainWindow in Setup Wizard Mode");
    }

    private void EnsureAdminLoopbackInitialized()
    {
        if (_adminExplorerVm != null && _adminExplorerView != null) return;

        try
        {
            string cachePath = !string.IsNullOrWhiteSpace(App.Config.Client?.CachePath)
                ? App.Config.Client.CachePath
                : Path.Combine(App.AppDataPath, "Cache");

            _connectionService ??= new ConnectionService();
            _cacheService ??= new CacheService(cachePath);
            _fileWatcherService ??= new FileWatcherService(500);
            _syncService ??= new SyncService(_connectionService, _cacheService, _fileWatcherService);

            _adminExplorerVm = new FileExplorerViewModel(_connectionService, _syncService, () =>
            {
                SwitchToServerDashboard();
            });
            _adminExplorerVm.OpenServerDashboardHandler = SwitchToServerDashboard;
            _adminExplorerView = new FileExplorerView { DataContext = _adminExplorerVm };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to initialize Admin FileExplorer loopback controls");
        }
    }

    private void StartServerMode()
    {
        ModeBadgeText.Text = "SERVER MODE";
        ServerNavTabs.Visibility = Visibility.Visible;

        try
        {
            _serverApp ??= new ServerApp(App.Config);
            _serverApp.Start();

            _serverDashboardView = new ServerDashboardView(_serverApp);
            _serverDashboardView.OpenDocumentVaultHandler = SwitchToDocumentVault;

            // Display Server Dashboard as primary view
            MainContentArea.Content = _serverDashboardView;
            BtnTabServerDashboard.IsChecked = true;
            BtnTabDocVault.IsChecked = false;

            UpdateStatusSignal(true, $"Server Engine: Online (Port {App.Config.Server.Port}) • Ready for Clients");
            Log.Information("Started MainWindow in Server Mode");

            // Safely prepare Admin loopback in background without blocking server dashboard
            _ = Task.Run(async () =>
            {
                try
                {
                    await Dispatcher.InvokeAsync(EnsureAdminLoopbackInitialized);
                    await Task.Delay(400); // brief wait for local socket listener
                    if (_connectionService != null)
                    {
                        int port = App.Config.Server.Port;
                        var loginRes = await _connectionService.ConnectAndLoginAsync("127.0.0.1", port, "admin", "__LOCAL_ADMIN_LOOPBACK__");
                        if (loginRes.Success && _adminExplorerVm != null)
                        {
                            await _adminExplorerVm.InitializeAsync();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Background admin loopback login deferred");
                }
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start Server engine");
            UpdateStatusSignal(false, $"Server Error: {ex.Message}");
            ModernMessageBox.Show(this, $"Server start failure: {ex.Message}", "Server Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public void SwitchToDocumentVault()
    {
        Dispatcher.Invoke(async () =>
        {
            BtnTabDocVault.IsChecked = true;
            BtnTabServerDashboard.IsChecked = false;

            EnsureAdminLoopbackInitialized();

            if (_adminExplorerView != null)
            {
                MainContentArea.Content = _adminExplorerView;
                if (_adminExplorerVm != null)
                {
                    if (_connectionService != null && !_connectionService.IsConnected)
                    {
                        int port = App.Config.Server.Port;
                        var res = await _connectionService.ConnectAndLoginAsync("127.0.0.1", port, "admin", "__LOCAL_ADMIN_LOOPBACK__");
                        if (res.Success)
                        {
                            await _adminExplorerVm.InitializeAsync();
                        }
                    }
                    else if (_connectionService != null && _connectionService.IsConnected)
                    {
                        await _adminExplorerVm.InitializeAsync();
                    }
                }
            }
            else if (_serverDashboardView != null)
            {
                MainContentArea.Content = _serverDashboardView;
            }
        });
    }

    public void SwitchToServerDashboard()
    {
        Dispatcher.Invoke(() =>
        {
            BtnTabServerDashboard.IsChecked = true;
            BtnTabDocVault.IsChecked = false;

            if (_serverDashboardView != null)
            {
                MainContentArea.Content = _serverDashboardView;
            }
        });
    }

    private void BtnTabDocVault_Click(object sender, RoutedEventArgs e)
    {
        SwitchToDocumentVault();
    }

    private void BtnTabServerDashboard_Click(object sender, RoutedEventArgs e)
    {
        SwitchToServerDashboard();
    }

    private void StartClientMode()
    {
        ModeBadgeText.Text = "CLIENT MODE";

        _connectionService = new ConnectionService();
        _connectionService.ConnectionStatusChanged += OnConnectionStatusChanged;

        _cacheService = new CacheService(App.Config.Client.CachePath);
        _fileWatcherService = new FileWatcherService(App.Config.Client.FileSaveDebounceMs);
        _syncService = new SyncService(_connectionService, _cacheService, _fileWatcherService);

        ShowLoginView();
        _ = ProbeServerConnectionAsync();
        Log.Information("Started MainWindow in Client Mode");
    }

    private void OnConnectionStatusChanged(bool isConnected)
    {
        Dispatcher.Invoke(() =>
        {
            string host = App.Config.Client?.ServerAddress ?? "127.0.0.1";
            int port = App.Config.Client?.ServerPort ?? 9845;

            if (isConnected)
            {
                UpdateStatusSignal(true, $"Connect with Admin: Online ({host}:{port})");
            }
            else
            {
                UpdateStatusSignal(false, $"Connect with Admin: Offline ({host}:{port})");
            }
        });
    }

    private void StartStatusMonitoring()
    {
        _statusTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _statusTimer.Tick += async (_, _) =>
        {
            if (string.Equals(App.Config.AppMode, "Client", StringComparison.OrdinalIgnoreCase))
            {
                await ProbeServerConnectionAsync();
            }
        };
        _statusTimer.Start();
    }

    private async Task ProbeServerConnectionAsync()
    {
        if (_connectionService != null && _connectionService.IsConnected)
        {
            UpdateStatusSignal(true, $"Connect with Admin: Online ({_connectionService.ServerAddress}:{_connectionService.ServerPort})");
            return;
        }

        string host = App.Config.Client?.ServerAddress ?? "127.0.0.1";
        int port = App.Config.Client?.ServerPort ?? 9845;

        if (string.IsNullOrWhiteSpace(host) || port <= 0)
        {
            UpdateStatusSignal(false, "Connect with Admin: Standby (No server configured)");
            return;
        }

        // Test connectivity using a separate, lightweight TCP socket test — NEVER disturb active _connectionService!
        try
        {
            using var testClient = new TcpClient();
            using var cts = new CancellationTokenSource(5000);
            await testClient.ConnectAsync(host, port, cts.Token);
            UpdateStatusSignal(true, $"Connect with Admin: Server Reachable ({host}:{port})");
        }
        catch
        {
            UpdateStatusSignal(false, $"Connect with Admin: Offline ({host}:{port})");
        }
    }

    public void UpdateStatusSignal(bool isOnline, string message)
    {
        // Status signal is rendered within active view status bars
    }

    private void ShowLoginView()
    {
        if (_connectionService == null) return;

        var loginVm = new LoginViewModel(_connectionService, App.Config, OnLoginSuccess);
        MainContentArea.Content = new LoginView { DataContext = loginVm };
    }

    private async void OnLoginSuccess(LoginResponse response)
    {
        if (_connectionService == null || _syncService == null) return;

        var explorerVm = new FileExplorerViewModel(_connectionService, _syncService, ShowLoginView);
        var explorerView = new FileExplorerView { DataContext = explorerVm };

        MainContentArea.Content = explorerView;
        await explorerVm.InitializeAsync();

        if (response.MustChangePassword)
        {
            explorerVm.TriggerPasswordChangePrompt(true);
        }
    }

    // ── Footer Modals ──────────────────────────────────────────────

    private void BtnAbout_Click(object sender, RoutedEventArgs e)
    {
        ModalTitle.Text = "About DocShare";
        ModalIcon.Text = "ℹ️";
        ModalContentPanel.Children.Clear();

        AddModalHeading("DocShare™ Enterprise Vault");
        AddModalSubheading("High-Security Enterprise Network Document Vault & Collaboration Platform");

        AddModalCard("\uD83D\uDCE6 Application Build", new[]
        {
            "Version: 1.1.0 (Production Release)",
            "Target Framework: .NET 8.0 Windows Desktop (WPF)",
            "Architecture: 64-bit Secure Client-Server Architecture",
            "Manufacturer: DocShare Enterprise Systems"
        });

        AddModalCard("\uD83D\uDEE1\uFE0F Regulatory & GxP Compliance", new[]
        {
            "US FDA Electronic Records and Electronic Signatures compliant.",
            "EU GMP Annex 11 & cGMP: Complete tamper-evident audit trails and immutable logs.",
            "Data Integrity ALCOA+: Attributable, Legible, Contemporaneous, Original, and Accurate.",
            "Strict Non-Destructive Delete Policies: User client delete privileges restricted to SuperAdmin."
        });

        AddModalCard("\uD83D\uDD12 Vault Encryption & Security", new[]
        {
            "Data At-Rest: AES-256-GCM authenticated encryption with PBKDF2 derived keys.",
            "Data In-Transit: High-strength TLS 1.3 encrypted secure TCP channel.",
            "Integrity Checksums: SHA-256 per-file hash verification preventing silent data corruption."
        });

        FooterModalOverlay.Visibility = Visibility.Visible;
    }

    private void BtnFeatures_Click(object sender, RoutedEventArgs e)
    {
        ModalTitle.Text = "DocShare Features";
        ModalIcon.Text = "✨";
        ModalContentPanel.Children.Clear();

        AddModalHeading("Core Enterprise Capabilities");
        AddModalSubheading("Designed specifically for pharmaceutical research, manufacturing, and QA/QC operations");

        AddModalCard("\uD83C\uDFE2 Multi-Tier Department Vaults", new[]
        {
            "Dedicated departmental directories: QA, QC, Production, SOPs, BMRs, COAs, R&D, Logistics.",
            "Common Shared Repository: Global central folder accessible to all departments with full Read, Write & Share access.",
            "Department Shared Folders: Department-wide document collaboration without accidental cross-department leakages."
        });

        AddModalCard("\uD83D\uDC65 Dual-Level User Workspaces", new[]
        {
            "Personal Private Folders: Each user receives an isolated personal folder (FullName (username)) created automatically upon approval.",
            "Admin-Guarded Delete Restrictions: Client users possess Read, Write, and Share rights, but Delete rights are reserved exclusively for Administrators."
        });

        AddModalCard("\uD83D\uDEE1\uFE0F Admin Approval Workflow", new[]
        {
            "Mandatory Sign-Up Verification: New client account requests stay in pending state until verified and approved by an Administrator.",
            "Real-Time Admin Notification: Admins receive instant notification badges when new registration requests arrive."
        });

        AddModalCard("⚡ Massive Database Architecture (Big Data Ready)", new[]
        {
            "High-Throughput SQLite Engine: WAL (Write-Ahead Logging) mode, 1 GB memory mapping, and 256 MB LRU cache.",
            "100K+ File Virtualization: Smooth UI rendering and instant responsiveness even with hundreds of thousands of files.",
            "One-Click Database Optimization: Automated VACUUM, WAL checkpoint, and index maintenance from the server dashboard."
        });

        AddModalCard("\uD83D\uDCBE Non-Locking Live Database Backups", new[]
        {
            "Online SQLite VACUUM Snapshot: Instant backup creation without file-lock errors or server downtime.",
            "Complete Archive: Packages database snapshot and encrypted document files in high-compression ZIP format."
        });

        AddModalCard("\uD83D\uDD04 Silent Upgrades & Background Startup", new[]
        {
            "Silent Auto-Updater: Background update staging with seamless restart upgrade.",
            "One-Click Rollback Protection: Instantly restores prior version in case of update issues.",
            "Background Boot Mode: Launches minimized on Windows startup with desktop and start menu shortcuts."
        });

        FooterModalOverlay.Visibility = Visibility.Visible;
    }

    private void BtnTerms_Click(object sender, RoutedEventArgs e)
    {
        ModalTitle.Text = "End User License Agreement (EULA) — 100% Free Lifetime Software";
        ModalIcon.Text = "\uD83D\uDCDC";
        ModalContentPanel.Children.Clear();

        AddModalHeading("100% Free Universal Multi-Industry & Enterprise License");
        AddModalSubheading("Terms & Conditions governing the free, royalty-free usage of DocShare across all commercial, industrial, healthcare, and educational sectors.");

        AddModalCard("1. 100% Free Software License Grant", new[]
        {
            "DocShare is provided 100% free of charge for all individuals, companies, institutions, and global enterprises.",
            "You are granted a perpetual, non-exclusive, worldwide, royalty-free license to install, execute, and utilize this software across unlimited servers, client workstations, and devices with zero licensing costs, zero subscriptions, and no user-seat restrictions."
        });

        AddModalCard("2. Universal Permitted Use Across All Industries", new[]
        {
            "Pharmaceutical & Healthcare: Full support for WHO-GMP, FDA 21 CFR Part 11, EU Annex 11, clinical labs, hospitals, diagnostic centers, batch records, and SOPs.",
            "IT, Tech & Cybersecurity: DevOps documentation, server configs, source code specs, architecture diagrams, and ISO 27001 compliance repositories.",
            "Finance, Banking & Accounting: Audit workpapers, balance sheets, tax filings, vendor invoices, expense reports, NDA contracts, and financial reporting.",
            "Legal & Corporate Governance: Client confidential files, litigation dockets, contracts, powers of attorney, board resolutions, and legal case management.",
            "Manufacturing & Engineering: ISO 9001 quality manuals, CAD drawings, technical blueprints, equipment calibration records, and bills of materials (BOM).",
            "Real Estate & Construction: Architectural plans, municipal permits, structural blueprints, contractor agreements, and survey archives.",
            "Education & Research: Academic papers, thesis archives, student records, and intellectual property repositories.",
            "General Enterprise & Personal Vaults: Departmental collaboration, employee files, company policies, and private encrypted document storage."
        });

        AddModalCard("3. Absolute Data Sovereignty & Zero-Telemetry Privacy", new[]
        {
            "All documents, files, encryption keys, metadata, and SQLite databases remain 100% the exclusive property of your organization.",
            "The software runs entirely self-hosted on your local LAN or private VPN/tunnel with zero external telemetry, zero tracking, zero cloud dependencies, and zero backdoors."
        });

        AddModalCard("4. Cryptographic Security, Audit Trail & Schedules", new[]
        {
            "Military-grade AES-256 GCM authenticated file encryption at rest and secure-socket protocol protection in transit.",
            "Immutable, tamper-evident cryptographic audit logs for every document view, upload, edit, lock, and administrative action.",
            "Dual-tier compliance tracking: Separate periodic Review Schedules (for SOP audits) and Expiration Schedules (for validity/licenses) with real-time desktop alerts."
        });

        AddModalCard("5. Warranty Disclaimer ('As-Is') & Automated Backups", new[]
        {
            "Because this software is provided completely free of charge, it is delivered on an 'AS IS' basis without warranty of any kind.",
            "Organizations are advised to utilize the built-in automated scheduled backup utilities to ensure continuous data resilience."
        });

        AddModalCard("6. Free Lifetime Updates & Upgrades", new[]
        {
            "All subsequent feature updates, security patches, performance optimizations, and version releases will always remain 100% free of charge."
        });

        FooterModalOverlay.Visibility = Visibility.Visible;
    }

    private void BtnCloseModal_Click(object sender, RoutedEventArgs e)
    {
        FooterModalOverlay.Visibility = Visibility.Collapsed;
    }

    // ── Modal Helper Builders ─────────────────────────────────────

    private void AddModalHeading(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextBrush"),
            Margin = new Thickness(0, 0, 0, 4)
        };
        ModalContentPanel.Children.Add(tb);
    }

    private void AddModalSubheading(string text)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = (Brush)FindResource("TextLightBrush"),
            Margin = new Thickness(0, 0, 0, 16),
            TextWrapping = TextWrapping.Wrap
        };
        ModalContentPanel.Children.Add(tb);
    }

    private void AddModalCard(string header, string[] bulletPoints)
    {
        var card = new Border
        {
            Style = (Style)FindResource("ModernCard"),
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(14, 12, 14, 12)
        };

        var stack = new StackPanel();
        var hTb = new TextBlock
        {
            Text = header,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Foreground = (Brush)FindResource("PrimaryBrush"),
            Margin = new Thickness(0, 0, 0, 8)
        };
        stack.Children.Add(hTb);

        foreach (var bullet in bulletPoints)
        {
            var p = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            p.Children.Add(new TextBlock
            {
                Text = "• ",
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("TextLightBrush"),
                FontSize = 12
            });
            p.Children.Add(new TextBlock
            {
                Text = bullet,
                FontSize = 12,
                Foreground = (Brush)FindResource("TextBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 580
            });
            stack.Children.Add(p);
        }

        card.Child = stack;
        ModalContentPanel.Children.Add(card);
    }

    // ── Window Chrome ─────────────────────────────────────────────

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }
        else
        {
            DragMove();
        }
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e)
    {
        // For configured Server/Client mode: minimize to tray (keeps server running cleanly,
        // avoids black-screen on restore, and makes taskbar/tray behaviour consistent).
        if (App.Config.IsConfigured && !string.Equals(App.Config.AppMode, "Setup", StringComparison.OrdinalIgnoreCase))
        {
            HideWindowToTray();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
    }

    private void BtnMaximize_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private async Task CheckForAppUpdatesAsync()
    {
        try
        {
            if (_connectionService?.HasUpdateAvailable == true && !string.IsNullOrWhiteSpace(_connectionService.ServerVersion))
            {
                Dispatcher.Invoke(() =>
                {
                    _availableUpdateVersion = _connectionService.ServerVersion;
                    TxtUpdateAppLabel.Text = $"Update App (v{_availableUpdateVersion})";
                    BtnUpdateApp.Visibility = Visibility.Visible;
                });
            }

            string repo = (App.Config.GitHubUpdateRepo ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(repo)) return;

            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("DocShare-Updater/2.0");

            string? remoteVer = null;
            string? msiUrl = null;
            string? releaseUrl = null;

            try
            {
                string json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.TryGetProperty("tag_name", out var tag))
                    remoteVer = tag.GetString()?.TrimStart('v', 'V');
                if (root.TryGetProperty("html_url", out var html))
                    releaseUrl = html.GetString();
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        string? name = a.TryGetProperty("name", out var n) ? n.GetString() : null;
                        if (name != null && name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) &&
                            a.TryGetProperty("browser_download_url", out var dl))
                        {
                            msiUrl = dl.GetString();
                            break;
                        }
                    }
                }
            }
            catch
            {
                try
                {
                    remoteVer = (await http.GetStringAsync($"https://raw.githubusercontent.com/{repo}/main/version.txt")).Trim();
                    releaseUrl = $"https://github.com/{repo}/releases/latest";
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(remoteVer) &&
                Version.TryParse(remoteVer, out var parsedRemote) &&
                Version.TryParse(ConnectionService.GetClientVersion(), out var parsedLocal) &&
                parsedRemote > parsedLocal)
            {
                Dispatcher.Invoke(() =>
                {
                    _availableUpdateVersion = remoteVer;
                    _availableMsiDownloadUrl = msiUrl;
                    _availableUpdateUrl = releaseUrl;
                    TxtUpdateAppLabel.Text = $"Update App (v{remoteVer})";
                    BtnUpdateApp.Visibility = Visibility.Visible;
                });
            }
        }
        catch { }
    }

    private async void BtnUpdateApp_Click(object sender, RoutedEventArgs e)
    {
        string verText = string.IsNullOrWhiteSpace(_availableUpdateVersion) ? "latest" : $"v{_availableUpdateVersion}";
        if (!string.IsNullOrWhiteSpace(_availableMsiDownloadUrl))
        {
            if (ModernMessageBox.Show(this,
                    $"A new DocShare update ({verText}) is available.\n\nDownload and install now?",
                    "Update DocShare", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                TxtUpdateAppLabel.Text = "Downloading...";
                BtnUpdateApp.IsEnabled = false;
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                byte[] bytes = await http.GetByteArrayAsync(_availableMsiDownloadUrl);
                string tempMsi = Path.Combine(Path.GetTempPath(), "PharmaDocShare_Update.msi");
                await File.WriteAllBytesAsync(tempMsi, bytes);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("msiexec.exe", $"/i \"{tempMsi}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(this, $"Failed downloading update: {ex.Message}", "Update Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                TxtUpdateAppLabel.Text = $"Update App ({verText})";
                BtnUpdateApp.IsEnabled = true;
            }
        }
        else if (!string.IsNullOrWhiteSpace(_availableUpdateUrl))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_availableUpdateUrl) { UseShellExecute = true });
        }
        else
        {
            ModernMessageBox.Show(this,
                $"DocShare update ({verText}) is available.\nYour current version: v{ConnectionService.GetClientVersion()}\n\nPlease run the latest PharmaDocShare.msi installer.",
                "App Update Available", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        // For Setup mode before app is configured, allow direct close
        if (!App.Config.IsConfigured || string.Equals(App.Config.AppMode, "Setup", StringComparison.OrdinalIgnoreCase))
        {
            _isExplicitExit = true;
            Close();
            return;
        }

        // For both Server and Client modes, hide to system tray on [X] so app keeps running seamlessly
        HideWindowToTray();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // If not explicit exit and configured (Server or Client mode), minimize to system tray instead of closing
        if (!_isExplicitExit && App.Config.IsConfigured && !string.Equals(App.Config.AppMode, "Setup", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            HideWindowToTray();
            return;
        }

        _trayService?.Dispose();
        _statusTimer?.Stop();

        if (_serverApp != null)
        {
            await _serverApp.StopAsync();
        }

        if (_connectionService != null)
        {
            await _connectionService.DisconnectAsync();
        }

        _fileWatcherService?.Dispose();
    }
}

