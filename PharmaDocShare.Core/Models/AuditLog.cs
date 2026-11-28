namespace PharmaDocShare.Core.Models;

/// <summary>
/// Immutable audit trail entry for compliance and security tracking.
/// </summary>
public sealed class AuditLog
{
    /// <summary>Unique log entry identifier.</summary>
    public long Id { get; set; }

    /// <summary>User who performed the action.</summary>
    public int UserId { get; set; }

    /// <summary>Username captured at the time of the action (denormalized for durability).</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Type of action performed.</summary>
    public AuditAction Action { get; set; }

    /// <summary>Type of resource affected (e.g., "File", "Folder", "User").</summary>
    public string ResourceType { get; set; } = string.Empty;

    /// <summary>Identifier of the affected resource.</summary>
    public int ResourceId { get; set; }

    /// <summary>Friendly name of the affected resource.</summary>
    public string? ResourceName { get; set; }

    /// <summary>Full path location of the resource (e.g., "/Company Documents/QC/report.pdf").</summary>
    public string? ResourcePath { get; set; }

    /// <summary>Optional details / JSON context about the action.</summary>
    public string? Details { get; set; }

    /// <summary>IP address of the client that initiated the action.</summary>
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>Device / machine name of the client.</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>UTC timestamp when the action occurred.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Enumerates all auditable actions within the system.
/// </summary>
public enum AuditAction
{
    /// <summary>Successful user login.</summary>
    Login = 0,

    /// <summary>User logout.</summary>
    Logout = 1,

    /// <summary>Failed login attempt.</summary>
    LoginFailed = 2,

    /// <summary>File opened / viewed.</summary>
    FileOpen = 10,

    /// <summary>File uploaded.</summary>
    FileUpload = 11,

    /// <summary>File downloaded.</summary>
    FileDownload = 12,

    /// <summary>File edited / new version uploaded.</summary>
    FileEdit = 13,

    /// <summary>File deleted.</summary>
    FileDelete = 14,

    /// <summary>File locked for editing.</summary>
    FileLock = 15,

    /// <summary>File unlocked.</summary>
    FileUnlock = 16,

    /// <summary>Folder created.</summary>
    FolderCreate = 20,

    /// <summary>Folder deleted.</summary>
    FolderDelete = 21,

    /// <summary>Permission changed on a resource.</summary>
    PermissionChange = 30,

    /// <summary>User account created.</summary>
    UserCreate = 40,

    /// <summary>User account edited.</summary>
    UserEdit = 41,

    /// <summary>User account deleted (deactivated).</summary>
    UserDelete = 42,

    /// <summary>Group created.</summary>
    GroupCreate = 50,

    /// <summary>Group edited.</summary>
    GroupEdit = 51,

    /// <summary>Group deleted.</summary>
    GroupDelete = 52,

    /// <summary>System settings changed.</summary>
    SettingsChange = 60,

    /// <summary>Backup created.</summary>
    BackupCreate = 70,

    /// <summary>Backup restored.</summary>
    BackupRestore = 71,

    /// <summary>File shared with another user.</summary>
    FileShare = 80,

    /// <summary>File moved to a different folder.</summary>
    FileMove = 17,

    /// <summary>File renamed.</summary>
    FileRename = 18
}
