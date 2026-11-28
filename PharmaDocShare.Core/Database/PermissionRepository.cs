using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class PermissionRepository(DatabaseManager db)
{
    private const int MaxInheritanceDepth = 20;

    public List<Permission> GetForFolder(int folderId)
    {
        var list = new List<Permission>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Permissions WHERE FolderId = @fid";
        cmd.Parameters.AddWithValue("@fid", folderId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapPermission(reader));
        return list;
    }

    public List<Permission> GetForUser(int userId)
    {
        var list = new List<Permission>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.* FROM Permissions p
            WHERE p.UserId = @uid
               OR p.GroupId IN (SELECT GroupId FROM UserGroups WHERE UserId = @uid)
            """;
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapPermission(reader));
        return list;
    }

    public PermissionFlags GetEffectivePermissions(int userId, int folderId, UserRole role, string? department = null)
    {
        if (role is UserRole.SuperAdmin or UserRole.Admin) return PermissionFlags.All;

        using var conn = db.CreateConnection();

        // ── STEP 0: Get folder metadata first & check Root Container Override ─────────
        // /Company Documents ALWAYS grants Read to all employees so users can discover
        // and list their permitted department categories without encountering a 403 error.
        // This check MUST occur BEFORE checking explicit DB records so a stale record
        // with Flags=None on FolderId=1 can never lock users out of directory listing.
        using var folderCmd = conn.CreateCommand();
        folderCmd.CommandText = "SELECT Name, ParentId FROM Folders WHERE Id = @fid LIMIT 1";
        folderCmd.Parameters.AddWithValue("@fid", folderId);

        string? folderName = null;
        int? parentId = null;
        using (var fr = folderCmd.ExecuteReader())
        {
            if (fr.Read())
            {
                folderName = fr.GetString(0);
                parentId = fr.IsDBNull(1) ? null : fr.GetInt32(1);
            }
        }

        if (folderName is null)
            return role == UserRole.Auditor ? PermissionFlags.Read : PermissionFlags.None;

        if (folderId == 1 || parentId == null || string.Equals(folderName, "Company Documents", StringComparison.OrdinalIgnoreCase))
        {
            return PermissionFlags.Read;
        }

        // ── STEP 1: Direct explicit DB permission on target folder (HIGHEST PRIORITY) ──
        // Admin-set permissions always override universal rules and department auto-rules.
        // This allows Admin to restrict or expand access on any workspace category.
        var direct = CheckFolderPermissionsWithExplicitFlag(conn, userId, folderId, out bool hasDirectRecord);
        if (hasDirectRecord)
        {
            // A record exists in DB — return exactly what admin set (even if None = revoked).
            return direct;
        }

        // ── STEP 2: Walk parent chain (inheritance for subfolders) ────────────────────
        // Folders created inside a category automatically inherit the exact permissions of the parent category.
        int? currentParentId = parentId;
        for (int depth = 0; depth < MaxInheritanceDepth && currentParentId.HasValue; depth++)
        {
            int pid = currentParentId.Value;

            // Check explicit DB permissions on ancestor category
            var parentDirect = CheckFolderPermissionsWithExplicitFlag(conn, userId, pid, out bool parentHasRecord);
            if (parentHasRecord) return parentDirect;

            using var parentCmd = conn.CreateCommand();
            parentCmd.CommandText = "SELECT Name, ParentId FROM Folders WHERE Id = @fid LIMIT 1";
            parentCmd.Parameters.AddWithValue("@fid", pid);

            string? parentName = null;
            int? nextParentId = null;
            using (var pr = parentCmd.ExecuteReader())
            {
                if (pr.Read())
                {
                    parentName = pr.GetString(0);
                    nextParentId = pr.IsDBNull(1) ? null : pr.GetInt32(1);
                }
            }

            // Stop walking if we reached the root /Company Documents container
            if (nextParentId == null || string.Equals(parentName, "Company Documents", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (parentName is not null)
            {
                var ancestorUniversal = CheckUniversalRules(parentName);
                if (ancestorUniversal != PermissionFlags.None) return ancestorUniversal;

                var ancestorDept = CheckDepartmentMatch(parentName, role, department);
                if (ancestorDept != PermissionFlags.None) return ancestorDept;
            }

            currentParentId = nextParentId;
        }

        // ── STEP 2.5: Personal Vault isolation ─────────────────────────────────────────
        // A user's personal vault is STRICTLY PRIVATE. Only the vault owner (and Admins)
        // have access. Other employees have PermissionFlags.None.
        if (folderName.EndsWith("Vault", StringComparison.OrdinalIgnoreCase))
        {
            using var uCmd = conn.CreateCommand();
            uCmd.CommandText = "SELECT Username, FullName FROM Users WHERE Id = @uid LIMIT 1";
            uCmd.Parameters.AddWithValue("@uid", userId);
            using var ur = uCmd.ExecuteReader();
            if (ur.Read())
            {
                string uname = ur.GetString(0);
                string fname = ur.IsDBNull(1) ? "" : ur.GetString(1);
                bool isMyVault = folderName.StartsWith(uname, StringComparison.OrdinalIgnoreCase) ||
                                 (!string.IsNullOrWhiteSpace(fname) && folderName.StartsWith(fname.Trim(), StringComparison.OrdinalIgnoreCase));
                if (isMyVault)
                {
                    return PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Delete | PermissionFlags.Share;
                }
            }
            return PermissionFlags.None;
        }

        // ── STEP 3: Universal well-known folder rules ─────────────────────────────────
        var universal = CheckUniversalRules(folderName);
        if (universal != PermissionFlags.None) return universal;

        // ── STEP 4: Department name-matching auto-rules ───────────────────────────────
        var deptMatch = CheckDepartmentMatch(folderName, role, department);
        if (deptMatch != PermissionFlags.None) return deptMatch;

        // ── STEP 5: Auditor fallback ──────────────────────────────────────────────────
        if (role == UserRole.Auditor) return PermissionFlags.Read;

        return PermissionFlags.None;
    }

    /// <summary>
    /// Checks direct and group-based permission flags for a user on a specific folder,
    /// reusing an existing open connection to avoid repeated open/close overhead.
    /// </summary>
    private static PermissionFlags CheckFolderPermissions(SqliteConnection conn, int userId, int folderId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Flags FROM Permissions
            WHERE FolderId = @fid
              AND (UserId = @uid OR GroupId IN (SELECT GroupId FROM UserGroups WHERE UserId = @uid))
              AND (ExpiresAt IS NULL OR ExpiresAt > @now)
            """;
        cmd.Parameters.AddWithValue("@fid", folderId);
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));

        PermissionFlags combined = PermissionFlags.None;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            combined |= (PermissionFlags)reader.GetInt32(0);
        }
        return combined;
    }

    /// <summary>
    /// Like CheckFolderPermissions but also tells the caller whether ANY record exists
    /// in the Permissions table for this user+folder combination.
    /// This distinction is crucial: if a record exists with Flags=None it means Admin
    /// explicitly revoked access — which must override universal/department rules.
    /// </summary>
    private static PermissionFlags CheckFolderPermissionsWithExplicitFlag(
        SqliteConnection conn, int userId, int folderId, out bool hasRecord)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Flags FROM Permissions
            WHERE FolderId = @fid
              AND (UserId = @uid OR GroupId IN (SELECT GroupId FROM UserGroups WHERE UserId = @uid))
              AND (ExpiresAt IS NULL OR ExpiresAt > @now)
            """;
        cmd.Parameters.AddWithValue("@fid", folderId);
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));

        PermissionFlags combined = PermissionFlags.None;
        hasRecord = false;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            hasRecord = true;
            combined |= (PermissionFlags)reader.GetInt32(0);
        }
        return combined;
    }

    /// <summary>
    /// Returns implicit permissions for well-known universal folders that all employees can access.
    /// Notice: DELETE is strictly excluded from all shared folders for non-admin users.
    /// </summary>
    private static PermissionFlags CheckUniversalRules(string folderName)
    {
        if (string.Equals(folderName, "Company Documents", StringComparison.OrdinalIgnoreCase))
            return PermissionFlags.Read | PermissionFlags.Write;

        if (string.Equals(folderName, "Common Shared", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(folderName, "Shared with Me", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(folderName, "Shared Documents", StringComparison.OrdinalIgnoreCase))
            return PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share;

        if (string.Equals(folderName, "Templates & Forms", StringComparison.OrdinalIgnoreCase))
            return PermissionFlags.Read;

        return PermissionFlags.None;
    }

    /// <summary>
    /// Returns implicit permissions when the folder name matches the user's department.
    /// </summary>
    private static PermissionFlags CheckDepartmentMatch(string folderName, UserRole role, string? department)
    {
        if (string.IsNullOrWhiteSpace(department)) return PermissionFlags.None;

        string cleanDept = department.Trim();
        if (folderName.Contains(cleanDept, StringComparison.OrdinalIgnoreCase)
            || cleanDept.Contains(folderName, StringComparison.OrdinalIgnoreCase))
        {
            return role is UserRole.Manager
                ? PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share | PermissionFlags.Approve
                : PermissionFlags.Read | PermissionFlags.Write;
        }

        return PermissionFlags.None;
    }

    public int Create(Permission p)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Permissions (FolderId, UserId, GroupId, Flags, GrantedByUserId, CreatedAt, ExpiresAt)
            VALUES (@fid, @uid, @gid, @fl, @gb, @ca, @exp);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@fid", p.FolderId);
        cmd.Parameters.AddWithValue("@uid", p.UserId.HasValue ? p.UserId.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@gid", p.GroupId.HasValue ? p.GroupId.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@fl", (int)p.Flags);
        cmd.Parameters.AddWithValue("@gb", p.GrantedByUserId);
        cmd.Parameters.AddWithValue("@ca", p.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@exp", p.ExpiresAt.HasValue ? p.ExpiresAt.Value.ToString("o") : (object)DBNull.Value);

        p.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return p.Id;
    }

    public bool Update(Permission p)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Permissions SET Flags = @fl, ExpiresAt = @exp WHERE Id = @id";
        cmd.Parameters.AddWithValue("@fl", (int)p.Flags);
        cmd.Parameters.AddWithValue("@exp", p.ExpiresAt.HasValue ? p.ExpiresAt.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@id", p.Id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool DeleteForFolder(int folderId, int? userId, int? groupId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        if (userId.HasValue)
        {
            cmd.CommandText = "DELETE FROM Permissions WHERE FolderId = @fid AND UserId = @uid";
            cmd.Parameters.AddWithValue("@fid", folderId);
            cmd.Parameters.AddWithValue("@uid", userId.Value);
        }
        else if (groupId.HasValue)
        {
            cmd.CommandText = "DELETE FROM Permissions WHERE FolderId = @fid AND GroupId = @gid";
            cmd.Parameters.AddWithValue("@fid", folderId);
            cmd.Parameters.AddWithValue("@gid", groupId.Value);
        }
        else
        {
            cmd.CommandText = "DELETE FROM Permissions WHERE FolderId = @fid";
            cmd.Parameters.AddWithValue("@fid", folderId);
        }
        return cmd.ExecuteNonQuery() > 0;
    }

    private static Permission MapPermission(SqliteDataReader r)
    {
        int expOrd = r.GetOrdinal("ExpiresAt");
        return new Permission
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            FolderId = r.GetInt32(r.GetOrdinal("FolderId")),
            UserId = r.IsDBNull(r.GetOrdinal("UserId")) ? null : r.GetInt32(r.GetOrdinal("UserId")),
            GroupId = r.IsDBNull(r.GetOrdinal("GroupId")) ? null : r.GetInt32(r.GetOrdinal("GroupId")),
            Flags = (PermissionFlags)r.GetInt32(r.GetOrdinal("Flags")),
            GrantedByUserId = r.GetInt32(r.GetOrdinal("GrantedByUserId")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
            ExpiresAt = r.IsDBNull(expOrd) ? null : DateTime.Parse(r.GetString(expOrd))
        };
    }
}
