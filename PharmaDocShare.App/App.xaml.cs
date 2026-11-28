using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Newtonsoft.Json;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Views;
using Serilog;

namespace PharmaDocShare;

/// <summary>
/// Application entry point. Determines whether to run in Server or Client mode
/// based on configuration and launches the appropriate interface.
/// </summary>
public partial class App : Application
{
    private static Mutex? _singleInstanceMutex;
    private static EventWaitHandle? _singleInstanceEvent;

    public static AppConfig Config { get; private set; } = null!;
    public static string AppDataPath { get; private set; } = null!;
    public static string CommonDataPath { get; private set; } = null!;
    public static string ConfigPath { get; private set; } = null!;
    public static string CommonConfigPath { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Prevent GPU/D3D driver hardware acceleration crash/black-screen on startup
        try
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }
        catch { }

        const string mutexName = @"Global\PharmaDocShare_SingleInstance_Mutex_2026";
        const string eventName = @"Global\PharmaDocShare_SingleInstance_WakeupEvent_2026";

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(true, mutexName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            createdNew = true;
        }

        if (!createdNew)
        {
            // Another instance is already running! Signal existing instance to restore to foreground
            try
            {
                using var wakeupEvent = EventWaitHandle.OpenExisting(eventName);
                wakeupEvent.Set();
            }
            catch { }

            MessageBox.Show(
                "DocShare is already running in the background.\n\nThe running application has been brought to the foreground.",
                "DocShare - Already Running",
                MessageBoxButton.OK,
                MessageBoxImage.Information);

            Environment.Exit(0);
            return;
        }

        // Register wakeup listener on background thread pool
        try
        {
            _singleInstanceEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
            ThreadPool.RegisterWaitForSingleObject(_singleInstanceEvent, (state, timedOut) =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is MainWindow win)
                    {
                        win.RestoreFromTray();
                    }
                });
            }, null, -1, false);
        }
        catch { }

        base.OnStartup(e);

        // Setup global exception handlers
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        // Setup persistent app data directories (both user-specific and machine-wide ProgramData)
        AppDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PharmaDocShare");
        Directory.CreateDirectory(AppDataPath);

        CommonDataPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PharmaDocShare");
        try { Directory.CreateDirectory(CommonDataPath); } catch { }

        // Load or create configuration with robust machine-wide fallback & auto-discovery
        ConfigPath = Path.Combine(AppDataPath, "appsettings.json");
        CommonConfigPath = Path.Combine(CommonDataPath, "appsettings.json");
        LoadOrCreateConfig();

        // Setup Serilog logging
        var logPath = Path.Combine(
            Config.Logging?.LogPath ?? Path.Combine(AppDataPath, "Logs"),
            "pharma-.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                logPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: Config.Logging?.RetainedFileCount ?? 30,
                fileSizeLimitBytes: (Config.Logging?.MaxLogFileSizeMB ?? 50) * 1024 * 1024)
            .WriteTo.Console()
            .CreateLogger();

        Log.Information("PharmaDocShare v1.1.0 starting in {Mode} mode (Database: {DbPath})",
            Config.AppMode, Config.Server?.DatabasePath ?? "N/A");

        // Check for first-run setup
        if (string.IsNullOrEmpty(Config.AppMode) || Config.AppMode == "Setup" || !Config.IsConfigured)
        {
            Log.Information("Setup mode detected; showing configuration wizard");
        }
    }

    private void LoadOrCreateConfig()
    {
        AppConfig? loaded = null;

        // 1. Try loading from Machine-Wide CommonApplicationData (C:\ProgramData\PharmaDocShare\appsettings.json)
        if (File.Exists(CommonConfigPath))
        {
            try
            {
                var json = File.ReadAllText(CommonConfigPath);
                var cfg = JsonConvert.DeserializeObject<AppConfig>(json);
                if (cfg != null && cfg.IsConfigured)
                {
                    loaded = cfg;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not load machine-wide config from {Path}", CommonConfigPath);
            }
        }

        // 2. Try loading from User LocalApplicationData (%LOCALAPPDATA%\PharmaDocShare\appsettings.json)
        if (loaded == null && File.Exists(ConfigPath))
        {
            try
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonConvert.DeserializeObject<AppConfig>(json);
                if (cfg != null && cfg.IsConfigured)
                {
                    loaded = cfg;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not load user config from {Path}", ConfigPath);
            }
        }

        // 3. Try reading persistent path from Windows Registry (survives any uninstall/reinstall/upgrade)
        if (loaded == null)
        {
            loaded = TryLoadFromRegistry();
        }

        // 4. Try bundled config if present
        if (loaded == null)
        {
            var bundledConfig = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");
            if (File.Exists(bundledConfig))
            {
                try
                {
                    var json = File.ReadAllText(bundledConfig);
                    var cfg = JsonConvert.DeserializeObject<AppConfig>(json);
                    if (cfg != null && cfg.IsConfigured)
                    {
                        loaded = cfg;
                    }
                }
                catch { }
            }
        }

        // 5. Proactive Database Auto-Detection: NEVER wipe or ignore an existing database!
        if (loaded == null || !loaded.IsConfigured || !File.Exists(loaded.Server?.DatabasePath))
        {
            var autoDiscovered = AutoDiscoverExistingDatabase();
            if (autoDiscovered != null)
            {
                loaded = autoDiscovered;
            }
        }

        if (loaded != null)
        {
            Config = loaded;
            // Always sync both machine-wide and user locations
            SaveConfig();
            return;
        }

        // Fresh first install: create default configuration
        Config = CreateDefaultConfig();
        SaveConfig();
    }

    private static AppConfig? TryLoadFromRegistry()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\PharmaDocShare") ??
                            Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"Software\PharmaDocShare");
            if (key != null)
            {
                string? dbPath = key.GetValue("DatabasePath") as string;
                string? storagePath = key.GetValue("StoragePath") as string;
                string? backupPath = key.GetValue("BackupPath") as string;
                string? appMode = key.GetValue("AppMode") as string ?? "Server";

                if (!string.IsNullOrWhiteSpace(dbPath) && File.Exists(dbPath))
                {
                    var cfg = CreateDefaultConfig();
                    cfg.AppMode = appMode;
                    cfg.IsConfigured = true;
                    cfg.Server.DatabasePath = dbPath;
                    if (!string.IsNullOrWhiteSpace(storagePath)) cfg.Server.StoragePath = storagePath;
                    if (!string.IsNullOrWhiteSpace(backupPath)) cfg.Server.BackupPath = backupPath;
                    return cfg;
                }
            }
        }
        catch { }
        return null;
    }

    private static AppConfig? AutoDiscoverExistingDatabase()
    {
        // Check well-known pharma database locations
        string[] candidateDbPaths =
        [
            @"E:\TEST FILE SHARE\DATABASE\pharma.db",
            @"D:\TEST FILE SHARE\DATABASE\pharma.db",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PharmaDocShare", "pharma.db"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare", "pharma.db")
        ];

        foreach (var path in candidateDbPaths)
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                string baseDir = Path.GetDirectoryName(Path.GetDirectoryName(path)) ?? Path.GetDirectoryName(path)!;
                string candidateStorage = Path.Combine(baseDir, "DOCUMENT FOLDER");
                string candidateBackup = Path.Combine(baseDir, "DOCUMENT BACKUP FOLDER");

                if (!Directory.Exists(candidateStorage))
                {
                    candidateStorage = Path.Combine(Path.GetDirectoryName(path)!, "Storage");
                }
                if (!Directory.Exists(candidateBackup))
                {
                    candidateBackup = Path.Combine(Path.GetDirectoryName(path)!, "Backups");
                }

                var cfg = CreateDefaultConfig();
                cfg.AppMode = "Server";
                cfg.IsConfigured = true;
                cfg.Server.DatabasePath = path;
                cfg.Server.StoragePath = candidateStorage;
                cfg.Server.BackupPath = candidateBackup;

                return cfg;
            }
        }

        return null;
    }

    public static void SaveConfig()
    {
        try
        {
            var json = JsonConvert.SerializeObject(Config, Formatting.Indented);

            // 1. Save to User AppData
            if (!string.IsNullOrEmpty(ConfigPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
                File.WriteAllText(ConfigPath, json);
            }

            // 2. Save to Machine-Wide ProgramData (for resilience across upgrades and multi-user contexts)
            if (!string.IsNullOrEmpty(CommonConfigPath))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(CommonConfigPath)!);
                    File.WriteAllText(CommonConfigPath, json);
                }
                catch { /* Non-admin write to ProgramData */ }
            }

            // 3. Persist core paths in Windows Registry for permanent survival across MSI updates
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\PharmaDocShare");
                if (key != null)
                {
                    key.SetValue("DatabasePath", Config.Server?.DatabasePath ?? string.Empty);
                    key.SetValue("StoragePath", Config.Server?.StoragePath ?? string.Empty);
                    key.SetValue("BackupPath", Config.Server?.BackupPath ?? string.Empty);
                    key.SetValue("AppMode", Config.AppMode ?? "Server");
                    key.SetValue("IsConfigured", Config.IsConfigured ? 1 : 0);
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to save config");
        }
    }

    private static AppConfig CreateDefaultConfig()
    {
        return new AppConfig
        {
            AppMode = "Setup",
            IsConfigured = false,
            Server = new ServerConfig
            {
                ListenPort = 9845,
                ListenAddress = "0.0.0.0",
                MaxConnections = 100,
                StoragePath = Path.Combine(AppDataPath, "Storage"),
                DatabasePath = Path.Combine(AppDataPath, "pharma.db"),
                BackupPath = Path.Combine(AppDataPath, "Backups"),
                MaxFileVersions = 10,
                LogRetentionDays = 365,
                EnableIPWhitelist = false,
                AllowedIPs = [],
                MaxFailedLogins = 5,
                LockoutMinutes = 30,
                AutoBackupEnabled = true,
                AutoBackupIntervalHours = 24
            },
            Client = new ClientConfig
            {
                ServerAddress = "",
                ServerPort = 9845,
                CachePath = Path.Combine(AppDataPath, "Cache"),
                MaxCacheSizeMB = 2048,
                AutoSyncIntervalSeconds = 5,
                EnableOfflineMode = true,
                FileSaveDebounceMs = 2000,
                RememberCredentials = true
            },
            Security = new SecurityConfig
            {
                CertificatePath = Path.Combine(AppDataPath, "certs", "server.pfx"),
                CertificatePassword = "",
                Enable2FA = false,
                SessionTimeoutMinutes = 480,
                MinPasswordLength = 8,
                RequireSpecialChar = true,
                RequireUpperCase = true
            },
            Transfer = new TransferConfig
            {
                ChunkSizeBytes = 65536,
                MaxBandwidthMbps = 0,
                EnableCompression = true,
                EnableDeltaSync = true,
                MaxConcurrentTransfers = 4
            },
            Logging = new LoggingConfig
            {
                LogLevel = "Information",
                LogPath = Path.Combine(AppDataPath, "Logs"),
                MaxLogFileSizeMB = 50,
                RetainedFileCount = 30
            }
        };
    }

    public static string CreateCrashReportFile(Exception ex, string context)
    {
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("================================================================================");
            sb.AppendLine("                     DOCSHARE - DIAGNOSTIC CRASH REPORT                        ");
            sb.AppendLine("================================================================================");
            sb.AppendLine($"Timestamp (Local) : {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"Timestamp (UTC)   : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}");
            sb.AppendLine($"Context           : {context}");
            sb.AppendLine($"App Version       : {Assembly.GetExecutingAssembly().GetName().Version}");
            sb.AppendLine($"OS Version        : {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")})");
            sb.AppendLine($".NET Runtime      : {Environment.Version}");
            sb.AppendLine($"Machine Name      : {Environment.MachineName}");
            sb.AppendLine($"User Domain/Name  : {Environment.UserDomainName}\\{Environment.UserName}");
            sb.AppendLine($"Working Directory : {Environment.CurrentDirectory}");
            sb.AppendLine("================================================================================");
            sb.AppendLine("EXCEPTION SUMMARY");
            sb.AppendLine("================================================================================");
            sb.AppendLine($"Type              : {ex.GetType().FullName}");
            sb.AppendLine($"Message           : {ex.Message}");
            sb.AppendLine($"HResult           : 0x{ex.HResult:X8}");
            sb.AppendLine($"Source            : {ex.Source}");
            sb.AppendLine($"TargetSite        : {ex.TargetSite}");
            sb.AppendLine();

            int level = 1;
            var inner = ex.InnerException;
            while (inner != null)
            {
                sb.AppendLine($"--- INNER EXCEPTION (Level {level}) ---");
                sb.AppendLine($"Type    : {inner.GetType().FullName}");
                sb.AppendLine($"Message : {inner.Message}");
                sb.AppendLine($"HResult : 0x{inner.HResult:X8}");
                sb.AppendLine($"Source  : {inner.Source}");
                sb.AppendLine($"Site    : {inner.TargetSite}");
                if (inner is System.Windows.Markup.XamlParseException xamlEx)
                {
                    sb.AppendLine($"Line/Pos: Line {xamlEx.LineNumber}, Position {xamlEx.LinePosition}");
                }
                sb.AppendLine();
                inner = inner.InnerException;
                level++;
            }

            sb.AppendLine("================================================================================");
            sb.AppendLine("STACK TRACE");
            sb.AppendLine("================================================================================");
            sb.AppendLine(ex.ToString());
            sb.AppendLine("================================================================================");

            string reportContent = sb.ToString();

            // Destination 1: %LOCALAPPDATA%\PharmaDocShare\CrashReports
            string appDataCrashDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PharmaDocShare",
                "CrashReports");
            Directory.CreateDirectory(appDataCrashDir);
            string fileName = $"CrashReport_{DateTime.Now:yyyyMMdd_HHmmss}.log";
            string primaryFilePath = Path.Combine(appDataCrashDir, fileName);
            File.WriteAllText(primaryFilePath, reportContent, Encoding.UTF8);

            // Destination 2: Also write to Desktop for immediate one-click user access
            try
            {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (Directory.Exists(desktopDir))
                {
                    string desktopFilePath = Path.Combine(desktopDir, fileName);
                    File.WriteAllText(desktopFilePath, reportContent, Encoding.UTF8);
                    return desktopFilePath;
                }
            }
            catch { }

            return primaryFilePath;
        }
        catch (Exception reportEx)
        {
            Log.Error(reportEx, "Failed to write diagnostic crash report file");
            return "Could not create crash log file.";
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Fatal(e.Exception, "Unhandled UI exception");

        string reportPath = CreateCrashReportFile(e.Exception, "DispatcherUnhandledException (UI Thread)");

        // Extract root cause message from deepest inner exception
        string rootCauseMessage = e.Exception.Message;
        var cur = e.Exception.InnerException;
        while (cur != null)
        {
            if (!string.IsNullOrWhiteSpace(cur.Message)) rootCauseMessage = cur.Message;
            cur = cur.InnerException;
        }

        try
        {
            Clipboard.SetText($"DocShare Error Report:\n{e.Exception.GetType().Name}: {rootCauseMessage}\nLog File: {reportPath}");
        }
        catch { }

        ModernMessageBox.Show(
            $"⚠️ An unexpected error occurred:\n\n" +
            $"• Details: {rootCauseMessage}\n\n" +
            $"📁 Diagnostic log file created at:\n{reportPath}\n\n" +
            $"(Error details and log path have been automatically copied to your clipboard.)",
            "DocShare - Error Detected",
            MessageBoxButton.OK,
            MessageBoxImage.Error);

        e.Handled = true;
    }

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            Log.Fatal(ex, "Unhandled domain exception");
            CreateCrashReportFile(ex, "AppDomain.CurrentDomain.UnhandledException");
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Error(e.Exception, "Unobserved task exception");
        CreateCrashReportFile(e.Exception, "TaskScheduler.UnobservedTaskException");
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        try { _singleInstanceMutex?.Dispose(); } catch { }
        try { _singleInstanceEvent?.Dispose(); } catch { }
        Log.Information("PharmaDocShare shutting down");
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}

