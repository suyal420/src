using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Protocol;

#region Secure Tunnel Handshake Messages

/// <summary>Server→Client: challenge nonce and ECDH P-384 public key sent immediately after TLS handshake.</summary>
public sealed class TunnelHello
{
    /// <summary>32-byte cryptographically random nonce (Base64-encoded for JSON transport).</summary>
    public string Nonce { get; set; } = string.Empty;

    /// <summary>Ephemeral ECDH P-384 public key from server (Base64 SPKI format).</summary>
    public string ServerPublicKey { get; set; } = string.Empty;

    /// <summary>32-byte cryptographically random session salt for HKDF key derivation.</summary>
    public string SessionSalt { get; set; } = string.Empty;

    /// <summary>Server application version for compatibility check.</summary>
    public string ServerVersion { get; set; } = "2.0";
}

/// <summary>Client→Server: HMAC-SHA256 response and Client ECDH P-384 public key.</summary>
public sealed class TunnelAck
{
    /// <summary>HMAC-SHA256(nonce, AppSecret) — Base64-encoded.</summary>
    public string HmacResponse { get; set; } = string.Empty;

    /// <summary>Ephemeral ECDH P-384 public key from client (Base64 SPKI format).</summary>
    public string ClientPublicKey { get; set; } = string.Empty;

    /// <summary>Client application version.</summary>
    public string ClientVersion { get; set; } = "2.0";

    /// <summary>Machine or computer name of the connecting client.</summary>
    public string DeviceName { get; set; } = Environment.MachineName;
}

/// <summary>Server→Client: tunnel is now established; client may send AUTH_LOGIN.</summary>
public sealed class TunnelOk
{
    public string Message { get; set; } = "Secure tunnel established with E2E AES-256-GCM encryption.";
}

/// <summary>Server→Client: challenge verification failed; connection will be dropped.</summary>
public sealed class TunnelReject
{
    public string Reason { get; set; } = "Authentication challenge failed.";
}

#endregion

#region Authentication Messages

/// <summary>Client sends credentials to authenticate.</summary>
public sealed class LoginRequest
{
    /// <summary>Username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Plain-text password (encrypted in transit via TLS).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Client workstation / PC machine name.</summary>
    public string DeviceName { get; set; } = string.Empty;
}

/// <summary>Server responds with authentication result.</summary>
public sealed class LoginResponse
{
    /// <summary>Whether authentication succeeded.</summary>
    public bool Success { get; set; }

    /// <summary>Session token issued on success.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Authenticated user ID.</summary>
    public int UserId { get; set; }

    /// <summary>Display name of the authenticated user.</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>Role of the authenticated user.</summary>
    public UserRole Role { get; set; }

    /// <summary>Whether the user must complete 2FA before the session is fully active.</summary>
    public bool Requires2FA { get; set; }

    /// <summary>Workstation auto-lock idle timeout in minutes (0 = disabled).</summary>
    public int AutoLockMinutes { get; set; } = 15;

    /// <summary>Whether password has expired (> 90 days) and must be changed.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Previous login timestamp (UTC) before this login.</summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>UTC timestamp when the server started (for session/uptime display).</summary>
    public DateTime ServerStartTimeUtc { get; set; }

    /// <summary>Server application version (e.g. 2.0.2611.67) for client update notice.</summary>
    public string ServerVersion { get; set; } = string.Empty;

    /// <summary>Error message on failure.</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>Client sends TOTP code for 2FA verification.</summary>
public sealed class TwoFactorRequest
{
    /// <summary>Session token from the initial login response.</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Six-digit TOTP code from the authenticator app.</summary>
    public string TotpCode { get; set; } = string.Empty;
}

#endregion

#region Directory Messages

/// <summary>Client requests the contents of a directory.</summary>
public sealed class DirectoryListRequest
{
    /// <summary>Virtual path of the directory to list (e.g., "/Company Documents").</summary>
    public string Path { get; set; } = string.Empty;
}

/// <summary>Summary information about a folder for directory listings.</summary>
public sealed class FolderInfo
{
    /// <summary>Folder identifier.</summary>
    public int Id { get; set; }

    /// <summary>Parent folder identifier.</summary>
    public int? ParentId { get; set; }

    /// <summary>Folder display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Full virtual path.</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>Whether this is a system folder.</summary>
    public bool IsSystem { get; set; }

    /// <summary>Whether access to this folder is locked/restricted for the user.</summary>
    public bool IsLocked { get; set; }

    /// <summary>Whether the current user has write/upload permissions.</summary>
    public bool CanWrite { get; set; } = true;

    /// <summary>Whether the current user has delete permissions.</summary>
    public bool CanDelete { get; set; } = true;

    /// <summary>Count of active files + direct subfolders inside this folder.</summary>
    public int ItemCount { get; set; }

    /// <summary>Total size in bytes of active files directly inside this folder.</summary>
    public long TotalSizeBytes { get; set; }
}

/// <summary>Client requests complete directory tree of accessible folders.</summary>
public sealed class GetFolderTreeRequest
{
}

/// <summary>Server response containing complete accessible folder tree.</summary>
public sealed class FolderTreeResponse
{
    public List<FolderInfo> Folders { get; set; } = [];
}

/// <summary>Summary information about a file for directory listings.</summary>
public sealed class FileInfo
{
    /// <summary>File identifier.</summary>
    public int Id { get; set; }

    /// <summary>File name.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>File size in bytes.</summary>
    public long FileSize { get; set; }

    /// <summary>Current version number.</summary>
    public int CurrentVersion { get; set; }

    /// <summary>Whether this file was restored/rolled back to an earlier version.</summary>
    public bool IsRestored { get; set; }

    /// <summary>MIME type.</summary>
    public string MimeType { get; set; } = string.Empty;

    /// <summary>Document category.</summary>
    public DocumentCategory Category { get; set; }

    /// <summary>Whether the file is locked.</summary>
    public bool IsLocked { get; set; }

    /// <summary>Username of the lock holder, if locked.</summary>
    public string? LockedByUsername { get; set; }

    /// <summary>Last modification timestamp.</summary>
    public DateTime ModifiedAt { get; set; }

    /// <summary>Name of the user who uploaded the file.</summary>
    public string UploadedBy { get; set; } = string.Empty;

    /// <summary>Name of the user who last modified or restored the file.</summary>
    public string? LastModifiedBy { get; set; }

    /// <summary>Optional expiry date after which document is expired/invalid.</summary>
    public DateTime? ExpiryDate { get; set; }

    /// <summary>Optional periodic review date for SOP / regulatory compliance.</summary>
    public DateTime? ReviewDate { get; set; }

    /// <summary>Whether this file is marked as favorite / pinned.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>Inline comments or notes summary.</summary>
    public string? Notes { get; set; }

    /// <summary>Whether this item is in the recycle bin.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>Timestamp when file was moved to trash.</summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>Relative or display folder path where this file resides (populated in search results).</summary>
    public string? FolderPath { get; set; }

    /// <summary>Comma-separated document tags (e.g. #Urgent,#Approved,#AuditReady).</summary>
    public string? Tags { get; set; }
}

/// <summary>Server responds with directory contents.</summary>
public sealed class DirectoryListResponse
{
    /// <summary>Database ID of the current folder.</summary>
    public int FolderId { get; set; }

    /// <summary>The path that was listed.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Parent folder path for navigating up.</summary>
    public string ParentPath { get; set; } = string.Empty;

    /// <summary>Whether the requesting user has Write permission in this current folder.</summary>
    public bool CanWrite { get; set; } = true;

    /// <summary>Whether the requesting user has Delete permission in this current folder.</summary>
    public bool CanDelete { get; set; } = false;

    /// <summary>Persistent top-level department workspaces.</summary>
    public List<FolderInfo> Workspaces { get; set; } = [];

    /// <summary>Subfolders within the directory.</summary>
    public List<FolderInfo> Folders { get; set; } = [];

    /// <summary>Files within the directory.</summary>
    public List<FileInfo> Files { get; set; } = [];

    /// <summary>Workstation auto-lock idle timeout in minutes (0 = disabled).</summary>
    public int AutoLockMinutes { get; set; } = 15;
}

/// <summary>Client requests creation of a new directory.</summary>
public sealed class CreateDirectoryRequest
{
    /// <summary>Parent folder path.</summary>
    public string ParentPath { get; set; } = string.Empty;

    /// <summary>Name of the new directory.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>Client requests renaming/updating of a directory.</summary>
public sealed class RenameDirectoryRequest
{
    /// <summary>Folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>Old full path of the folder.</summary>
    public string OldPath { get; set; } = string.Empty;

    /// <summary>New name for the folder.</summary>
    public string NewName { get; set; } = string.Empty;
}

/// <summary>Client requests deletion of a directory.</summary>
public sealed class DeleteDirectoryRequest
{
    /// <summary>Path of the directory to delete.</summary>
    public string Path { get; set; } = string.Empty;
}

#endregion

#region File Transfer Messages

/// <summary>Client requests a file download.</summary>
public sealed class FileDownloadRequest
{
    /// <summary>File identifier to download.</summary>
    public int FileId { get; set; }

    /// <summary>Optional path-based lookup alternative.</summary>
    public string? Path { get; set; }

    /// <summary>Optional specific version number to download. When omitted or 0, active version is downloaded.</summary>
    public int? VersionNumber { get; set; }
}

/// <summary>Client initiates a file upload.</summary>
public sealed class FileUploadStartRequest
{
    /// <summary>Existing file identifier if modifying/updating an existing file (0 for new file).</summary>
    public int FileId { get; set; }

    /// <summary>Target folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>Name of the file being uploaded.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>Total size of the file in bytes.</summary>
    public long FileSize { get; set; }

    /// <summary>SHA-256 hash of the complete file for integrity verification.</summary>
    public string FileHash { get; set; } = string.Empty;
}

/// <summary>Server responds to a file upload start request.</summary>
public sealed class FileUploadStartResponse
{
    /// <summary>Transfer session identifier for subsequent chunks.</summary>
    public string TransferId { get; set; } = string.Empty;

    /// <summary>Whether the server accepted the upload request.</summary>
    public bool Accepted { get; set; }

    /// <summary>Error message if the upload was rejected.</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>A chunk of file data during transfer (upload or download).</summary>
public sealed class FileChunkData
{
    /// <summary>Transfer session identifier.</summary>
    public string TransferId { get; set; } = string.Empty;

    /// <summary>Zero-based index of this chunk.</summary>
    public int ChunkIndex { get; set; }

    /// <summary>Chunk data bytes (base64 encoded in JSON).</summary>
    public byte[] Data { get; set; } = [];

    /// <summary>Whether this is the final chunk of the transfer.</summary>
    public bool IsLastChunk { get; set; }
}

/// <summary>Client requests a file lock or unlock.</summary>
public sealed class FileLockRequest
{
    /// <summary>File identifier.</summary>
    public int FileId { get; set; }

    /// <summary>True to acquire lock, false to release.</summary>
    public bool Lock { get; set; }
}

/// <summary>Server responds to a lock/unlock request.</summary>
public sealed class FileLockResponse
{
    /// <summary>Whether the operation succeeded.</summary>
    public bool Success { get; set; }

    /// <summary>Username of the current lock holder (if locked by another user).</summary>
    public string? LockedBy { get; set; }

    /// <summary>Workstation auto-lock idle timeout in minutes (0 = disabled).</summary>
    public int AutoLockMinutes { get; set; } = 15;

    /// <summary>Whether password has expired (> 90 days) and must be changed.</summary>
    public bool MustChangePassword { get; set; }

    /// <summary>Previous login timestamp (UTC) before this login.</summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>UTC timestamp when the server started (for session/uptime display).</summary>
    public DateTime ServerStartTimeUtc { get; set; }

    /// <summary>Server application version (e.g. 2.0.2611.67) for client update notice.</summary>
    public string ServerVersion { get; set; } = string.Empty;

    /// <summary>Error message on failure.</summary>
    public string? ErrorMessage { get; set; }
}

/// <summary>Server sends detailed file information.</summary>
public sealed class FileInfoResponse
{
    /// <summary>File identifier.</summary>
    public int Id { get; set; }

    /// <summary>Parent folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>File name.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>SHA-256 hash.</summary>
    public string FileHash { get; set; } = string.Empty;

    /// <summary>File size in bytes.</summary>
    public long FileSize { get; set; }

    /// <summary>MIME type.</summary>
    public string MimeType { get; set; } = string.Empty;

    /// <summary>Current version number.</summary>
    public int CurrentVersion { get; set; }

    /// <summary>Whether this file was restored/rolled back to an earlier version.</summary>
    public bool IsRestored { get; set; }

    /// <summary>Upload user ID.</summary>
    public int UploadedByUserId { get; set; }

    /// <summary>Creation timestamp.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Last modification timestamp.</summary>
    public DateTime ModifiedAt { get; set; }

    /// <summary>Expiry date.</summary>
    public DateTime? ExpiryDate { get; set; }

    /// <summary>Periodic review date.</summary>
    public DateTime? ReviewDate { get; set; }

    /// <summary>Whether the file is locked.</summary>
    public bool IsLocked { get; set; }

    /// <summary>Lock holder user ID.</summary>
    public int? LockedByUserId { get; set; }

    /// <summary>Lock timestamp.</summary>
    public DateTime? LockedAt { get; set; }

    /// <summary>Compliance tags.</summary>
    public string? ComplianceTags { get; set; }

    /// <summary>Document category.</summary>
    public DocumentCategory Category { get; set; }
}

/// <summary>Client requests document duplication.</summary>
public sealed class FileDuplicateRequest
{
    /// <summary>Original file identifier.</summary>
    public int FileId { get; set; }

    /// <summary>Optional custom name for the copy.</summary>
    public string? NewFileName { get; set; }
}

/// <summary>Client requests renaming an existing document.</summary>
public sealed class FileRenameRequest
{
    /// <summary>File identifier.</summary>
    public int FileId { get; set; }

    /// <summary>New file name.</summary>
    public string NewFileName { get; set; } = string.Empty;
}

/// <summary>Client requests creation of a new document template.</summary>
public sealed class CreateNewFileRequest
{
    /// <summary>Target folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>File name with extension.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>File extension type ("docx", "xlsx", "pptx", "txt").</summary>
    public string FileType { get; set; } = "docx";
}

/// <summary>Client requests sharing a file with other colleagues.</summary>
public sealed class FileShareRequest
{
    public int FileId { get; set; }
    public List<int> TargetUserIds { get; set; } = [];
    public string? ShareNote { get; set; }
}

/// <summary>Response after sharing a file.</summary>
public sealed class FileShareResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int SharedCount { get; set; }
}

#endregion

#region Permission Messages

/// <summary>Client sets or modifies permissions on a folder.</summary>
public sealed class PermissionRequest
{
    /// <summary>Target folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>User to grant/revoke permissions for (mutually exclusive with GroupId).</summary>
    public int? UserId { get; set; }

    /// <summary>Group to grant/revoke permissions for (mutually exclusive with UserId).</summary>
    public int? GroupId { get; set; }

    /// <summary>Permission flags to set.</summary>
    public PermissionFlags Flags { get; set; }
}

/// <summary>Server responds with folder permission settings per user.</summary>
public sealed class FolderPermissionsResponse
{
    public int FolderId { get; set; }
    public string FolderName { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public List<FolderUserPermissionDto> UserPermissions { get; set; } = [];
}

/// <summary>Permission settings for an individual user on a folder.</summary>
public sealed class FolderUserPermissionDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public UserRole Role { get; set; }
    public bool CanRead { get; set; }
    public bool CanWrite { get; set; }
    public bool CanDelete { get; set; }
    public bool CanShare { get; set; }
}

#endregion

#region User & Group Management Messages

/// <summary>DTO representing a user without sensitive fields like password hash.</summary>
public sealed class UserDto
{
    /// <summary>User identifier.</summary>
    public int Id { get; set; }

    /// <summary>Username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Display name.</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>Email address.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>User role.</summary>
    public UserRole Role { get; set; }

    /// <summary>Department.</summary>
    public string Department { get; set; } = string.Empty;

    /// <summary>Whether the account is active.</summary>
    public bool IsActive { get; set; }

    /// <summary>Whether the account has been reviewed and approved by an administrator.</summary>
    public bool IsApproved { get; set; }

    /// <summary>Whether 2FA is enabled.</summary>
    public bool Is2FAEnabled { get; set; }

    /// <summary>Account creation timestamp.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Last login timestamp.</summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>Whether the account is locked out.</summary>
    public bool IsLockedOut { get; set; }

    /// <summary>When password was last changed.</summary>
    public DateTime? PasswordChangedAt { get; set; }

    /// <summary>Whether the password has expired (> 90 days).</summary>
    public bool IsPasswordExpired { get; set; }
}

/// <summary>Server responds with a list of users.</summary>
public sealed class UserListResponse
{
    /// <summary>List of user DTOs (no password hashes).</summary>
    public List<UserDto> Users { get; set; } = [];
}

/// <summary>Client requests user creation.</summary>
public sealed class UserCreateRequest
{
    /// <summary>Login username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Initial password (plain-text, hashed server-side).</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Display name.</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>Email address.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Assigned role.</summary>
    public UserRole Role { get; set; }

    /// <summary>Department.</summary>
    public string Department { get; set; } = string.Empty;
}

/// <summary>Public client requests user self-registration.</summary>
public sealed class UserSignUpRequest
{
    /// <summary>Desired username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Plain-text password.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Full display name.</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>Contact email address.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Company department.</summary>
    public string Department { get; set; } = string.Empty;
}

/// <summary>Administrator approves, denies, or configures a user registration.</summary>
public sealed class UserApprovalRequest
{
    /// <summary>Identifier of the user being reviewed.</summary>
    public int UserId { get; set; }

    /// <summary>True to approve; false to deny/reject.</summary>
    public bool Approve { get; set; }

    /// <summary>Role assigned upon approval.</summary>
    public UserRole AssignedRole { get; set; } = UserRole.Staff;

    /// <summary>Optional updated department assignment.</summary>
    public string? AssignedDepartment { get; set; }
}

/// <summary>Administrator updates user status, role, department, or resets password.</summary>
public sealed class UserUpdateRequest
{
    /// <summary>Identifier of the user to update.</summary>
    public int UserId { get; set; }

    /// <summary>Optional new active state (true = active, false = disabled).</summary>
    public bool? IsActive { get; set; }

    /// <summary>Optional new role.</summary>
    public UserRole? Role { get; set; }

    /// <summary>Optional new department.</summary>
    public string? Department { get; set; }

    /// <summary>Optional new plain-text password to set (will be hashed server-side).</summary>
    public string? NewPassword { get; set; }
}

/// <summary>Administrator permanently deletes a registered user account.</summary>
public sealed class UserDeleteRequest
{
    /// <summary>Identifier of the user to delete.</summary>
    public int UserId { get; set; }
}

#endregion

#region Audit Log Messages

/// <summary>Client queries audit logs with filters and pagination.</summary>
public sealed class LogQueryRequest
{
    /// <summary>Filter: start of date range (UTC).</summary>
    public DateTime? StartDate { get; set; }

    /// <summary>Filter: end of date range (UTC).</summary>
    public DateTime? EndDate { get; set; }

    /// <summary>Filter: specific user ID.</summary>
    public int? UserId { get; set; }

    /// <summary>Filter: specific action type.</summary>
    public AuditAction? Action { get; set; }

    /// <summary>Filter: resource type (e.g., "File", "Folder").</summary>
    public string? ResourceType { get; set; }

    /// <summary>Page number (1-based).</summary>
    public int Page { get; set; } = 1;

    /// <summary>Number of records per page.</summary>
    public int PageSize { get; set; } = 50;
}

/// <summary>DTO for a single audit log entry.</summary>
public sealed class AuditLogDto
{
    /// <summary>Log entry identifier.</summary>
    public long Id { get; set; }

    /// <summary>User who performed the action.</summary>
    public int UserId { get; set; }

    /// <summary>Username.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Action performed.</summary>
    public AuditAction Action { get; set; }

    /// <summary>Resource type.</summary>
    public string ResourceType { get; set; } = string.Empty;

    /// <summary>Resource identifier.</summary>
    public int ResourceId { get; set; }

    /// <summary>Resource name.</summary>
    public string? ResourceName { get; set; }

    /// <summary>Resource vault location / full folder path.</summary>
    public string? ResourcePath { get; set; }

    /// <summary>Details.</summary>
    public string? Details { get; set; }

    /// <summary>Client IP address.</summary>
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>Client device name.</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>Action timestamp.</summary>
    public DateTime Timestamp { get; set; }
}

/// <summary>Server responds with paginated audit log entries.</summary>
public sealed class LogQueryResponse
{
    /// <summary>Audit log entries for the current page.</summary>
    public List<AuditLogDto> Logs { get; set; } = [];

    /// <summary>Total number of matching records.</summary>
    public long TotalCount { get; set; }

    /// <summary>Current page number.</summary>
    public int Page { get; set; }

    /// <summary>Page size.</summary>
    public int PageSize { get; set; }
}

#endregion

#region System Messages

/// <summary>Error response for any failed operation.</summary>
public sealed class ErrorResponse
{
    /// <summary>Application-specific error code.</summary>
    public int Code { get; set; }

    /// <summary>Human-readable error message.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>Real-time notification pushed from server to client.</summary>
public sealed class NotificationMessage
{
    /// <summary>Notification category (e.g., "Info", "Warning", "FileUpdate").</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Notification title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Notification body.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>UTC timestamp of the notification.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>User ID who initiated the event.</summary>
    public int SenderUserId { get; set; }

    /// <summary>Username of the user who initiated the event.</summary>
    public string SenderUsername { get; set; } = string.Empty;

    /// <summary>Target user ID for personal notifications (0 if general).</summary>
    public int TargetUserId { get; set; }

    /// <summary>Target username for personal notifications.</summary>
    public string TargetUsername { get; set; } = string.Empty;
}

/// <summary>Bidirectional heartbeat / keep-alive message.</summary>
public sealed class HeartbeatMessage
{
    /// <summary>UTC timestamp of the heartbeat.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;

    /// <summary>Client identifier (session token or machine name).</summary>
    public string ClientId { get; set; } = string.Empty;
}

#endregion

#region Extended Feature Messages

public sealed class FileVersionsRequest
{
    public int FileId { get; set; }
}

public sealed class FileVersionDto
{
    public int Id { get; set; }
    public int VersionNumber { get; set; }
    public long FileSize { get; set; }
    public string FileHash { get; set; } = string.Empty;
    public int UploadedByUserId { get; set; }
    public string UploadedByName { get; set; } = string.Empty;
    public string? ChangeNote { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class FileVersionsResponse
{
    public int FileId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int CurrentVersion { get; set; }
    public List<FileVersionDto> Versions { get; set; } = [];
}

public sealed class RestoreVersionRequest
{
    public int FileId { get; set; }
    public int VersionNumber { get; set; }
}

public sealed class TrashListResponse
{
    public List<FileInfo> Files { get; set; } = [];
}

public sealed class TrashActionRequest
{
    public int FileId { get; set; }
    /// <summary>Optional custom destination folder ID when restoring from trash (null = restore to original folder).</summary>
    public int? TargetFolderId { get; set; }
}

public sealed class ToggleFavoriteRequest
{
    public int FileId { get; set; }
    public bool IsFavorite { get; set; }
}

public sealed class SetExpiryRequest
{
    public int FileId { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public DateTime? ReviewDate { get; set; }
}

public sealed class FileCommentsRequest
{
    public int FileId { get; set; }
}

public sealed class FileCommentDto
{
    public int Id { get; set; }
    public int FileId { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string UserFullName { get; set; } = string.Empty;
    public string CommentText { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public sealed class FileCommentsResponse
{
    public int FileId { get; set; }
    public List<FileCommentDto> Comments { get; set; } = [];
}

public sealed class AddCommentRequest
{
    public int FileId { get; set; }
    public string CommentText { get; set; } = string.Empty;
}

public sealed class UserActivitySummaryDto
{
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public UserRole Role { get; set; }
    public int TotalLogins { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public int DocumentsUploaded { get; set; }
    public int DocumentsModified { get; set; }
    public bool IsActive { get; set; }
    public bool IsPasswordExpired { get; set; }
}

public sealed class UserActivityReportResponse
{
    public List<UserActivitySummaryDto> Users { get; set; } = [];
    public DateTime GeneratedAt { get; set; } = DateTime.UtcNow;
}

public sealed class ChangePasswordRequest
{
    public string OldPassword { get; set; } = string.Empty;
    public string NewPassword { get; set; } = string.Empty;
}

public sealed class ChangePasswordResponse
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
}

// ─── File Move ────────────────────────────────────────────────────────────────

/// <summary>Client requests moving a file to a different folder.</summary>
public sealed class FileMoveRequest
{
    /// <summary>File identifier to move.</summary>
    public int FileId { get; set; }

    /// <summary>Destination folder ID.</summary>
    public int DestinationFolderId { get; set; }
}

// ─── App Settings (Company Branding) ──────────────────────────────────────────

/// <summary>Company-wide app settings stored server-side.</summary>
public sealed class AppSettingsResponse
{
    /// <summary>Company name shown in header (default "DocShare").</summary>
    public string AppName { get; set; } = "DocShare";

    /// <summary>Company tagline / subtitle.</summary>
    public string Tagline { get; set; } = "Secure Document Management System";

    /// <summary>Company logo as Base64-encoded PNG/JPG bytes. Empty = use default icon.</summary>
    public string LogoBase64 { get; set; } = string.Empty;

    /// <summary>About Us page content (plain text / markdown).</summary>
    public string AboutUs { get; set; } = string.Empty;

    /// <summary>Terms & Conditions content (plain text / markdown).</summary>
    public string TermsAndConditions { get; set; } = string.Empty;

    /// <summary>Maximum historical versions preserved per file (Admin setting, default 10).</summary>
    public int MaxFileVersions { get; set; } = 10;

    /// <summary>Number of days auto-backups are retained before cleanup (Admin setting, default 365).</summary>
    public int BackupRetentionDays { get; set; } = 365;

    /// <summary>Custom company-wide tags configured by Admin for multi-industry document vault.</summary>
    public string CustomTags { get; set; } = string.Empty;
}

/// <summary>Admin saves company app settings.</summary>
public sealed class AppSettingsSetRequest
{
    public string AppName { get; set; } = "DocShare";
    public string Tagline { get; set; } = "Secure Document Management System";
    public string LogoBase64 { get; set; } = string.Empty;
    public string AboutUs { get; set; } = string.Empty;
    public string TermsAndConditions { get; set; } = string.Empty;

    /// <summary>Maximum historical versions preserved per file (Admin setting, default 10).</summary>
    public int MaxFileVersions { get; set; } = 10;

    /// <summary>Number of days auto-backups are retained before cleanup (Admin setting, default 365).</summary>
    public int BackupRetentionDays { get; set; } = 365;

    /// <summary>Custom company-wide tags configured by Admin for multi-industry document vault.</summary>
    public string CustomTags { get; set; } = string.Empty;
}

// ─── Deep Recursive Search ───────────────────────────────────────────────────

/// <summary>Client requests deep recursive search across nested folders.</summary>
public sealed class FileSearchRequest
{
    public string Query { get; set; } = string.Empty;
    public string? BasePath { get; set; }
    public int? BaseFolderId { get; set; }
}

/// <summary>Server returns deep recursive search results.</summary>
public sealed class FileSearchResponse
{
    public string Query { get; set; } = string.Empty;
    public List<FileInfo> Files { get; set; } = [];
    public List<FolderInfo> Folders { get; set; } = [];
}

/// <summary>Client requests tag update on a file.</summary>
public sealed class FileSetTagsRequest
{
    public int FileId { get; set; }
    /// <summary>Comma-separated tags string, e.g. "#Urgent,#Approved"</summary>
    public string Tags { get; set; } = string.Empty;
}

/// <summary>Admin requests automated generation of industry-specific workspace folders.</summary>
public sealed class GenerateIndustryWorkspacesRequest
{
    public string Industry { get; set; } = "General";
    public List<string>? CustomFolders { get; set; }
}

/// <summary>Server returns result of industry workspace generation.</summary>
public sealed class GenerateIndustryWorkspacesResponse
{
    public bool Success { get; set; }
    public string Industry { get; set; } = string.Empty;
    public int CreatedCount { get; set; }
    public List<string> CreatedFolders { get; set; } = [];
    public string Message { get; set; } = string.Empty;
}

/// <summary>Server returns user's saved search history.</summary>
public sealed class SearchHistoryResponse
{
    public List<string> Queries { get; set; } = [];
}

/// <summary>Client checks if a file hash already exists before upload.</summary>
public sealed class CheckDuplicateRequest
{
    public int FolderId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FileHash { get; set; } = string.Empty;
}

/// <summary>Server responds with duplicate detection details.</summary>
public sealed class CheckDuplicateResponse
{
    public bool ExistsInFolder { get; set; }
    public int ExistingFileId { get; set; }
    public string ExistingFileName { get; set; } = string.Empty;
    public int ExistingVersion { get; set; }
    public bool ExistsElsewhere { get; set; }
    public string? ElsewherePath { get; set; }
}

public sealed class PersonalReminderDto
{
    public string Id { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Frequency { get; set; } = "Daily";
    public DateTime NextDueAt { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime? LastTriggeredAt { get; set; }
}

public sealed class PersonalRemindersSyncRequest
{
    public List<PersonalReminderDto> Reminders { get; set; } = new();
}

public sealed class PersonalRemindersResponse
{
    public List<PersonalReminderDto> Reminders { get; set; } = new();
}

public sealed class DocReminderDto
{
    public int FileId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public DateTime? ExpiryDate { get; set; }
    public DateTime? ReviewDate { get; set; }
}

public sealed class DocRemindersResponse
{
    public List<DocReminderDto> Reminders { get; set; } = new();
}

public sealed class ExportIndexRequest
{
    public int? FolderId { get; set; }
    public string? FolderPath { get; set; }
}

public sealed class ExportIndexRowDto
{
    public string FolderPath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public int Version { get; set; }
    public long FileSize { get; set; }
    public string UploadedBy { get; set; } = string.Empty;
    public string LastModifiedBy { get; set; } = string.Empty;
    public DateTime ModifiedAt { get; set; }
    public DateTime? ReviewDate { get; set; }
    public DateTime? ExpiryDate { get; set; }
    public string Tags { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public bool IsSigned { get; set; }
}

public sealed class ExportIndexResponse
{
    public List<ExportIndexRowDto> Rows { get; set; } = new();
}

public sealed class TeamTaskReminderDto
{
    public string Id { get; set; } = string.Empty;
    public int AssignedByUserId { get; set; }
    public string AssignedByName { get; set; } = string.Empty;
    public int? TargetUserId { get; set; }
    public string TargetUserName { get; set; } = string.Empty;
    public string TargetDepartment { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Frequency { get; set; } = "Daily";
    public DateTime NextDueAt { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTime CreatedAt { get; set; }
}

public sealed class TeamReminderAssignRequest
{
    public int? TargetUserId { get; set; }
    public string TargetDepartment { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Frequency { get; set; } = "Daily";
    public DateTime NextDueAt { get; set; }
}

public sealed class TeamReminderDeleteRequest
{
    public string Id { get; set; } = string.Empty;
}

public sealed class TeamRemindersResponse
{
    public List<TeamTaskReminderDto> Reminders { get; set; } = new();
}

public sealed class SopAssignRequest
{
    public int FileId { get; set; }
    public string TargetDepartment { get; set; } = string.Empty;
    public List<int> TargetUserIds { get; set; } = new();
}

public sealed class SopSignRequest
{
    public int FileId { get; set; }
    public int FileVersion { get; set; }
}

public sealed class SopAssignmentSummaryDto
{
    public int FileId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string FolderPath { get; set; } = string.Empty;
    public int FileVersion { get; set; }
    public int TotalAssigned { get; set; }
    public int CompletedCount { get; set; }
    public int CompliancePercent => TotalAssigned > 0 ? (int)Math.Round(CompletedCount * 100.0 / TotalAssigned) : 0;
    public string VersionTitleDisplay => $"{FileName}  (v{FileVersion})";
    public string ComplianceDisplay => $"{CompletedCount}/{TotalAssigned} employees completed ({CompliancePercent}%)";
    public bool CurrentUserAssigned { get; set; }
    public bool CurrentUserCompleted { get; set; }
    public List<string> PendingUsers { get; set; } = new();
    public List<string> CompletedUsers { get; set; } = new();
}

public sealed class SopStatusResponse
{
    public List<SopAssignmentSummaryDto> Items { get; set; } = new();
}

public sealed class PendingUserNotificationDto
{
    public int Id { get; set; }
    public string Type { get; set; } = "FileShared";
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int? FileId { get; set; }
    public string? FolderPath { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class UserNotificationsResponse
{
    public List<PendingUserNotificationDto> Notifications { get; set; } = new();
}

#endregion
