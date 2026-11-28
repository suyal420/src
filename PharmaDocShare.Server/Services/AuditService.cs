using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;
using Serilog;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// Provides compliant audit trail logging and inquiry services for regulatory standards (FDA 21 CFR Part 11).
/// </summary>
public sealed class AuditService(DatabaseManager db)
{
    private readonly AuditRepository _auditRepo = new(db);

    /// <summary>
    /// Writes an immutable audit log entry.
    /// </summary>
    public void Log(
        int userId,
        string username,
        AuditAction action,
        string resourceType,
        int resourceId,
        string? resourceName = null,
        string? details = null,
        string? ipAddress = "127.0.0.1",
        string? deviceName = "Unknown",
        string? resourcePath = null)
    {
        try
        {
            var entry = new AuditLog
            {
                UserId = userId,
                Username = username,
                Action = action,
                ResourceType = resourceType,
                ResourceId = resourceId,
                ResourceName = resourceName,
                ResourcePath = resourcePath,
                Details = details,
                IpAddress = ipAddress ?? "127.0.0.1",
                DeviceName = deviceName ?? "Unknown",
                Timestamp = DateTime.UtcNow
            };

            _auditRepo.Create(entry);
            Serilog.Log.Information("AUDIT [{Action}] by {User} on {Resource}:{ResourceId} path={ResourcePath} ({Details})",
                action, username, resourceType, resourceId, resourcePath ?? string.Empty, details ?? string.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Failed to write audit log entry for {User} ({Action})", username, action);
        }
    }

    public List<AuditLog> Query(DateTime? start, DateTime? end, int? userId, AuditAction? action, string? resourceType, int page = 1, int pageSize = 50)
    {
        return _auditRepo.Query(start, end, userId, action, resourceType, page, pageSize);
    }

    public long GetTotalCount(DateTime? start, DateTime? end, int? userId, AuditAction? action, string? resourceType)
    {
        return _auditRepo.GetTotalCount(start, end, userId, action, resourceType);
    }

    public List<AuditLog> GetRecentActivity(int count = 50)
    {
        return _auditRepo.GetRecentActivity(count);
    }

    public void PurgeOldLogs(int retentionDays)
    {
        _auditRepo.PurgeOldLogs(retentionDays);
    }
}
