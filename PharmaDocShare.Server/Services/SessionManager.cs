using System.Collections.Concurrent;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;
using Serilog;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// Manages active authenticated user sessions in memory with SQLite synchronization.
/// </summary>
public sealed class SessionManager
{
    private readonly SessionRepository _sessionRepo;
    private readonly int _sessionTimeoutMinutes;
    private readonly ConcurrentDictionary<string, Session> _activeSessions = new();

    public SessionManager(DatabaseManager db, AppConfig config)
    {
        _sessionRepo = new SessionRepository(db);
        _sessionTimeoutMinutes = config.Security?.SessionTimeoutMinutes ?? 480;
    }

    /// <summary>
    /// Creates a new session for a user and registers it in memory and DB.
    /// </summary>
    public Session CreateSession(int userId, string ipAddress, string deviceName)
    {
        string token = TokenGenerator.GenerateSessionToken();
        var now = DateTime.UtcNow;
        var expiresAt = now.AddMinutes(_sessionTimeoutMinutes);

        var session = new Session
        {
            UserId = userId,
            Token = token,
            IpAddress = ipAddress,
            DeviceName = deviceName,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            IsActive = true,
            LastActivityAt = now
        };

        _sessionRepo.Create(session);
        _activeSessions[token] = session;

        Log.Information("Session created for user {UserId} from IP {IpAddress}", userId, ipAddress);
        return session;
    }

    /// <summary>
    /// Validates an incoming session token, extending its activity if valid.
    /// </summary>
    public Session? ValidateSession(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        // Check memory cache first
        if (_activeSessions.TryGetValue(token, out var session))
        {
            if (session.IsActive && session.ExpiresAt > DateTime.UtcNow)
            {
                session.LastActivityAt = DateTime.UtcNow;
                return session;
            }

            _activeSessions.TryRemove(token, out _);
            _sessionRepo.Deactivate(token);
            return null;
        }

        // Check database
        var dbSession = _sessionRepo.GetByToken(token);
        if (dbSession != null && dbSession.IsActive && dbSession.ExpiresAt > DateTime.UtcNow)
        {
            dbSession.LastActivityAt = DateTime.UtcNow;
            _activeSessions[token] = dbSession;
            return dbSession;
        }

        return null;
    }

    /// <summary>
    /// Invalidates a specific session.
    /// </summary>
    public void InvalidateSession(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return;

        _activeSessions.TryRemove(token, out _);
        _sessionRepo.Deactivate(token);
    }

    /// <summary>
    /// Invalidates all active sessions for a specific user (forced logout).
    /// </summary>
    public void InvalidateAllSessions(int userId)
    {
        foreach (var kvp in _activeSessions)
        {
            if (kvp.Value.UserId == userId)
            {
                _activeSessions.TryRemove(kvp.Key, out _);
            }
        }
        _sessionRepo.DeactivateAllForUser(userId);
    }

    /// <summary>
    /// Cleans up expired sessions in memory and database.
    /// </summary>
    public int CleanupExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kvp in _activeSessions)
        {
            if (kvp.Value.ExpiresAt <= now || !kvp.Value.IsActive)
            {
                _activeSessions.TryRemove(kvp.Key, out _);
            }
        }
        return _sessionRepo.CleanupExpired();
    }

    public int GetActiveSessionCount() => _activeSessions.Count;
}

