namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a permission grant on a folder for a user or group.
/// </summary>
public sealed class Permission
{
    /// <summary>Unique permission record identifier.</summary>
    public int Id { get; set; }

    /// <summary>Folder the permission applies to.</summary>
    public int FolderId { get; set; }

    /// <summary>User the permission is granted to (mutually exclusive with GroupId).</summary>
    public int? UserId { get; set; }

    /// <summary>Group the permission is granted to (mutually exclusive with UserId).</summary>
    public int? GroupId { get; set; }

    /// <summary>Bit-flag combination of allowed operations.</summary>
    public PermissionFlags Flags { get; set; } = PermissionFlags.None;

    /// <summary>User who granted this permission.</summary>
    public int GrantedByUserId { get; set; }

    /// <summary>UTC timestamp when the permission was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Optional UTC expiration timestamp for temporary time-limited access (null = permanent).</summary>
    public DateTime? ExpiresAt { get; set; }
}

/// <summary>
/// Bit flags that represent individual access rights.
/// </summary>
[Flags]
public enum PermissionFlags
{
    /// <summary>No access.</summary>
    None = 0,

    /// <summary>Can read / view files and folder contents.</summary>
    Read = 1,

    /// <summary>Can upload and edit files.</summary>
    Write = 2,

    /// <summary>Can delete files and folders.</summary>
    Delete = 4,

    /// <summary>Can share files with other users.</summary>
    Share = 8,

    /// <summary>Can manage permissions on the folder.</summary>
    Manage = 16,

    /// <summary>Can approve documents.</summary>
    Approve = 32,

    /// <summary>All permissions combined.</summary>
    All = Read | Write | Delete | Share | Manage | Approve
}
