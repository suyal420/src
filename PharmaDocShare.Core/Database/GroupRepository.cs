using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class GroupRepository(DatabaseManager db)
{
    public Group? GetById(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Groups WHERE Id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        var group = MapGroup(reader);
        group.MemberUserIds = GetMembers(group.Id);
        return group;
    }

    public List<Group> GetAll()
    {
        var list = new List<Group>();
        using var conn = db.CreateConnection();

        // Load all groups
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM Groups ORDER BY Name";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var g = MapGroup(reader);
                list.Add(g);
            }
        }

        // Build a dict keyed by GroupId, initialize MemberUserIds as empty list
        var dict = new Dictionary<int, Group>(list.Count);
        foreach (var g in list)
        {
            g.MemberUserIds = new List<int>();
            dict[g.Id] = g;
        }

        // Batch-load ALL memberships in ONE query
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT GroupId, UserId FROM UserGroups";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var groupId = reader.GetInt32(0);
                var userId = reader.GetInt32(1);
                if (dict.TryGetValue(groupId, out var group))
                {
                    group.MemberUserIds.Add(userId);
                }
            }
        }

        return list;
    }

    public int Create(Group group)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Groups (Name, Description, CreatedAt)
            VALUES (@n, @d, @ca);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@n", group.Name);
        cmd.Parameters.AddWithValue("@d", (object?)group.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", group.CreatedAt.ToString("o"));

        group.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return group.Id;
    }

    public bool Update(Group group)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Groups SET Name = @n, Description = @d WHERE Id = @id";
        cmd.Parameters.AddWithValue("@n", group.Name);
        cmd.Parameters.AddWithValue("@d", (object?)group.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", group.Id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool Delete(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Groups WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<int> GetMembers(int groupId)
    {
        var list = new List<int>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT UserId FROM UserGroups WHERE GroupId = @gid";
        cmd.Parameters.AddWithValue("@gid", groupId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetInt32(0));
        return list;
    }

    public bool AddMember(int groupId, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO UserGroups (GroupId, UserId) VALUES (@gid, @uid)";
        cmd.Parameters.AddWithValue("@gid", groupId);
        cmd.Parameters.AddWithValue("@uid", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool RemoveMember(int groupId, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM UserGroups WHERE GroupId = @gid AND UserId = @uid";
        cmd.Parameters.AddWithValue("@gid", groupId);
        cmd.Parameters.AddWithValue("@uid", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<Group> GetUserGroups(int userId)
    {
        var list = new List<Group>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT g.* FROM Groups g
            INNER JOIN UserGroups ug ON g.Id = ug.GroupId
            WHERE ug.UserId = @uid
            ORDER BY g.Name
            """;
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapGroup(reader));
        return list;
    }

    private static Group MapGroup(SqliteDataReader r)
    {
        return new Group
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            Name = r.GetString(r.GetOrdinal("Name")),
            Description = r.IsDBNull(r.GetOrdinal("Description")) ? null : r.GetString(r.GetOrdinal("Description")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt")))
        };
    }
}
