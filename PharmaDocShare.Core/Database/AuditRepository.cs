using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class AuditRepository(DatabaseManager db)
{
    public long Create(AuditLog log)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AuditLogs (UserId, Username, Action, ResourceType, ResourceId, ResourceName, ResourcePath, Details, IpAddress, DeviceName, Timestamp)
            VALUES (@uid, @un, @act, @rt, @rid, @rn, @rp, @dt, @ip, @dn, @ts);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@uid", log.UserId);
        cmd.Parameters.AddWithValue("@un", log.Username);
        cmd.Parameters.AddWithValue("@act", (int)log.Action);
        cmd.Parameters.AddWithValue("@rt", log.ResourceType);
        cmd.Parameters.AddWithValue("@rid", log.ResourceId);
        cmd.Parameters.AddWithValue("@rn", (object?)log.ResourceName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@rp", (object?)log.ResourcePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@dt", (object?)log.Details ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ip", log.IpAddress);
        cmd.Parameters.AddWithValue("@dn", log.DeviceName);
        cmd.Parameters.AddWithValue("@ts", log.Timestamp.ToString("o"));

        log.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return log.Id;
    }

    public List<AuditLog> Query(DateTime? start, DateTime? end, int? userId, AuditAction? action, string? resourceType, int page = 1, int pageSize = 50)
    {
        var list = new List<AuditLog>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();

        var whereClauses = new List<string>();
        if (start.HasValue)
        {
            whereClauses.Add("Timestamp >= @start");
            cmd.Parameters.AddWithValue("@start", start.Value.ToString("o"));
        }
        if (end.HasValue)
        {
            whereClauses.Add("Timestamp <= @end");
            cmd.Parameters.AddWithValue("@end", end.Value.ToString("o"));
        }
        if (userId.HasValue)
        {
            whereClauses.Add("UserId = @uid");
            cmd.Parameters.AddWithValue("@uid", userId.Value);
        }
        if (action.HasValue)
        {
            whereClauses.Add("Action = @act");
            cmd.Parameters.AddWithValue("@act", (int)action.Value);
        }
        if (!string.IsNullOrWhiteSpace(resourceType))
        {
            whereClauses.Add("ResourceType = @rt");
            cmd.Parameters.AddWithValue("@rt", resourceType);
        }

        string whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";
        int offset = Math.Max(0, (page - 1) * pageSize);

        cmd.CommandText = $"SELECT * FROM AuditLogs {whereSql} ORDER BY Timestamp DESC LIMIT @limit OFFSET @offset";
        cmd.Parameters.AddWithValue("@limit", pageSize);
        cmd.Parameters.AddWithValue("@offset", offset);

        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapAuditLog(reader));
        return list;
    }

    public long GetTotalCount(DateTime? start, DateTime? end, int? userId, AuditAction? action, string? resourceType)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();

        var whereClauses = new List<string>();
        if (start.HasValue)
        {
            whereClauses.Add("Timestamp >= @start");
            cmd.Parameters.AddWithValue("@start", start.Value.ToString("o"));
        }
        if (end.HasValue)
        {
            whereClauses.Add("Timestamp <= @end");
            cmd.Parameters.AddWithValue("@end", end.Value.ToString("o"));
        }
        if (userId.HasValue)
        {
            whereClauses.Add("UserId = @uid");
            cmd.Parameters.AddWithValue("@uid", userId.Value);
        }
        if (action.HasValue)
        {
            whereClauses.Add("Action = @act");
            cmd.Parameters.AddWithValue("@act", (int)action.Value);
        }
        if (!string.IsNullOrWhiteSpace(resourceType))
        {
            whereClauses.Add("ResourceType = @rt");
            cmd.Parameters.AddWithValue("@rt", resourceType);
        }

        string whereSql = whereClauses.Count > 0 ? "WHERE " + string.Join(" AND ", whereClauses) : "";
        cmd.CommandText = $"SELECT COUNT(*) FROM AuditLogs {whereSql}";

        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0);
    }

    public List<AuditLog> GetRecentActivity(int count = 50)
    {
        var list = new List<AuditLog>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM AuditLogs ORDER BY Timestamp DESC LIMIT @c";
        cmd.Parameters.AddWithValue("@c", count);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapAuditLog(reader));
        return list;
    }

    public bool PurgeOldLogs(int retentionDays)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        string cutoff = DateTime.UtcNow.AddDays(-retentionDays).ToString("o");
        cmd.CommandText = "DELETE FROM AuditLogs WHERE Timestamp < @cutoff";
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static AuditLog MapAuditLog(SqliteDataReader r)
    {
        var log = new AuditLog
        {
            Id = r.GetInt64(r.GetOrdinal("Id")),
            UserId = r.GetInt32(r.GetOrdinal("UserId")),
            Username = r.GetString(r.GetOrdinal("Username")),
            Action = (AuditAction)r.GetInt32(r.GetOrdinal("Action")),
            ResourceType = r.GetString(r.GetOrdinal("ResourceType")),
            ResourceId = r.GetInt32(r.GetOrdinal("ResourceId")),
            ResourceName = r.IsDBNull(r.GetOrdinal("ResourceName")) ? null : r.GetString(r.GetOrdinal("ResourceName")),
            Details = r.IsDBNull(r.GetOrdinal("Details")) ? null : r.GetString(r.GetOrdinal("Details")),
            IpAddress = r.GetString(r.GetOrdinal("IpAddress")),
            DeviceName = r.GetString(r.GetOrdinal("DeviceName")),
            Timestamp = DateTime.Parse(r.GetString(r.GetOrdinal("Timestamp")))
        };

        // ResourcePath — backward compatible with databases that lack the column
        try
        {
            int ordinal = r.GetOrdinal("ResourcePath");
            log.ResourcePath = r.IsDBNull(ordinal) ? null : r.GetString(ordinal);
        }
        catch
        {
            // Column does not exist in older DB schemas — leave as null
        }

        return log;
    }
}
