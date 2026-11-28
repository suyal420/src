using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class SessionRepository(DatabaseManager db)
{
    public Session? GetByToken(string token)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Sessions WHERE Token = @t AND IsActive = 1 LIMIT 1";
        cmd.Parameters.AddWithValue("@t", token);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapSession(reader) : null;
    }

    public List<Session> GetActiveSessions(int userId)
    {
        var list = new List<Session>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Sessions WHERE UserId = @uid AND IsActive = 1 ORDER BY CreatedAt DESC";
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapSession(reader));
        return list;
    }

    public int Create(Session s)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Sessions (UserId, Token, IpAddress, DeviceName, CreatedAt, ExpiresAt, IsActive, LastActivityAt)
            VALUES (@uid, @t, @ip, @dn, @ca, @ea, @act, @la);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@uid", s.UserId);
        cmd.Parameters.AddWithValue("@t", s.Token);
        cmd.Parameters.AddWithValue("@ip", s.IpAddress);
        cmd.Parameters.AddWithValue("@dn", s.DeviceName);
        cmd.Parameters.AddWithValue("@ca", s.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@ea", s.ExpiresAt.ToString("o"));
        cmd.Parameters.AddWithValue("@act", s.IsActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@la", s.LastActivityAt.ToString("o"));

        s.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return s.Id;
    }

    public bool Deactivate(string token)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sessions SET IsActive = 0 WHERE Token = @t";
        cmd.Parameters.AddWithValue("@t", token);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool DeactivateAllForUser(int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sessions SET IsActive = 0 WHERE UserId = @uid";
        cmd.Parameters.AddWithValue("@uid", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool UpdateLastActivity(string token)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Sessions SET LastActivityAt = @now WHERE Token = @t AND IsActive = 1";
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@t", token);
        return cmd.ExecuteNonQuery() > 0;
    }

    public int CleanupExpired()
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        string now = DateTime.UtcNow.ToString("o");
        cmd.CommandText = "UPDATE Sessions SET IsActive = 0 WHERE IsActive = 1 AND ExpiresAt < @now";
        cmd.Parameters.AddWithValue("@now", now);
        return cmd.ExecuteNonQuery();
    }

    private static Session MapSession(SqliteDataReader r)
    {
        return new Session
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            UserId = r.GetInt32(r.GetOrdinal("UserId")),
            Token = r.GetString(r.GetOrdinal("Token")),
            IpAddress = r.GetString(r.GetOrdinal("IpAddress")),
            DeviceName = r.GetString(r.GetOrdinal("DeviceName")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
            ExpiresAt = DateTime.Parse(r.GetString(r.GetOrdinal("ExpiresAt"))),
            IsActive = r.GetInt32(r.GetOrdinal("IsActive")) == 1,
            LastActivityAt = DateTime.Parse(r.GetString(r.GetOrdinal("LastActivityAt")))
        };
    }
}

