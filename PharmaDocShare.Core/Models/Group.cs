namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a user group for bulk permission assignment.
/// </summary>
public sealed class Group
{
    /// <summary>Unique group identifier.</summary>
    public int Id { get; set; }

    /// <summary>Display name of the group.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional description of the group's purpose.</summary>
    public string? Description { get; set; }

    /// <summary>UTC timestamp when the group was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// List of user IDs that belong to this group.
    /// This property is not persisted directly; it is populated from the UserGroups join table.
    /// </summary>
    public List<int> MemberUserIds { get; set; } = [];
}
