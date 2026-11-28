namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a collaborative comment or note attached to a document.
/// </summary>
public sealed class FileComment
{
    public int Id { get; set; }
    public int FileId { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string UserFullName { get; set; } = string.Empty;
    public string CommentText { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
