using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using Serilog;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// Handles user authentication, credential validation, lockout enforcement, and session issuance.
/// </summary>
public sealed class AuthService
{
    private readonly UserRepository _userRepo;
    private readonly SessionManager _sessionManager;
    private readonly AuditService _auditService;
    private readonly int _maxFailedLogins;
    private readonly int _lockoutMinutes;

    public event Action<string, string, int>? AccountLockedAlert;

    public AuthService(DatabaseManager db, SessionManager sessionManager, AuditService auditService, AppConfig config)
    {
        _userRepo = new UserRepository(db);
        _sessionManager = sessionManager;
        _auditService = auditService;
        _maxFailedLogins = config.Server.MaxFailedLogins;
        _lockoutMinutes = config.Server.LockoutMinutes;
    }

    /// <summary>
    /// Authenticates username and password, returning a login response packet.
    /// </summary>
    public Task<LoginResponse> LoginAsync(string username, string password, string ipAddress, string deviceName)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return Task.FromResult(new LoginResponse { Success = false, ErrorMessage = "Username and password are required." });
        }

        var user = _userRepo.GetByUsername(username.Trim());
        if (user == null || !user.IsActive)
        {
            _auditService.Log(0, username, AuditAction.LoginFailed, "User", 0, username, "User not found or inactive", ipAddress, deviceName);
            return Task.FromResult(new LoginResponse { Success = false, ErrorMessage = "Invalid credentials." });
        }

        // Check if account has been approved by admin (Admin/SuperAdmin bypass this — they are always allowed)
        if (!user.IsApproved && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
        {
            _auditService.Log(user.Id, user.Username, AuditAction.LoginFailed, "User", user.Id, user.Username, "Account pending administrator approval", ipAddress, deviceName);
            return Task.FromResult(new LoginResponse
            {
                Success = false,
                ErrorMessage = "Account pending administrator approval. Please contact your System Administrator."
            });
        }

        // Check if locked out (Admin/SuperAdmin bypass lockout — they can always log in)
        if (user.IsLockedOut && user.LockedOutUntil.HasValue && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
        {
            if (DateTime.UtcNow < user.LockedOutUntil.Value)
            {
                var remaining = (user.LockedOutUntil.Value - DateTime.UtcNow).TotalMinutes;
                return Task.FromResult(new LoginResponse
                {
                    Success = false,
                    ErrorMessage = $"Account is temporarily locked due to failed attempts. Try again in {Math.Ceiling(remaining)} minutes."
                });
            }
        }

        // Verify password
        bool passwordValid = PasswordHasher.VerifyPassword(password, user.PasswordHash);
        if (!passwordValid)
        {
            _userRepo.IncrementFailedLogins(user.Id, _maxFailedLogins, _lockoutMinutes);
            var refreshed = _userRepo.GetById(user.Id);
            int attempts = refreshed?.FailedLoginAttempts ?? 1;
            bool isNowLocked = refreshed?.IsLockedOut == true;
            _auditService.Log(user.Id, user.Username, AuditAction.LoginFailed, "User", user.Id, user.Username,
                isNowLocked ? $"Account auto-locked for {_lockoutMinutes}m after {attempts} failed login attempts" : $"Incorrect password attempt ({attempts}/{_maxFailedLogins})",
                ipAddress, deviceName);

            if (isNowLocked)
            {
                AccountLockedAlert?.Invoke(user.Username, ipAddress, attempts);
                return Task.FromResult(new LoginResponse
                {
                    Success = false,
                    ErrorMessage = $"Account locked for {_lockoutMinutes} minutes due to {attempts} failed login attempts. Contact your Administrator."
                });
            }

            return Task.FromResult(new LoginResponse
            {
                Success = false,
                ErrorMessage = $"Invalid credentials. ({Math.Max(0, _maxFailedLogins - attempts)} attempt(s) remaining before lockout)"
            });
        }

        // Check 90-day password expiry policy
        DateTime lastPasswordChange = user.PasswordChangedAt ?? user.CreatedAt;
        bool passwordExpired = (DateTime.UtcNow - lastPasswordChange).TotalDays >= 90;

        // If 2FA enabled
        if (user.Is2FAEnabled)
        {
            var tempSession = _sessionManager.CreateSession(user.Id, ipAddress, deviceName);
            return Task.FromResult(new LoginResponse
            {
                Success = true,
                Requires2FA = true,
                MustChangePassword = passwordExpired,
                Token = tempSession.Token,
                UserId = user.Id,
                FullName = user.FullName,
                Role = user.Role
            });
        }

        // Reset failed logins & update timestamp (capture previous login time first)
        DateTime? previousLoginAt = user.LastLoginAt;
        _userRepo.UpdateLastLogin(user.Id, ipAddress);
        var session = _sessionManager.CreateSession(user.Id, ipAddress, deviceName);

        _auditService.Log(user.Id, user.Username, AuditAction.Login, "User", user.Id, user.Username, "Successful login", ipAddress, deviceName);

        return Task.FromResult(new LoginResponse
        {
            Success = true,
            MustChangePassword = passwordExpired,
            Token = session.Token,
            UserId = user.Id,
            FullName = user.FullName,
            Role = user.Role,
            LastLoginAt = previousLoginAt
        });
    }

    /// <summary>
    /// Validates a TOTP code during two-factor authentication.
    /// </summary>
    public bool ValidateTwoFactor(int userId, string token, string totpCode)
    {
        var session = _sessionManager.ValidateSession(token);
        if (session == null || session.UserId != userId) return false;

        var user = _userRepo.GetById(userId);
        if (user == null || !user.Is2FAEnabled || string.IsNullOrWhiteSpace(user.TotpSecret))
            return false;

        bool valid = TokenGenerator.ValidateTotpCode(user.TotpSecret, totpCode);
        if (valid)
        {
            _auditService.Log(user.Id, user.Username, AuditAction.Login, "User", user.Id, user.Username, "2FA verification passed", session.IpAddress, session.DeviceName);
        }
        return valid;
    }

    /// <summary>
    /// Logs out a user and terminates their session.
    /// </summary>
    public void Logout(string token)
    {
        var session = _sessionManager.ValidateSession(token);
        if (session != null)
        {
            var user = _userRepo.GetById(session.UserId);
            if (user != null)
            {
                _auditService.Log(user.Id, user.Username, AuditAction.Logout, "User", user.Id, user.Username, "User logout", session.IpAddress, session.DeviceName);
            }
            _sessionManager.InvalidateSession(token);
        }
    }
}
