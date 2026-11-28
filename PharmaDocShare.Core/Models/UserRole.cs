namespace PharmaDocShare.Core.Models;

/// <summary>
/// Defines the roles available within the PharmaDocShare system.
/// </summary>
public enum UserRole
{
    /// <summary>Full system access including server configuration.</summary>
    SuperAdmin = 0,

    /// <summary>Administrative access for user and group management.</summary>
    Admin = 1,

    /// <summary>Can manage folders, approve documents, and manage staff.</summary>
    Manager = 2,

    /// <summary>Standard user with read/write access to permitted areas.</summary>
    Staff = 3,

    /// <summary>Read-only access to permitted areas.</summary>
    Viewer = 4,

    /// <summary>Read-only access with full audit log visibility.</summary>
    Auditor = 5
}
