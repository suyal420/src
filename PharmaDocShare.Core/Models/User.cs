namespace PharmaDocShare.Core.Models;

/// <summary>
/// Represents a user account in the PharmaDocShare system.
/// </summary>
public sealed class User
{
    /// <summary>Unique user identifier.</summary>
    public int Id { get; set; }

    /// <summary>Login username – must be unique.</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>BCrypt-hashed password.</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Display name.</summary>
    public string FullName { get; set; } = string.Empty;

    /// <summary>Email address.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Role that governs base-level access.</summary>
    public UserRole Role { get; set; } = UserRole.Staff;

    /// <summary>Department the user belongs to.</summary>
    public string Department { get; set; } = string.Empty;

    /// <summary>Whether the account is active (soft-delete flag).</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Whether the account has been reviewed and approved by an administrator.</summary>
    public bool IsApproved { get; set; } = true;

    /// <summary>Whether two-factor authentication is enabled.</summary>
    public bool Is2FAEnabled { get; set; }

    /// <summary>Base-32 TOTP secret for 2FA, null when 2FA is disabled.</summary>
    public string? TotpSecret { get; set; }

    /// <summary>UTC timestamp when the account was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC timestamp of the last successful login.</summary>
    public DateTime? LastLoginAt { get; set; }

    /// <summary>Consecutive failed login attempts since last successful login.</summary>
    public int FailedLoginAttempts { get; set; }

    /// <summary>Whether the account is currently locked out.</summary>
    public bool IsLockedOut { get; set; }

    /// <summary>UTC timestamp until which the account is locked.</summary>
    public DateTime? LockedOutUntil { get; set; }

    /// <summary>UTC timestamp when the password was last changed (for 90-day expiry policy).</summary>
    public DateTime? PasswordChangedAt { get; set; }
}
