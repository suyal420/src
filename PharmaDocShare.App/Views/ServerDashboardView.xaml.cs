using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PharmaDocShare.Client.Views;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Core.Services;
using PharmaDocShare.Server;
using Serilog;

namespace PharmaDocShare.Views;

public partial class ServerDashboardView : UserControl
{
    private readonly ServerApp _serverApp;
    private readonly System.Windows.Threading.DispatcherTimer _timer;

    public Action? OpenDocumentVaultHandler { get; set; }

    private void BtnOpenVault_Click(object sender, RoutedEventArgs e)
    {
        OpenDocumentVaultHandler?.Invoke();
    }

    private void BtnSopCompliance_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = _serverApp.Users.GetSopAcknowledgementSummaries(0, true);
            if (items.Count == 0)
            {
                ModernMessageBox.Show(Window.GetWindow(this),
                    "No SOP Read-Acknowledgements have been assigned yet.\n\nRight-click any SOP document in Document Vault and click 'Assign SOP Read-Ack' to track employee compliance.",
                    "SOP Compliance Report", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sb = new System.Text.StringBuilder();
            foreach (var item in items)
            {
                sb.AppendLine($"📄 {item.FileName} (v{item.FileVersion}) — {item.CompletedCount}/{item.TotalAssigned} completed ({item.CompliancePercent}%)");
                if (item.PendingUsers.Count > 0)
                    sb.AppendLine($"   ⏳ Pending: {string.Join(", ", item.PendingUsers)}");
                sb.AppendLine();
            }

            ModernMessageBox.Show(Window.GetWindow(this), sb.ToString().TrimEnd(), "SOP Training & Read-Acknowledgement Compliance", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Error loading SOP compliance: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    public ServerDashboardView(ServerApp serverApp)
    {
        InitializeComponent();
        _serverApp = serverApp;

        TxtServerDetails.Text = $"Listening on 0.0.0.0:{App.Config.Server.Port} • TLS 1.3 Active • Ready for Local LAN & Radmin VPN";

        _timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _timer.Tick += Timer_Tick;
        _timer.Start();

        // Real-time instant updates whenever any client connects, logs in, or disconnects
        _serverApp.TcpServer.ClientConnectionChanged += () =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                RefreshData();
                if (ModalActiveClients.Visibility == Visibility.Visible)
                {
                    RefreshActiveClientsList();
                }
            });
        };

        // Real-time Failed Login Auto-Lockout Security Alert on Server Dashboard
        _serverApp.SecurityAlertRaised += alertMsg =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                RefreshData();
                ModernMessageBox.Show(Window.GetWindow(this), alertMsg, "Security Alert — Account Locked", MessageBoxButton.OK, MessageBoxImage.Warning);
            });
        };

        RefreshNetworkInfo();
        RefreshData();
    }

    private void RefreshNetworkInfo()
    {
        try
        {
            var net = NetworkInfoService.GetServerNetworkInfo(App.Config.Server.Port);
            TxtLocalLanIp.Text = net.LocalConnectionUrl;

            // Tailscale VPN (Remote PCs & Laptops)
            if (net.HasTailscale)
            {
                TxtTailscaleIp.Text = net.TailscaleConnectionUrl;
                TxtTailscaleNote.Text = "Ready for remote laptops and PCs.";
                BtnCopyTailscale.IsEnabled = true;
            }
            else
            {
                TxtTailscaleIp.Text = string.Empty;
                TxtTailscaleNote.Text = "⚠️ Tailscale not detected.";
                BtnCopyTailscale.IsEnabled = false;
            }

            // Radmin VPN (Windows Remote)
            if (net.HasRadminVpn)
            {
                TxtRadminIp.Text = net.RadminConnectionUrl;
                TxtRadminNote.Text = "Ready for Windows PCs on Radmin VPN.";
                BtnCopyRadmin.IsEnabled = true;
            }
            else
            {
                TxtRadminIp.Text = string.Empty;
                TxtRadminNote.Text = "⚠️ Radmin VPN not detected.";
                BtnCopyRadmin.IsEnabled = false;
            }

            TxtPortInput.Text = App.Config.Server.Port.ToString();
            TxtServerDetails.Text = $"Listening on 0.0.0.0:{App.Config.Server.Port} • LAN: {net.LocalLanIp} • TLS 1.3 Active";
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Error refreshing server network endpoints");
        }
    }

    private void BtnRefreshIps_Click(object sender, RoutedEventArgs e)
    {
        RefreshNetworkInfo();
        ModernMessageBox.Show(Window.GetWindow(this), "Network adapters scanned and endpoints updated (Local LAN, Tailscale, Radmin VPN).", "Network Refresh", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnMinimizeToTray_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mainWindow)
        {
            mainWindow.HideWindowToTray();
        }
    }

    private void BtnCopyLan_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtLocalLanIp.Text))
        {
            Clipboard.SetText(TxtLocalLanIp.Text);
            ModernMessageBox.Show(Window.GetWindow(this), $"Copied Local LAN Address to clipboard:\n{TxtLocalLanIp.Text}\n\nClient machines on the same Wi-Fi or LAN can use this address to connect.", "Address Copied", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnCopyTailscale_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtTailscaleIp.Text))
        {
            Clipboard.SetText(TxtTailscaleIp.Text);
            ModernMessageBox.Show(Window.GetWindow(this), $"Copied Tailscale Address to clipboard:\n{TxtTailscaleIp.Text}\n\nRemote laptops and PCs running Tailscale can use this address to connect from anywhere in the world.", "Address Copied", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }



    private void BtnCopyRadmin_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtRadminIp.Text))
        {
            Clipboard.SetText(TxtRadminIp.Text);
            ModernMessageBox.Show(Window.GetWindow(this), $"Copied Radmin VPN Address to clipboard:\n{TxtRadminIp.Text}\n\nRemote Windows clients connected through Radmin VPN can use this address to connect over the internet.", "Address Copied", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnSavePort_Click(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(TxtPortInput.Text.Trim(), out int newPort) && newPort is >= 1 and <= 65535)
        {
            App.Config.Server.Port = newPort;
            App.Config.Client.ServerPort = newPort;
            App.SaveConfig();

            RefreshNetworkInfo();
            ModernMessageBox.Show(Window.GetWindow(this), $"Server port configured to {newPort}.\n\nNote: If changing the active listening port, please restart the server application for the change to bind.", "Port Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please enter a valid port number between 1 and 65535.", "Invalid Port", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        RefreshData();
        if (ModalActiveClients.Visibility == Visibility.Visible)
        {
            RefreshActiveClientsList();
        }
    }

    private void RefreshData()
    {
        TxtActiveConnections.Text = $"{_serverApp.TcpServer.ActiveConnectionsCount}";

        long storageBytes = _serverApp.FileStorage.GetTotalStorageUsed();
        TxtStorageUsed.Text = FormatBytes(storageBytes);

        // Drive Storage Capacity & Usage Graph
        try
        {
            string storagePath = _serverApp.Config.Server.StoragePath;
            if (string.IsNullOrWhiteSpace(storagePath) || !Directory.Exists(storagePath))
            {
                storagePath = AppDomain.CurrentDomain.BaseDirectory;
            }
            string rootPath = Path.GetPathRoot(Path.GetFullPath(storagePath)) ?? "C:\\";
            var drive = new DriveInfo(rootPath);
            if (drive.IsReady)
            {
                long totalBytes = drive.TotalSize;
                long freeBytes = drive.AvailableFreeSpace;
                long usedBytes = totalBytes - freeBytes;
                double usedPercent = totalBytes > 0 ? Math.Round((double)usedBytes / totalBytes * 100, 1) : 0;

                TxtStorageUsedDisplay.Text = FormatBytes(usedBytes);
                TxtStorageTotalDisplay.Text = FormatBytes(totalBytes);
                TxtDiskUsagePercent.Text = $"{usedPercent:0.#}% Used";
                PrgDiskStorage.Value = Math.Clamp(usedPercent, 0, 100);

                if (usedPercent >= 90)
                {
                    TxtDiskUsagePercent.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DC2626"));
                    PrgDiskStorage.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DC2626"));
                }
                else if (usedPercent >= 75)
                {
                    TxtDiskUsagePercent.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D97706"));
                    PrgDiskStorage.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D97706"));
                }
                else
                {
                    TxtDiskUsagePercent.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#059669"));
                    PrgDiskStorage.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#0078D4"));
                }

                TxtStorageFreeDetails.Text = $"Free: {FormatBytes(freeBytes)} ({drive.Name.TrimEnd('\\')}) • Vault: {FormatBytes(storageBytes)}";
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not query drive storage details");
        }

        string mTime = string.IsNullOrWhiteSpace(App.Config.Server.BackupMorningTime) ? "10:00" : App.Config.Server.BackupMorningTime;
        string evTime = string.IsNullOrWhiteSpace(App.Config.Server.BackupEveningTime) ? "18:00" : App.Config.Server.BackupEveningTime;
        TxtBackupScheduleTimes.Text = $"{mTime} & {evTime}";

        var recent = _serverApp.Audit.GetRecentActivity(25);
        LstActivityFeed.ItemsSource = recent.Select(a =>
            $"[{a.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}] {a.Action} by {a.Username} [IP: {a.IpAddress}] ({a.DeviceName}) on {a.ResourceType} \"{a.ResourceName}\" • {a.Details ?? ""}");
    }

    private void BtnQuickApprove_Click(object sender, RoutedEventArgs e)
    {
        var pending = _serverApp.Users.GetAll(true).Where(u => !u.IsApproved).ToList();
        if (pending.Count == 0)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "No pending user registration requests.", "User Approvals", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var first = pending[0];
        var confirm = ModernMessageBox.Show(
            Window.GetWindow(this),
            $"Pending Registration Request ({pending.Count} total):\n\nName: {first.FullName}\nUsername: {first.Username}\nEmail: {first.Email}\nDepartment: {first.Department}\n\nClick 'Yes' to Approve or 'No' to Reject.",
            "Approve Employee Registration",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            first.IsApproved = true;
            first.IsActive = true;
            first.FailedLoginAttempts = 0;
            first.IsLockedOut = false;
            _serverApp.Users.Update(first);
            try { _serverApp.CreateUserWorkspaceFolder(first, 1); } catch { }

            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserCreate, "User", first.Id, first.Username, $"Approved on Server Dashboard with role {first.Role}", "127.0.0.1", Environment.MachineName);

            _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "UserApproved", Title = "Account Approved", Message = $"{first.Username} approved" }));
            _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "FolderTreeChanged", Title = "New Employee", Message = $"Workspace for {first.FullName} created" }));

            ModernMessageBox.Show(Window.GetWindow(this), $"Account for '{first.FullName}' approved and activated successfully!", "Approved", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshData();
        }
        else if (confirm == MessageBoxResult.No)
        {
            first.IsActive = false;
            _serverApp.Users.Update(first);
            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserCreate, "User", first.Id, first.Username, "Rejected on Server Dashboard", "127.0.0.1", Environment.MachineName);
            ModernMessageBox.Show(Window.GetWindow(this), $"Account for '{first.FullName}' rejected.", "Rejected", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshData();
        }
    }

    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu != null)
        {
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void BtnOpenStorage_Click(object sender, RoutedEventArgs e)
    {
        string path = App.Config.Server.StoragePath;
        if (!Directory.Exists(path)) Directory.CreateDirectory(path);
        Process.Start("explorer.exe", path);
    }

    private void BtnOptimizeDb_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _serverApp.OptimizeDatabase();
            ModernMessageBox.Show(Window.GetWindow(this), "Database optimization completed successfully!\n\n• SQLite WAL Checkpointed\n• B-Tree Pages Incremental Vacuumed\n• Query Planner Statistics (ANALYZE) Updated\n• Indexes Primed for Massive Datasets", "Database Optimization", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Optimization error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnBackupSchedule_Click(object sender, RoutedEventArgs e)
    {
        OpenBackupScheduleDialog();
    }

    private void BtnAutoLockSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new AutoLockSettingsDialog(App.Config.Server)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            int mins = App.Config.Server.AutoLockMinutes;
            string status = mins > 0 ? $"{mins} minutes" : "Disabled";
            ModernMessageBox.Show(Window.GetWindow(this),
                $"Workstation auto-lock policy updated successfully!\n\nAuto-Lock Timer: {status}\n\nConnected workstations will automatically apply this policy.",
                "Policy Updated", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void CardBackupSchedule_Click(object sender, MouseButtonEventArgs e)
    {
        OpenBackupScheduleDialog();
    }

    private void OpenBackupScheduleDialog()
    {
        var dlg = new BackupScheduleDialog(App.Config.Server)
        {
            Owner = Window.GetWindow(this)
        };
        if (dlg.ShowDialog() == true)
        {
            RefreshData();
            ModernMessageBox.Show(Window.GetWindow(this), $"Daily backup schedule updated successfully!\n\nMorning: {App.Config.Server.BackupMorningTime}\nEvening: {App.Config.Server.BackupEveningTime}\nAuto-Backup: {(App.Config.Server.AutoBackupEnabled ? "Enabled" : "Disabled")}", "Schedule Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnChangeBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose Backup Folder",
            Multiselect = false
        };

        string current = App.Config.Server.BackupPath;
        if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
        {
            dlg.InitialDirectory = current;
        }

        if (dlg.ShowDialog() == true)
        {
            App.Config.Server.BackupPath = dlg.FolderName;
            App.SaveConfig();
            ModernMessageBox.Show(Window.GetWindow(this), $"Backup location updated to:\n{dlg.FolderName}", "Backup Location", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void BtnCreateBackup_Click(object sender, RoutedEventArgs e)
    {
        var btn = sender as Control;
        try
        {
            if (btn != null) btn.IsEnabled = false;
            string backupDir = App.Config.Server.BackupPath;
            string dbPath = App.Config.Server.DatabasePath;

            _serverApp.OptimizeDatabase();

            string zipPath = await _serverApp.FileStorage.CreateBackupAsync(backupDir, dbPath);
            ModernMessageBox.Show(Window.GetWindow(this), $"Backup created successfully at:\n{zipPath}", "Backup Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Backup error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn != null) btn.IsEnabled = true;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int counter = 0;
        decimal number = bytes;
        while (Math.Round(number / 1024) >= 1)
        {
            number /= 1024;
            counter++;
        }
        return $"{number:n1} {suffixes[counter]}";
    }

    private async void BtnRestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Backup Archive to Restore",
            Filter = "Backup Files (*.zip)|*.zip|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;

        var confirm = ModernMessageBox.Show(Window.GetWindow(this),
            $"⚠️ This will REPLACE the current database and all files with the backup:\n\n{dlg.FileName}\n\nAll current data will be overwritten. This action cannot be undone.\n\nProceed with restore?",
            "Restore Backup", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var btn = sender as Control;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            string dbPath = App.Config.Server.DatabasePath;
            await _serverApp.FileStorage.RestoreBackupAsync(dlg.FileName, dbPath);

            _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FolderTreeChanged",
                Title = "Server Restored",
                Message = "Server has been restored from backup. Please reload."
            }));

            ModernMessageBox.Show(Window.GetWindow(this),
                $"✅ Backup restored successfully from:\n{dlg.FileName}\n\nServer data has been reloaded.",
                "Restore Complete", MessageBoxButton.OK, MessageBoxImage.Information);

            RefreshData();
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this),
                $"Restore failed:\n{ex.Message}",
                "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (btn != null) btn.IsEnabled = true;
        }
    }

    // ── Active Connections ─────────────────────────────────────────

    private void CardActiveConnections_Click(object sender, MouseButtonEventArgs e)
    {
        RefreshActiveClientsList();
        ModalActiveClients.Visibility = Visibility.Visible;
    }

    private void BtnCloseActiveClientsModal_Click(object sender, RoutedEventArgs e)
    {
        ModalActiveClients.Visibility = Visibility.Collapsed;
    }

    private void RefreshActiveClientsList()
    {
        var clients = _serverApp.GetActiveClients();
        var clientItems = new List<ActiveClientListItem>();

        foreach (var c in clients)
        {
            string displayName;
            string dept;
            string role;
            string badge;
            Brush bg;
            Brush fg;

            if (c.UserId.HasValue)
            {
                var user = _serverApp.Users.GetById(c.UserId.Value);
                displayName = user != null ? $"{user.FullName} (@{user.Username})" : (c.Username ?? "User");
                dept = user?.Department ?? "General";
                role = (user?.Role ?? c.Role ?? UserRole.Staff).ToString();
                badge = "ONLINE";
                bg = new SolidColorBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
                fg = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            }
            else
            {
                displayName = $"{c.DeviceName} (Workstation)";
                dept = "Client Ready";
                role = c.IsTunnelEstablished ? "Connected" : "Handshaking";
                badge = "CONNECTED";
                bg = new SolidColorBrush(Color.FromRgb(0xDB, 0xEA, 0xFE));
                fg = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
            }

            clientItems.Add(new ActiveClientListItem
            {
                ClientId = c.Id,
                UserId = c.UserId,
                DisplayName = displayName,
                Details = $"{dept} • {role} • IP: {c.IpAddress} • Machine: {c.DeviceName} • Connected: {c.ConnectedAt.ToLocalTime():HH:mm:ss}",
                StatusBadge = badge,
                StatusBgBrush = bg,
                StatusFgBrush = fg
            });
        }

        LstConnectedClients.ItemsSource = clientItems;
    }

    // ── Employee & User Management ─────────────────────────────────

    private void BtnCreateEmployee_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CreateUserDialog
        {
            Owner = Window.GetWindow(this)
        };

        if (dialog.ShowDialog() == true && dialog.ResultRequest is { } req)
        {
            try
            {
                if (_serverApp.Users.GetByUsername(req.Username) != null)
                {
                    ModernMessageBox.Show(Window.GetWindow(this), $"Username '{req.Username}' already exists. Choose a different one.", "Duplicate Username", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var newUser = new User
                {
                    Username = req.Username.Trim(),
                    PasswordHash = PasswordHasher.HashPassword(req.Password),
                    FullName = req.FullName.Trim(),
                    Email = req.Email?.Trim() ?? $"{req.Username.ToLowerInvariant()}@company.local",
                    Role = req.Role,
                    Department = req.Department,
                    IsActive = true,
                    IsApproved = true,
                    FailedLoginAttempts = 0,
                    IsLockedOut = false,
                    CreatedAt = DateTime.UtcNow
                };

                int id = _serverApp.Users.Create(newUser);
                newUser.Id = id;

                _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserCreate, "User", id, newUser.Username,
                    $"Server Admin created employee '{newUser.FullName}' ({newUser.Role}) in {newUser.Department}",
                    "127.0.0.1", Environment.MachineName);

                try { _serverApp.CreateUserWorkspaceFolder(newUser, 1); }
                catch (Exception ex2) { Serilog.Log.Warning(ex2, "Could not pre-create workspace for {u}", newUser.Username); }

                _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "FolderTreeChanged",
                    Title = "New Employee Created",
                    Message = $"Admin created employee '{newUser.FullName}' ({newUser.Username})"
                }));

                _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "UserApproved",
                    Title = "Account Ready",
                    Message = $"Account for {newUser.Username} is active"
                }));

                RefreshData();
                RefreshUserManagementModal();
                ModernMessageBox.Show(
                    Window.GetWindow(this),
                    $"Employee account created successfully!\n\nName: {newUser.FullName}\nUsername: {newUser.Username}\nDepartment: {newUser.Department}\nRole: {newUser.Role}\nTemporary Password: {req.Password}\n\nPlease share these credentials securely.",
                    "Employee Created", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show(Window.GetWindow(this), $"Failed to create employee: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void BtnManageUsers_Click(object sender, RoutedEventArgs e)
    {
        RefreshUserManagementModal();
        ModalUserManagement.Visibility = Visibility.Visible;
    }

    private void RefreshUserManagementModal()
    {
        var users = _serverApp.Users.GetAll(includeInactive: true);
        var items = users.Select(u =>
        {
            string status;
            Brush bg;
            Brush fg;

            if (!u.IsApproved)
            {
                status = "Pending";
                bg = new SolidColorBrush(Color.FromRgb(0xFE, 0xF3, 0xC7));
                fg = new SolidColorBrush(Color.FromRgb(0xB4, 0x53, 0x09));
            }
            else if (u.IsActive)
            {
                status = "Active";
                bg = new SolidColorBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
                fg = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
            }
            else
            {
                status = "Inactive";
                bg = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
                fg = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            }

            return new UserDisplayItem
            {
                UserId = u.Id,
                FullName = u.FullName,
                Username = u.Username,
                Department = u.Department,
                Role = u.Role.ToString(),
                StatusText = status,
                StatusBgColor = bg,
                StatusFgColor = fg,
                CreatedAtText = u.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd")
            };
        }).ToList();

        DgAllUsers.ItemsSource = items;
    }

    private void BtnModalCreateEmployee_Click(object sender, RoutedEventArgs e)
    {
        BtnCreateEmployee_Click(sender, e);
    }

    private void BtnModalApproveUser_Click(object sender, RoutedEventArgs e)
    {
        if (DgAllUsers.SelectedItem is not UserDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select a user to approve.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var user = _serverApp.Users.GetById(item.UserId);
        if (user == null) return;

        if (user.IsApproved)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"'{user.FullName}' is already approved.", "Already Approved", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        user.IsApproved = true;
        user.IsActive = true;
        user.FailedLoginAttempts = 0;
        user.IsLockedOut = false;
        _serverApp.Users.Update(user);

        try { _serverApp.EnsureUserPersonalVault(user); } catch { }

        _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "UserApproved", Title = "Account Approved", Message = $"{user.Username} account approved" }));
        _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "FolderTreeChanged", Title = "New Employee", Message = $"Workspace for {user.FullName} is ready" }));

        _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserCreate, "User", user.Id, user.Username, "Approved via User Management modal", "127.0.0.1", Environment.MachineName);
        RefreshUserManagementModal();
        RefreshData();
        ModernMessageBox.Show(Window.GetWindow(this), $"'{user.FullName}' approved and activated successfully!", "Approved", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnModalToggleActive_Click(object sender, RoutedEventArgs e)
    {
        if (DgAllUsers.SelectedItem is not UserDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select a user first.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var user = _serverApp.Users.GetById(item.UserId);
        if (user == null) return;

        user.IsActive = !user.IsActive;
        _serverApp.Users.Update(user);
        _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserEdit, "User", user.Id, user.Username,
            $"Account {(user.IsActive ? "activated" : "deactivated")} via User Management modal", "127.0.0.1", Environment.MachineName);
        RefreshUserManagementModal();
        RefreshData();
        ModernMessageBox.Show(Window.GetWindow(this), $"'{user.FullName}' is now {(user.IsActive ? "Active" : "Inactive")}.", "Status Updated", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void BtnModalResetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (DgAllUsers.SelectedItem is not UserDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select an employee first.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var user = _serverApp.Users.GetById(item.UserId);
        if (user == null) return;

        var dlg = new ResetPasswordDialog(user.FullName, user.Username, user.Department, user.Role.ToString())
        {
            Owner = Window.GetWindow(this)
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.NewPassword))
        {
            user.PasswordHash = PasswordHasher.HashPassword(dlg.NewPassword);
            user.FailedLoginAttempts = 0;
            user.IsLockedOut = false;
            _serverApp.Users.Update(user);

            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserEdit, "User", user.Id, user.Username, "Password reset manually by Server Admin", "127.0.0.1", Environment.MachineName);
            ModernMessageBox.Show(Window.GetWindow(this), $"Password for '{user.FullName}' (@{user.Username}) has been updated successfully!", "Password Changed", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnModalEditPermissions_Click(object sender, RoutedEventArgs e)
    {
        if (DgAllUsers.SelectedItem is not UserDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select an employee to edit permissions.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        ModalUserManagement.Visibility = Visibility.Collapsed;
        OpenUserPermissionsModal(item.UserId);
    }

    private void BtnModalDeleteEmployee_Click(object sender, RoutedEventArgs e)
    {
        if (DgAllUsers.SelectedItem is not UserDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select an employee to delete.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var user = _serverApp.Users.GetById(item.UserId);
        if (user == null) return;

        if (user.Id == 1 || user.Role == UserRole.SuperAdmin)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Primary SuperAdmin account cannot be deleted.", "Action Restricted", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var result = ModernMessageBox.Show(
            Window.GetWindow(this),
            $"Are you sure you want to permanently delete employee account '{user.FullName}' (@{user.Username})?\n\nThis will remove their user access and permissions from the system.",
            "Confirm Employee Deletion",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result == MessageBoxResult.Yes)
        {
            _serverApp.Users.HardDelete(user.Id);
            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.UserDelete, "User", user.Id, user.Username,
                $"Permanently deleted user '{user.FullName}' (@{user.Username}) via Server User Management modal", "127.0.0.1", Environment.MachineName);
            RefreshUserManagementModal();
            RefreshData();
            ModernMessageBox.Show(Window.GetWindow(this), $"Employee account '{user.FullName}' was deleted successfully.", "Employee Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnCloseUserManagementModal_Click(object sender, RoutedEventArgs e)
    {
        ModalUserManagement.Visibility = Visibility.Collapsed;
    }

    // ── Workspace Categories Management (List, Create, Rename) ────

    private void BtnWorkspaceManagement_Click(object sender, RoutedEventArgs e)
    {
        RefreshWorkspacesList();
        ModalWorkspaceManagement.Visibility = Visibility.Visible;
    }

    private void RefreshWorkspacesList()
    {
        var root = _serverApp.Folders.GetByPath("/Company Documents");
        int rootId = root?.Id ?? 1;

        var categories = _serverApp.Folders.GetChildren(rootId);
        var items = categories.Select(c => new WorkspaceDisplayItem
        {
            FolderId = c.Id,
            Name = c.Name,
            FullPath = c.FullPath,
            CreatedAtText = c.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd")
        }).ToList();

        DgWorkspaces.ItemsSource = items;
    }

    private void BtnCreateCategory_Click(object sender, RoutedEventArgs e)
    {
        var inputDlg = new InputDialog(
            "New Workspace Category",
            "Enter a name for the new workspace category.\n(e.g. 'Regulatory Affairs', 'Clinical Trials', 'Formulation R&D')",
            "New Category")
        {
            Owner = Window.GetWindow(this)
        };

        if (inputDlg.ShowDialog() == true)
        {
            string name = inputDlg.InputText.Trim();
            if (string.IsNullOrWhiteSpace(name)) return;

            string fullPath = $"/Company Documents/{name}";
            if (_serverApp.Folders.GetByPath(fullPath) != null)
            {
                ModernMessageBox.Show(Window.GetWindow(this), $"A workspace named '{name}' already exists.", "Duplicate Workspace", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var root = _serverApp.Folders.GetByPath("/Company Documents");
            int parentId = root?.Id ?? 1;

            var folder = new Folder
            {
                ParentId = parentId,
                Name = name,
                FullPath = fullPath,
                CreatedByUserId = 1,
                IsSystem = false,
                CreatedAt = DateTime.UtcNow
            };

            _serverApp.Folders.Create(folder);

            try
            {
                string dir = Path.Combine(_serverApp.Config.Server.StoragePath, "Company Documents", name);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            }
            catch { }

            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.FolderCreate, "Folder", folder.Id, name,
                $"Server Admin created new workspace category '{name}'", "127.0.0.1", Environment.MachineName);

            _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FolderTreeChanged",
                Title = "New Workspace Created",
                Message = $"Workspace category '{name}' was created"
            }));

            RefreshWorkspacesList();
            RefreshData();
            ModernMessageBox.Show(Window.GetWindow(this), $"Workspace category '{name}' created successfully!\n\nAll connected clients can now see and use this category.", "Workspace Created", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void BtnRenameCategory_Click(object sender, RoutedEventArgs e)
    {
        if (DgWorkspaces.SelectedItem is not WorkspaceDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select a workspace category to rename.", "No Category Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var inputDlg = new InputDialog(
            "Rename Workspace Category",
            $"Enter a new name for category '{item.Name}':",
            item.Name)
        {
            Owner = Window.GetWindow(this)
        };

        if (inputDlg.ShowDialog() == true)
        {
            string newName = inputDlg.InputText.Trim();
            if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;

            string oldPath = item.FullPath;
            string newPath = $"/Company Documents/{newName}";

            if (_serverApp.Folders.GetByPath(newPath) != null)
            {
                ModernMessageBox.Show(Window.GetWindow(this), $"A workspace named '{newName}' already exists.", "Duplicate Name", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            bool ok = _serverApp.Folders.Rename(item.FolderId, newName, newPath, oldPath);
            if (ok)
            {
                try
                {
                    string oldDir = Path.Combine(_serverApp.Config.Server.StoragePath, "Company Documents", item.Name);
                    string newDir = Path.Combine(_serverApp.Config.Server.StoragePath, "Company Documents", newName);
                    if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
                    {
                        Directory.Move(oldDir, newDir);
                    }
                }
                catch { }

                _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.FolderCreate, "Folder", item.FolderId, newName,
                    $"Server Admin renamed category '{item.Name}' to '{newName}'", "127.0.0.1", Environment.MachineName);

                _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "FolderTreeChanged",
                    Title = "Workspace Renamed",
                    Message = $"Workspace '{item.Name}' was renamed to '{newName}'"
                }));

                RefreshWorkspacesList();
                RefreshData();
                ModernMessageBox.Show(Window.GetWindow(this), $"Category renamed to '{newName}' successfully!\n\nAll client machines have been updated live.", "Renamed Successfully", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    private async void BtnDeleteCategory_Click(object sender, RoutedEventArgs e)
    {
        if (DgWorkspaces.SelectedItem is not WorkspaceDisplayItem item)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select a workspace category to delete.", "No Category Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Protect essential default categories from accidental deletion
        if (string.Equals(item.Name, "User Vault", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(item.Name, "Common Shared", StringComparison.OrdinalIgnoreCase))
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"The category '{item.Name}' is a core system workspace and cannot be deleted.", "Protected Category", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = ModernMessageBox.Show(
            Window.GetWindow(this),
            $"Are you sure you want to permanently delete workspace category '{item.Name}'?\n\nThis will remove the category and all documents/subfolders inside it.\nThis action will be permanently recorded in the audit trail.",
            "Confirm Category Deletion",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            _serverApp.Folders.Delete(item.FolderId);

            // Delete physical directory on disk
            try
            {
                string physicalDir = Path.Combine(_serverApp.Config.Server.StoragePath, "Company Documents", item.Name);
                if (Directory.Exists(physicalDir))
                {
                    Directory.Delete(physicalDir, recursive: true);
                }
            }
            catch (Exception exDir)
            {
                Serilog.Log.Warning(exDir, "Could not delete physical directory for category '{Name}'", item.Name);
            }

            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.FolderDelete, "Folder", item.FolderId, item.Name,
                $"Server Admin permanently deleted workspace category '{item.Name}'", "127.0.0.1", Environment.MachineName);

            await _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FolderTreeChanged",
                Title = "Workspace Deleted",
                Message = $"Workspace category '{item.Name}' was deleted by Server Administrator"
            }));

            RefreshWorkspacesList();
            RefreshData();
            ModernMessageBox.Show(Window.GetWindow(this), $"Workspace category '{item.Name}' has been permanently deleted.\n\nAll client machines have refreshed live.", "Category Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Failed to delete category: {ex.Message}", "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnRefreshWorkspaces_Click(object sender, RoutedEventArgs e)
    {
        RefreshWorkspacesList();
    }

    private void BtnCloseWorkspaceModal_Click(object sender, RoutedEventArgs e)
    {
        ModalWorkspaceManagement.Visibility = Visibility.Collapsed;
    }

    // ── Dedicated User Permissions Management (Any User, Online or Offline) ──

    private int? _selectedPermissionUserId;
    private List<ClientFolderPermissionItem> _currentPermissionsList = [];

    private void BtnUserPermissions_Click(object sender, RoutedEventArgs e)
    {
        OpenUserPermissionsModal(null);
    }

    private void OpenUserPermissionsModal(int? targetUserId)
    {
        var users = _serverApp.Users.GetAll(includeInactive: true);
        var comboItems = users.Select(u => new UserComboBoxItem
        {
            UserId = u.Id,
            DisplayText = $"{u.FullName} (@{u.Username})"
        }).ToList();

        CmbPermissionEmployees.ItemsSource = comboItems;
        CmbPermissionEmployees.DisplayMemberPath = "DisplayText";
        CmbPermissionEmployees.SelectedValuePath = "UserId";

        if (targetUserId.HasValue && comboItems.Any(c => c.UserId == targetUserId.Value))
        {
            CmbPermissionEmployees.SelectedValue = targetUserId.Value;
        }
        else if (comboItems.Count > 0)
        {
            CmbPermissionEmployees.SelectedIndex = 0;
        }

        ModalUserPermissions.Visibility = Visibility.Visible;
    }

    private void CmbPermissionEmployees_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbPermissionEmployees.SelectedValue is int uid)
        {
            _selectedPermissionUserId = uid;
            var user = _serverApp.Users.GetById(uid);
            if (user != null)
            {
                TxtPermissionRole.Text = user.Role.ToString();
                TxtPermissionDept.Text = string.IsNullOrWhiteSpace(user.Department) ? "All Departments" : user.Department;
                TxtPermissionUserStatus.Text = $"Editing: {user.FullName} | Role: {user.Role} | Dept: {user.Department} | Status: {(user.IsActive ? "Active" : "Inactive")}";

                // Badge styling
                if (user.Role == UserRole.SuperAdmin)
                {
                    BadgePermissionRole.Background = new SolidColorBrush(Color.FromRgb(0xEF, 0xF6, 0xFF));
                    BadgePermissionRole.BorderBrush = new SolidColorBrush(Color.FromRgb(0xBF, 0xDB, 0xFE));
                    TxtPermissionRole.Foreground = new SolidColorBrush(Color.FromRgb(0x1D, 0x4E, 0xD8));
                }
                else if (user.Role is UserRole.Admin or UserRole.Manager)
                {
                    BadgePermissionRole.Background = new SolidColorBrush(Color.FromRgb(0xF5, 0xF3, 0xFF));
                    BadgePermissionRole.BorderBrush = new SolidColorBrush(Color.FromRgb(0xDD, 0xD6, 0xFE));
                    TxtPermissionRole.Foreground = new SolidColorBrush(Color.FromRgb(0x6D, 0x28, 0xD9));
                }
                else
                {
                    BadgePermissionRole.Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xFD, 0xF4));
                    BadgePermissionRole.BorderBrush = new SolidColorBrush(Color.FromRgb(0xBB, 0xF7, 0xD0));
                    TxtPermissionRole.Foreground = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
                }

                LoadPermissionsForSelectedUser(user);
            }
        }
        else
        {
            _selectedPermissionUserId = null;
            DgUserFolderPermissions.ItemsSource = null;
            TxtPermissionRole.Text = "-";
            TxtPermissionDept.Text = "-";
            TxtPermissionUserStatus.Text = string.Empty;
        }
    }

    private void LoadPermissionsForSelectedUser(User user)
    {
        // 1. Purge orphaned DB records (deleted categories/folders) so the grid stays clean
        _serverApp.Folders.PurgeOrphanedFolders();

        // 2. Only show TOP-LEVEL workspace categories (direct children of /Company Documents).
        //    Subfolders inherit permissions automatically — no need to list them.
        //    Root container (/Company Documents) is excluded; it always grants Read to everyone.
        var root = _serverApp.Folders.GetByPath("/Company Documents");
        int rootId = root?.Id ?? 1;
        string userVaultName = $"{user.FullName.Trim()} Vault";
        string userVaultUsername = $"{user.Username.Trim()} Vault";
        var categories = _serverApp.Folders.GetChildren(rootId)
            .Where(c => !c.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Name, userVaultName, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(c.Name, userVaultUsername, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _currentPermissionsList = [];
        var explicitPerms = _serverApp.PermissionsRepo.GetForUser(user.Id)
            .Where(p => p.UserId == user.Id)
            .ToDictionary(p => p.FolderId, p => p);

        foreach (var cat in categories)
        {
            // Use DIRECT DB permission only (don't auto-inherit) so Admin can see/edit explicit flags
            var flags = _serverApp.Permissions.GetEffectivePermissions(user.Id, cat.Id);
            string dur = "Permanent";
            if (explicitPerms.TryGetValue(cat.Id, out var rec) && rec.ExpiresAt.HasValue && rec.ExpiresAt.Value > DateTime.UtcNow)
            {
                var rem = rec.ExpiresAt.Value - DateTime.UtcNow;
                dur = rem.TotalHours <= 3 ? "2 Hours" : (rem.TotalDays <= 1.5 ? "24 Hours" : (rem.TotalDays <= 8 ? "7 Days" : "30 Days"));
            }

            _currentPermissionsList.Add(new ClientFolderPermissionItem
            {
                FolderId = cat.Id,
                FolderName = cat.Name,
                FullPath = cat.FullPath,
                CanRead  = (flags & PermissionFlags.Read)   != 0,
                CanWrite = (flags & PermissionFlags.Write)  != 0,
                CanDelete= (flags & PermissionFlags.Delete) != 0,
                CanShare = (flags & PermissionFlags.Share)  != 0,
                DurationOption = dur
            });
        }

        DgUserFolderPermissions.ItemsSource = null;
        DgUserFolderPermissions.ItemsSource = _currentPermissionsList;
    }

    private void BtnGrantAllRead_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _currentPermissionsList)
        {
            item.CanRead = true;
        }
        DgUserFolderPermissions.Items.Refresh();
    }

    private void BtnGrantFullAccess_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _currentPermissionsList)
        {
            item.CanRead = true;
            item.CanWrite = true;
            item.CanDelete = true;
            item.CanShare = true;
        }
        DgUserFolderPermissions.Items.Refresh();
    }

    private void BtnRevokeAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _currentPermissionsList)
        {
            item.CanRead = false;
            item.CanWrite = false;
            item.CanDelete = false;
            item.CanShare = false;
        }
        DgUserFolderPermissions.Items.Refresh();
    }

    private async void BtnSaveUserPermissions_Click(object sender, RoutedEventArgs e)
    {
        if (!_selectedPermissionUserId.HasValue || _currentPermissionsList.Count == 0)
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please select an employee first.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var user = _serverApp.Users.GetById(_selectedPermissionUserId.Value);
        if (user == null) return;

        try
        {
            foreach (var item in _currentPermissionsList)
            {
                PermissionFlags flags = PermissionFlags.None;
                if (item.CanRead) flags |= PermissionFlags.Read;
                if (item.CanWrite) flags |= PermissionFlags.Write;
                if (item.CanDelete) flags |= PermissionFlags.Delete;
                if (item.CanShare) flags |= PermissionFlags.Share;

                DateTime? expiresAt = item.DurationOption switch
                {
                    "2 Hours" => DateTime.UtcNow.AddHours(2),
                    "24 Hours" => DateTime.UtcNow.AddHours(24),
                    "7 Days" => DateTime.UtcNow.AddDays(7),
                    "30 Days" => DateTime.UtcNow.AddDays(30),
                    _ => null
                };

                _serverApp.Permissions.SetPermission(item.FolderId, user.Id, null, flags, 1, expiresAt);
            }

            _serverApp.Audit.Log(1, "ServerAdmin", AuditAction.PermissionChange, "User", user.Id, user.Username,
                $"Updated permissions for {user.FullName} across {_currentPermissionsList.Count} folders", "127.0.0.1", Environment.MachineName);

            await _serverApp.TcpServer.BroadcastAsync(Packet.Create(
                MessageType.NOTIFY,
                new NotificationMessage
                {
                    Type = "FolderTreeChanged",
                    Title = "Permissions Updated",
                    Message = $"Access permissions updated for {user.FullName}"
                }));

            await _serverApp.TcpServer.BroadcastAsync(Packet.Create(
                MessageType.NOTIFY,
                new NotificationMessage
                {
                    Type = "PermissionChanged",
                    Title = "Permissions Updated",
                    Message = $"Access permissions updated for {user.FullName}"
                }));

            ModernMessageBox.Show(Window.GetWindow(this), $"Permissions successfully saved and applied for '{user.FullName}'!\n\nIf the employee is currently logged in, their folders have refreshed in real time.", "Permissions Saved", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Failed to save permissions: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnClosePermissionsModal_Click(object sender, RoutedEventArgs e)
    {
        ModalUserPermissions.Visibility = Visibility.Collapsed;
    }

    // ── Storage Usage Breakdown Modal ────────────────────────────────────

    private void BtnStorageUsage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var (byUser, byWorkspace) = _serverApp.Files.GetStorageBreakdown();
            long totalAllBytes = byWorkspace.Sum(w => w.TotalBytes);
            int totalAllFiles = byWorkspace.Sum(w => w.FileCount);

            TxtStorageSummary.Text = $"Total Active Vault Storage: {FormatStorageBytes(totalAllBytes)} across {totalAllFiles} file(s)";

            long maxWs = Math.Max(1, byWorkspace.Count > 0 ? byWorkspace.Max(w => w.TotalBytes) : 1);
            IcWorkspaceStorage.ItemsSource = byWorkspace.Select(w => new StorageStatDisplayItem
            {
                Name = w.WorkspaceName,
                SizeDisplay = FormatStorageBytes(w.TotalBytes),
                SubText = $"{w.FileCount} {(w.FileCount == 1 ? "file" : "files")}",
                Percent = w.TotalBytes * 100.0 / maxWs
            }).ToList();

            long maxUser = Math.Max(1, byUser.Count > 0 ? byUser.Max(u => u.TotalBytes) : 1);
            IcUserStorage.ItemsSource = byUser.Select(u => new StorageStatDisplayItem
            {
                Name = $"{u.FullName} (@{u.Username})",
                SizeDisplay = FormatStorageBytes(u.TotalBytes),
                SubText = $"{u.Department} • {u.FileCount} {(u.FileCount == 1 ? "file" : "files")}",
                Percent = u.TotalBytes * 100.0 / maxUser
            }).ToList();

            ModalStorageBreakdown.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(Window.GetWindow(this), $"Could not load storage breakdown: {ex.Message}", "Storage Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnCloseStorageModal_Click(object sender, RoutedEventArgs e)
    {
        ModalStorageBreakdown.Visibility = Visibility.Collapsed;
    }

    private static string FormatStorageBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    // ── Admin Settings Modal (File Versions, Backup Retention & Policies) ──

    private void BtnAdminSettings_Click(object sender, RoutedEventArgs e)
    {
        OpenAdminSettingsModal();
    }

    private void OpenAdminSettingsModal()
    {
        // 1. File Versions to Retain
        int maxVersions = int.TryParse(_serverApp.Files.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : _serverApp.Config.Server.MaxFileVersions;
        if (maxVersions <= 0 && _serverApp.Config.Server.MaxFileVersions > 0) maxVersions = _serverApp.Config.Server.MaxFileVersions;
        SelectComboItemByTag(CmbAdminMaxVersions, maxVersions.ToString(), fallbackTag: "10");

        // 2. Backup Retention Days
        int backupDays = int.TryParse(_serverApp.Files.GetAppSetting("BackupRetentionDays", "365"), out int bd) ? bd : _serverApp.Config.Server.BackupRetentionDays;
        if (backupDays <= 0 && _serverApp.Config.Server.BackupRetentionDays > 0) backupDays = _serverApp.Config.Server.BackupRetentionDays;
        SelectComboItemByTag(CmbAdminBackupDays, backupDays.ToString(), fallbackTag: "365");

        // 3. Auto-Lock Inactivity
        int autoLock = App.Config.Server.AutoLockMinutes;
        SelectComboItemByTag(CmbAdminAutoLock, autoLock.ToString(), fallbackTag: "15");

        // 4. Daily Backup Schedule
        ChkAdminAutoBackup.IsChecked = App.Config.Server.AutoBackupEnabled;
        TxtAdminMorningTime.Text = string.IsNullOrWhiteSpace(App.Config.Server.BackupMorningTime) ? "10:00" : App.Config.Server.BackupMorningTime;
        TxtAdminEveningTime.Text = string.IsNullOrWhiteSpace(App.Config.Server.BackupEveningTime) ? "18:00" : App.Config.Server.BackupEveningTime;

        ModalAdminSettings.Visibility = Visibility.Visible;
    }

    private void BtnCloseAdminSettings_Click(object sender, RoutedEventArgs e)
    {
        ModalAdminSettings.Visibility = Visibility.Collapsed;
    }

    private void BtnSaveAdminSettings_Click(object sender, RoutedEventArgs e)
    {
        string m = TxtAdminMorningTime.Text.Trim();
        string ev = TxtAdminEveningTime.Text.Trim();

        if (!IsValidTimeFormat(m))
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please enter a valid morning backup time in 24-hour format (e.g. 10:00).", "Invalid Time", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!IsValidTimeFormat(ev))
        {
            ModernMessageBox.Show(Window.GetWindow(this), "Please enter a valid evening backup time in 24-hour format (e.g. 18:00).", "Invalid Time", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        int maxVersions = 10;
        if (CmbAdminMaxVersions.SelectedItem is ComboBoxItem itemV && int.TryParse(itemV.Tag?.ToString(), out int parsedV))
            maxVersions = parsedV;

        int backupDays = 365;
        if (CmbAdminBackupDays.SelectedItem is ComboBoxItem itemB && int.TryParse(itemB.Tag?.ToString(), out int parsedB))
            backupDays = parsedB;

        int autoLock = 15;
        if (CmbAdminAutoLock.SelectedItem is ComboBoxItem itemL && int.TryParse(itemL.Tag?.ToString(), out int parsedL))
            autoLock = parsedL;

        bool autoBackup = ChkAdminAutoBackup.IsChecked == true;

        // Persist to DB AppSettings table (accessible across sessions and clients)
        _serverApp.Files.SetAppSetting("MaxFileVersions", maxVersions.ToString());
        _serverApp.Files.SetAppSetting("BackupRetentionDays", backupDays.ToString());

        // Update in-memory Server & App configs
        App.Config.Server.MaxVersionsPerFile = maxVersions;
        App.Config.Server.BackupRetentionDays = backupDays;
        App.Config.Server.AutoLockMinutes = autoLock;
        App.Config.Server.AutoBackupEnabled = autoBackup;
        App.Config.Server.BackupMorningTime = m;
        App.Config.Server.BackupEveningTime = ev;

        _serverApp.Config.Server.MaxVersionsPerFile = maxVersions;
        _serverApp.Config.Server.BackupRetentionDays = backupDays;
        _serverApp.Config.Server.AutoLockMinutes = autoLock;
        _serverApp.Config.Server.AutoBackupEnabled = autoBackup;
        _serverApp.Config.Server.BackupMorningTime = m;
        _serverApp.Config.Server.BackupEveningTime = ev;

        App.SaveConfig();

        // Audit Log
        _serverApp.Audit.Log(1, "admin", AuditAction.UserEdit, "Settings", 0, "AdminSettings",
            $"Updated Admin System Settings: MaxFileVersions={maxVersions}, BackupRetentionDays={backupDays}, AutoLockMinutes={autoLock}, BackupTimes={m}/{ev}",
            "127.0.0.1", Environment.MachineName);

        // Broadcast to clients so workstations update policies immediately
        _ = _serverApp.TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "AppSettingsChanged",
            Title = "⚙️ Admin Settings Updated",
            Message = $"System policies updated: Max Versions={maxVersions}, Auto-Lock={autoLock}m, Backup Retention={backupDays}d"
        }));

        ModalAdminSettings.Visibility = Visibility.Collapsed;
        RefreshData();

        string verText = maxVersions == 0 ? "Unlimited (Keep All)" : $"{maxVersions} versions";
        ModernMessageBox.Show(Window.GetWindow(this),
            $"Admin System Settings successfully saved and applied!\n\n" +
            $"• Max File Versions Retained: {verText}\n" +
            $"• Auto-Backup Retention: {backupDays} Days\n" +
            $"• Workstation Inactivity Lock: {(autoLock > 0 ? $"{autoLock} Minutes" : "Disabled")}\n" +
            $"• Automated Daily Backups: {(autoBackup ? $"Enabled ({m} & {ev})" : "Disabled")}",
            "Settings Saved", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void SelectComboItemByTag(ComboBox combo, string tag, string fallbackTag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), fallbackTag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static bool IsValidTimeFormat(string timeStr)
    {
        if (string.IsNullOrWhiteSpace(timeStr)) return false;
        var parts = timeStr.Split(':');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], out int h) || h < 0 || h > 23) return false;
        if (!int.TryParse(parts[1], out int min) || min < 0 || min > 59) return false;
        return true;
    }

    // ── Helper Display Classes ─────────────────────────────────────

    public sealed class UserDisplayItem
    {
        public int UserId { get; set; }
        public string FullName { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Department { get; set; } = string.Empty;
        public string Role { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
        public Brush StatusBgColor { get; set; } = Brushes.Transparent;
        public Brush StatusFgColor { get; set; } = Brushes.Black;
        public string CreatedAtText { get; set; } = string.Empty;
    }

    public sealed class WorkspaceDisplayItem
    {
        public int FolderId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string CreatedAtText { get; set; } = string.Empty;
    }

    public sealed class UserComboBoxItem
    {
        public int UserId { get; set; }
        public string DisplayText { get; set; } = string.Empty;
    }

    public sealed class ActiveClientListItem
    {
        public string ClientId { get; set; } = string.Empty;
        public int? UserId { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string Details { get; set; } = string.Empty;
        public string StatusBadge { get; set; } = "ONLINE";
        public Brush StatusBgBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
        public Brush StatusFgBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x15, 0x80, 0x3D));
        public override string ToString() => $"{DisplayName}\n{Details}";
    }

    public sealed class ClientFolderPermissionItem
    {
        public int FolderId { get; set; }
        public string FolderName { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public bool CanRead { get; set; }
        public bool CanWrite { get; set; }
        public bool CanDelete { get; set; }
        public bool CanShare { get; set; }
        public string DurationOption { get; set; } = "Permanent";
        public IReadOnlyList<string> DurationOptions { get; } = ["Permanent", "2 Hours", "24 Hours", "7 Days", "30 Days"];
    }

    public sealed class StorageStatDisplayItem
    {
        public string Name { get; set; } = string.Empty;
        public string SizeDisplay { get; set; } = string.Empty;
        public string SubText { get; set; } = string.Empty;
        public double Percent { get; set; }
    }
}
