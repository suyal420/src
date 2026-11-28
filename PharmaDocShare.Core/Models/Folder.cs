namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a virtual folder in the document tree.
/// </summary>
public sealed class Folder
{
    /// <summary>Unique folder identifier.</summary>
    public int Id { get; set; }

    /// <summary>Parent folder identifier; null for root-level folders.</summary>
    public int? ParentId { get; set; }

    /// <summary>Folder display name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Full virtual path (e.g., "/Company Documents/Quality Control").</summary>
    public string FullPath { get; set; } = string.Empty;

    /// <summary>UTC timestamp when the folder was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>User who created the folder.</summary>
    public int CreatedByUserId { get; set; }

    /// <summary>Whether this is a system folder that cannot be deleted.</summary>
    public bool IsSystem { get; set; }
}
