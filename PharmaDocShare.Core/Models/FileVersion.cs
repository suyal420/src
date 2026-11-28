namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a single version of a tracked file.
/// </summary>
public sealed class FileVersion
{
    /// <summary>Unique version record identifier.</summary>
    public int Id { get; set; }

    /// <summary>Parent file identifier.</summary>
    public int FileId { get; set; }

    /// <summary>Sequential version number starting at 1.</summary>
    public int VersionNumber { get; set; }

    /// <summary>Relative path to the stored file on disk.</summary>
    public string StoragePath { get; set; } = string.Empty;

    /// <summary>SHA-256 hash of this version's content.</summary>
    public string FileHash { get; set; } = string.Empty;

    /// <summary>Size of this version in bytes.</summary>
    public long FileSize { get; set; }

    /// <summary>User who uploaded this version.</summary>
    public int UploadedByUserId { get; set; }

    /// <summary>Optional note describing what changed in this version.</summary>
    public string? ChangeNote { get; set; }

    /// <summary>UTC timestamp when this version was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
