namespace PharmaDocShare.Core.Models;

/// <summary>
/// Strongly-typed application configuration matching appsettings.json.
/// </summary>
public sealed class AppConfig
{
    /// <summary>Runtime application mode: "Server", "Client", or "Setup".</summary>
    public string AppMode { get; set; } = "Setup";

    /// <summary>Whether initial setup and database installation has been completed.</summary>
    public bool IsConfigured { get; set; } = false;

    /// <summary>Server-side network and storage configuration.</summary>
    public ServerConfig Server { get; set; } = new();

    /// <summary>Client-side connection configuration.</summary>
    public ClientConfig Client { get; set; } = new();

    /// <summary>Security and authentication settings.</summary>
    public SecurityConfig Security { get; set; } = new();

    /// <summary>File transfer tuning parameters.</summary>
    public TransferConfig Transfer { get; set; } = new();

    /// <summary>Logging configuration.</summary>
    public LoggingConfig Logging { get; set; } = new();

    /// <summary>Optional GitHub repository ("owner/repo") for automatic app update checks.</summary>
    public string GitHubUpdateRepo { get; set; } = string.Empty;
}

/// <summary>
/// Server-specific configuration section.
/// </summary>
public sealed class ServerConfig
{
    /// <summary>IP address or hostname to listen on.</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    /// <summary>TCP port to listen on.</summary>
    public int Port { get; set; } = 9845;

    /// <summary>Alias for Port for compatibility.</summary>
    public int ListenPort { get => Port; set => Port = value; }

    /// <summary>Maximum concurrent client connections.</summary>
    public int MaxConnections { get; set; } = 100;

    /// <summary>Root path for file storage on disk.</summary>
    public string StoragePath { get; set; } = "Storage";

    /// <summary>
    /// Additional HDD drive paths for multi-disk storage pool (e.g. ["D:\\PharmaStorage", "E:\\PharmaStorage2"]).
    /// When the primary HDD is full, the server automatically spills over and stores new files/versions on the next available HDD.
    /// </summary>
    public List<string> AdditionalStoragePaths { get; set; } = [];

    /// <summary>
    /// Minimum free disk space threshold in Megabytes before automatically spilling over to another HDD (default: 1024 MB / 1 GB).
    /// </summary>
    public long MinFreeSpaceThresholdMb { get; set; } = 1024;

    /// <summary>Path to the SQLite database file.</summary>
    public string DatabasePath { get; set; } = "pharma_docshare.db";

    /// <summary>Path for backup archives.</summary>
    public string BackupPath { get; set; } = "Backups";

    /// <summary>Path to the TLS certificate (.pfx) file.</summary>
    public string CertificatePath { get; set; } = "certs/server.pfx";

    /// <summary>Password for the TLS certificate.</summary>
    public string CertificatePassword { get; set; } = "";

    /// <summary>Server display name shown to clients.</summary>
    public string ServerName { get; set; } = "DocShare Server";

    /// <summary>Number of file versions to keep per file.</summary>
    public int MaxVersionsPerFile { get; set; } = 10;

    /// <summary>Alias for MaxVersionsPerFile.</summary>
    public int MaxFileVersions { get => MaxVersionsPerFile; set => MaxVersionsPerFile = value; }

    /// <summary>Audit log retention period in days.</summary>
    public int AuditRetentionDays { get; set; } = 365;

    /// <summary>Alias for AuditRetentionDays.</summary>
    public int LogRetentionDays { get => AuditRetentionDays; set => AuditRetentionDays = value; }

    /// <summary>Auto-backup retention period in days.</summary>
    public int BackupRetentionDays { get; set; } = 365;

    /// <summary>IP Whitelist.</summary>
    public bool EnableIPWhitelist { get; set; }
    public List<string> AllowedIPs { get; set; } = [];

    public int MaxFailedLogins { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 30;
    public bool AutoBackupEnabled { get; set; } = true;
    public int AutoBackupIntervalHours { get; set; } = 24;
    public string BackupMorningTime { get; set; } = "10:00";
    public string BackupEveningTime { get; set; } = "18:00";

    /// <summary>Workstation auto-lock idle timeout in minutes (0 = disabled, default = 15).</summary>
    public int AutoLockMinutes { get; set; } = 15;
}

/// <summary>
/// Client-specific configuration section.
/// </summary>
public sealed class ClientConfig
{
    /// <summary>Server hostname or IP to connect to.</summary>
    public string ServerHost { get; set; } = "127.0.0.1";

    /// <summary>Alias for ServerHost.</summary>
    public string ServerAddress { get => ServerHost; set => ServerHost = value; }

    /// <summary>Server port to connect to.</summary>
    public int ServerPort { get; set; } = 9845;

    /// <summary>Whether to validate the server's TLS certificate.</summary>
    public bool ValidateCertificate { get; set; } = false;

    /// <summary>Connection timeout in seconds.</summary>
    public int ConnectionTimeoutSeconds { get; set; } = 30;

    /// <summary>Local cache/download directory path.</summary>
    public string CachePath { get; set; } = "Cache";

    public int MaxCacheSizeMB { get; set; } = 2048;
    public int AutoSyncIntervalSeconds { get; set; } = 5;
    public bool EnableOfflineMode { get; set; } = true;
    public int FileSaveDebounceMs { get; set; } = 2000;
    public bool RememberCredentials { get; set; } = true;

    /// <summary>Whether to automatically reconnect on disconnect.</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>Delay between reconnection attempts in seconds.</summary>
    public int ReconnectDelaySeconds { get; set; } = 5;

    /// <summary>Maximum number of reconnection attempts.</summary>
    public int MaxReconnectAttempts { get; set; } = 10;
}

/// <summary>
/// Security and authentication configuration section.
/// </summary>
public sealed class SecurityConfig
{
    public string CertificatePath { get; set; } = "certs/server.pfx";
    public string CertificatePassword { get; set; } = "";

    /// <summary>Session timeout in minutes.</summary>
    public int SessionTimeoutMinutes { get; set; } = 480; // 8 hours

    /// <summary>Maximum concurrent sessions per user.</summary>
    public int MaxSessionsPerUser { get; set; } = 3;

    /// <summary>Number of failed login attempts before account lockout.</summary>
    public int MaxFailedLoginAttempts { get; set; } = 5;

    /// <summary>Account lockout duration in minutes.</summary>
    public int LockoutDurationMinutes { get; set; } = 30;

    /// <summary>Minimum password length.</summary>
    public int MinPasswordLength { get; set; } = 8;

    /// <summary>Whether passwords must contain uppercase characters.</summary>
    public bool RequireUppercase { get; set; } = true;
    public bool RequireUpperCase { get => RequireUppercase; set => RequireUppercase = value; }

    /// <summary>Whether passwords must contain special characters.</summary>
    public bool RequireSpecialCharacter { get; set; } = true;
    public bool RequireSpecialChar { get => RequireSpecialCharacter; set => RequireSpecialCharacter = value; }

    /// <summary>Whether to require 2FA for admin accounts.</summary>
    public bool Enable2FA { get; set; }

    /// <summary>AES-256 encryption key for file-at-rest encryption (base64).</summary>
    public string EncryptionKey { get; set; } = "PharmaDocShare-Default-Secure-MasterKey-2026!";

    /// <summary>Whether to encrypt files at rest.</summary>
    public bool EncryptFilesAtRest { get; set; } = true;
}

/// <summary>
/// File transfer tuning configuration section.
/// </summary>
public sealed class TransferConfig
{
    /// <summary>Size of each data chunk in bytes.</summary>
    public int ChunkSize { get; set; } = 65536; // 64 KB
    public int ChunkSizeBytes { get => ChunkSize; set => ChunkSize = value; }

    public int MaxBandwidthMbps { get; set; } = 0;

    /// <summary>Maximum file size allowed for upload in bytes.</summary>
    public long MaxFileSize { get; set; } = 2_147_483_648; // 2 GB

    /// <summary>Whether to compress data during transfer.</summary>
    public bool EnableCompression { get; set; } = true;
    public bool EnableDeltaSync { get; set; } = true;

    /// <summary>Heartbeat interval in seconds.</summary>
    public int HeartbeatIntervalSeconds { get; set; } = 30;

    /// <summary>Number of missed heartbeats before disconnecting.</summary>
    public int MissedHeartbeatsBeforeDisconnect { get; set; } = 3;

    /// <summary>Maximum number of concurrent transfers per client.</summary>
    public int MaxConcurrentTransfers { get; set; } = 5;
}

/// <summary>
/// Logging configuration section.
/// </summary>
public sealed class LoggingConfig
{
    public string LogLevel { get; set; } = "Information";
    public string MinimumLevel { get => LogLevel; set => LogLevel = value; }

    public string LogPath { get; set; } = "Logs";
    public string LogDirectory { get => LogPath; set => LogPath = value; }

    public int MaxLogFileSizeMB { get; set; } = 50;
    public int MaxFileSizeMB { get => MaxLogFileSizeMB; set => MaxLogFileSizeMB = value; }

    public int RetainedFileCount { get; set; } = 30;

    public bool EnableConsoleLogging { get; set; } = true;
    public bool EnableFileLogging { get; set; } = true;
}
