namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a tracked file (document) within a folder.
/// </summary>
public sealed class FileEntry
{
    /// <summary>Unique file identifier.</summary>
    public int Id { get; set; }

    /// <summary>Parent folder identifier.</summary>
    public int FolderId { get; set; }

    /// <summary>Original file name including extension.</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>SHA-256 hash of the current version's content.</summary>
    public string FileHash { get; set; } = string.Empty;

    /// <summary>Size of the current version in bytes.</summary>
    public long FileSize { get; set; }

    /// <summary>MIME type of the file (e.g., application/pdf).</summary>
    public string MimeType { get; set; } = "application/octet-stream";

    /// <summary>Current (latest) version number.</summary>
    public int CurrentVersion { get; set; } = 1;

    /// <summary>User who originally uploaded the file.</summary>
    public int UploadedByUserId { get; set; }

    /// <summary>UTC timestamp of initial creation.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC timestamp of the last modification.</summary>
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Optional expiry date after which the document is expired/invalid.</summary>
    public DateTime? ExpiryDate { get; set; }

    /// <summary>Optional periodic review date for regulatory/SOP review.</summary>
    public DateTime? ReviewDate { get; set; }

    /// <summary>Whether the file is currently locked for editing.</summary>
    public bool IsLocked { get; set; }

    /// <summary>User who holds the lock, if any.</summary>
    public int? LockedByUserId { get; set; }

    /// <summary>UTC timestamp when the lock was acquired.</summary>
    public DateTime? LockedAt { get; set; }

    /// <summary>Comma-separated compliance tags for regulatory tracking.</summary>
    public string? ComplianceTags { get; set; }

    /// <summary>Document category for classification.</summary>
    public DocumentCategory Category { get; set; } = DocumentCategory.General;

    /// <summary>Whether this file is marked as favorite / pinned.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>Whether this file is soft-deleted in the recycle bin.</summary>
    public bool IsDeleted { get; set; }

    /// <summary>UTC timestamp when the file was moved to the recycle bin.</summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>User ID who deleted the file.</summary>
    public int? DeletedByUserId { get; set; }

    /// <summary>Inline document notes or review summary.</summary>
    public string? Notes { get; set; }
}
