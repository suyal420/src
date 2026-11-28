using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class FolderRepository(DatabaseManager db)
{
    public Folder? GetById(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Folders WHERE Id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapFolder(reader) : null;
    }

    public Folder? GetByPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        string norm = "/" + fullPath.Trim().Trim('/').Replace('\\', '/');

        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Folders WHERE FullPath = @p COLLATE NOCASE OR FullPath = @raw COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("@p", norm);
        cmd.Parameters.AddWithValue("@raw", fullPath.Trim());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapFolder(reader) : null;
    }

    public List<Folder> GetChildren(int? parentId)
    {
        var list = new List<Folder>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = parentId.HasValue
            ? "SELECT * FROM Folders WHERE ParentId = @pid ORDER BY Name"
            : "SELECT * FROM Folders WHERE ParentId IS NULL ORDER BY Name";

        if (parentId.HasValue) cmd.Parameters.AddWithValue("@pid", parentId.Value);

        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFolder(reader));
        return list;
    }

    public List<Folder> GetFullTree()
    {
        var list = new List<Folder>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Folders ORDER BY FullPath";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFolder(reader));
        return list;
    }

    public int Create(Folder folder)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Folders (ParentId, Name, FullPath, CreatedAt, CreatedByUserId, IsSystem)
            VALUES (@pid, @n, @p, @ca, @cb, @sys);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@pid", folder.ParentId.HasValue ? folder.ParentId.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@n", folder.Name);
        cmd.Parameters.AddWithValue("@p", folder.FullPath);
        cmd.Parameters.AddWithValue("@ca", folder.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@cb", folder.CreatedByUserId);
        cmd.Parameters.AddWithValue("@sys", folder.IsSystem ? 1 : 0);

        folder.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return folder.Id;
    }

    public bool Update(Folder folder)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Folders SET Name = @n, FullPath = @p WHERE Id = @id AND ParentId IS NOT NULL";
        cmd.Parameters.AddWithValue("@n", folder.Name);
        cmd.Parameters.AddWithValue("@p", folder.FullPath);
        cmd.Parameters.AddWithValue("@id", folder.Id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool Rename(int id, string newName, string newFullPath, string oldFullPath)
    {
        using var conn = db.CreateConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Folders SET Name = @n, FullPath = @np WHERE Id = @id AND ParentId IS NOT NULL";
            cmd.Parameters.AddWithValue("@n", newName);
            cmd.Parameters.AddWithValue("@np", newFullPath);
            cmd.Parameters.AddWithValue("@id", id);
            int rows = cmd.ExecuteNonQuery();

            // Update all descendant folders whose paths start with oldFullPath
            using var subCmd = conn.CreateCommand();
            subCmd.Transaction = tx;
            subCmd.CommandText = """
                UPDATE Folders 
                SET FullPath = @np || substr(FullPath, length(@op) + 1)
                WHERE FullPath LIKE @opPattern;
                """;
            subCmd.Parameters.AddWithValue("@np", newFullPath);
            subCmd.Parameters.AddWithValue("@op", oldFullPath);
            subCmd.Parameters.AddWithValue("@opPattern", oldFullPath + "/%");
            subCmd.ExecuteNonQuery();

            tx.Commit();
            return rows > 0;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public bool Delete(int id)
    {
        var target = GetById(id);
        if (target == null || target.ParentId == null) return false;

        using var conn = db.CreateConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            // 1. Delete all descendant folders recursively by FullPath prefix
            string prefix = target.FullPath.TrimEnd('/') + "/%";
            using (var childCmd = conn.CreateCommand())
            {
                childCmd.Transaction = tx;
                childCmd.CommandText = "DELETE FROM Folders WHERE FullPath LIKE @prefix";
                childCmd.Parameters.AddWithValue("@prefix", prefix);
                childCmd.ExecuteNonQuery();
            }

            // 2. Delete target folder itself
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM Folders WHERE Id = @id AND ParentId IS NOT NULL";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.ExecuteNonQuery();
            }

            // 3. Clean up orphaned permissions for deleted folders
            using (var permCmd = conn.CreateCommand())
            {
                permCmd.Transaction = tx;
                permCmd.CommandText = "DELETE FROM Permissions WHERE FolderId NOT IN (SELECT Id FROM Folders)";
                permCmd.ExecuteNonQuery();
            }

            tx.Commit();
            return true;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    public void PurgeOrphanedFolders()
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM Folders 
            WHERE ParentId IS NOT NULL 
              AND ParentId NOT IN (SELECT Id FROM Folders);

            DELETE FROM Permissions 
            WHERE FolderId NOT IN (SELECT Id FROM Folders)
               OR FolderId = 1
               OR FolderId IN (SELECT Id FROM Folders WHERE ParentId IS NULL);
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Returns direct non-deleted file count + subfolder count and total file size in bytes for the given folder IDs.
    /// </summary>
    public Dictionary<int, (int ItemCount, long TotalSizeBytes)> GetFolderSummaries(IEnumerable<int> folderIds)
    {
        var result = new Dictionary<int, (int, long)>();
        var ids = folderIds.Distinct().ToList();
        if (ids.Count == 0) return result;

        string idList = string.Join(",", ids);
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT f.Id,
                   (SELECT COUNT(*) FROM Files fl WHERE fl.FolderId = f.Id AND (fl.IsDeleted = 0 OR fl.IsDeleted IS NULL))
                   + (SELECT COUNT(*) FROM Folders sf WHERE sf.ParentId = f.Id) AS ItemCount,
                   COALESCE((SELECT SUM(fl.FileSize) FROM Files fl WHERE fl.FolderId = f.Id AND (fl.IsDeleted = 0 OR fl.IsDeleted IS NULL)), 0) AS TotalBytes
            FROM Folders f
            WHERE f.Id IN ({idList})
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            result[r.GetInt32(0)] = (r.GetInt32(1), r.GetInt64(2));
        }
        return result;
    }

    private static Folder MapFolder(SqliteDataReader r)
    {
        return new Folder
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            ParentId = r.IsDBNull(r.GetOrdinal("ParentId")) ? null : r.GetInt32(r.GetOrdinal("ParentId")),
            Name = r.GetString(r.GetOrdinal("Name")),
            FullPath = r.GetString(r.GetOrdinal("FullPath")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
            CreatedByUserId = r.GetInt32(r.GetOrdinal("CreatedByUserId")),
            IsSystem = r.GetInt32(r.GetOrdinal("IsSystem")) == 1
        };
    }
}

