namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents an authenticated user session.
/// </summary>
public sealed class Session
{
    /// <summary>Unique session record identifier.</summary>
    public int Id { get; set; }

    /// <summary>User who owns the session.</summary>
    public int UserId { get; set; }

    /// <summary>Cryptographically random session token (64-char hex).</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Client IP address at the time of login.</summary>
    public string IpAddress { get; set; } = string.Empty;

    /// <summary>Client device / machine name.</summary>
    public string DeviceName { get; set; } = string.Empty;

    /// <summary>UTC timestamp when the session was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC timestamp when the session expires.</summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>Whether the session is still active.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>UTC timestamp of the last client activity on this session.</summary>
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;
}
