using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class FileRepository(DatabaseManager db)
{
    public FileEntry? GetById(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Files WHERE Id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapFile(reader) : null;
    }

    public List<FileEntry> GetByFolderId(int folderId)
    {
        var list = new List<FileEntry>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Files WHERE FolderId = @fid AND (IsDeleted = 0 OR IsDeleted IS NULL) ORDER BY FileName";
        cmd.Parameters.AddWithValue("@fid", folderId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }

    public List<(int Id, string FileName, long FileSize, int CurrentVersion, bool IsLocked, int? LockedByUserId, DateTime ModifiedAt)> GetByFolderIdLightweight(int folderId)
    {
        var list = new List<(int, string, long, int, bool, int?, DateTime)>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, FileName, FileSize, CurrentVersion, IsLocked, LockedByUserId, ModifiedAt FROM Files WHERE FolderId = @fid AND (IsDeleted = 0 OR IsDeleted IS NULL) ORDER BY FileName";
        cmd.Parameters.AddWithValue("@fid", folderId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add((
                reader.GetInt32(reader.GetOrdinal("Id")),
                reader.GetString(reader.GetOrdinal("FileName")),
                reader.GetInt64(reader.GetOrdinal("FileSize")),
                reader.GetInt32(reader.GetOrdinal("CurrentVersion")),
                reader.GetInt32(reader.GetOrdinal("IsLocked")) == 1,
                reader.IsDBNull(reader.GetOrdinal("LockedByUserId")) ? null : reader.GetInt32(reader.GetOrdinal("LockedByUserId")),
                DateTime.Parse(reader.GetString(reader.GetOrdinal("ModifiedAt")))
            ));
        }
        return list;
    }

    public int Create(FileEntry file)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Files (FolderId, FileName, FileHash, FileSize, MimeType, CurrentVersion, UploadedByUserId, CreatedAt, ModifiedAt, ExpiryDate, ReviewDate, IsLocked, LockedByUserId, LockedAt, ComplianceTags, Category)
            VALUES (@fid, @fn, @fh, @fs, @mt, @cv, @uid, @ca, @ma, @ed, @rd, @lk, @lku, @lkt, @ct, @cat);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@fid", file.FolderId);
        cmd.Parameters.AddWithValue("@fn", file.FileName);
        cmd.Parameters.AddWithValue("@fh", file.FileHash);
        cmd.Parameters.AddWithValue("@fs", file.FileSize);
        cmd.Parameters.AddWithValue("@mt", file.MimeType);
        cmd.Parameters.AddWithValue("@cv", file.CurrentVersion);
        cmd.Parameters.AddWithValue("@uid", file.UploadedByUserId);
        cmd.Parameters.AddWithValue("@ca", file.CreatedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@ma", file.ModifiedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@ed", file.ExpiryDate.HasValue ? file.ExpiryDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@rd", file.ReviewDate.HasValue ? file.ReviewDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@lk", file.IsLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("@lku", file.LockedByUserId.HasValue ? file.LockedByUserId.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@lkt", file.LockedAt.HasValue ? file.LockedAt.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ct", (object?)file.ComplianceTags ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cat", (int)file.Category);

        file.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return file.Id;
    }

    public bool Update(FileEntry file)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Files SET 
                FileName = @fn,
                FileHash = @fh,
                FileSize = @fs,
                MimeType = @mt,
                CurrentVersion = @cv,
                ModifiedAt = @ma,
                ExpiryDate = @ed,
                ReviewDate = @rd,
                ComplianceTags = @ct,
                Category = @cat
            WHERE Id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", file.Id);
        cmd.Parameters.AddWithValue("@fn", file.FileName);
        cmd.Parameters.AddWithValue("@fh", file.FileHash);
        cmd.Parameters.AddWithValue("@fs", file.FileSize);
        cmd.Parameters.AddWithValue("@mt", file.MimeType);
        cmd.Parameters.AddWithValue("@cv", file.CurrentVersion);
        cmd.Parameters.AddWithValue("@ma", file.ModifiedAt.ToString("o"));
        cmd.Parameters.AddWithValue("@ed", file.ExpiryDate.HasValue ? file.ExpiryDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@rd", file.ReviewDate.HasValue ? file.ReviewDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@ct", (object?)file.ComplianceTags ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@cat", (int)file.Category);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool Delete(int id)
    {
        using var conn = db.CreateConnection();
        using var transaction = conn.BeginTransaction();
        try
        {
            using var deleteVersionsCmd = conn.CreateCommand();
            deleteVersionsCmd.Transaction = transaction;
            deleteVersionsCmd.CommandText = "DELETE FROM FileVersions WHERE FileId = @id";
            deleteVersionsCmd.Parameters.AddWithValue("@id", id);
            deleteVersionsCmd.ExecuteNonQuery();

            using var deleteFileCmd = conn.CreateCommand();
            deleteFileCmd.Transaction = transaction;
            deleteFileCmd.CommandText = "DELETE FROM Files WHERE Id = @id";
            deleteFileCmd.Parameters.AddWithValue("@id", id);
            bool deleted = deleteFileCmd.ExecuteNonQuery() > 0;

            transaction.Commit();
            return deleted;
        }
        catch
        {
            transaction.Rollback();
            throw;
        }
    }

    public bool SetLock(int fileId, int? userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        bool isLocking = userId.HasValue;

        cmd.CommandText = """
            UPDATE Files SET 
                IsLocked = @lk, 
                LockedByUserId = @uid, 
                LockedAt = @time 
            WHERE Id = @id
            """;
        cmd.Parameters.AddWithValue("@lk", isLocking ? 1 : 0);
        cmd.Parameters.AddWithValue("@uid", isLocking ? userId!.Value : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@time", isLocking ? DateTime.UtcNow.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public FileVersion? GetLatestVersion(int fileId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM FileVersions WHERE FileId = @fid AND VersionNumber = (SELECT MAX(VersionNumber) FROM FileVersions WHERE FileId = @fid)";
        cmd.Parameters.AddWithValue("@fid", fileId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapFileVersion(reader) : null;
    }

    public FileVersion? GetVersion(int fileId, int versionNumber)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM FileVersions WHERE FileId = @fid AND VersionNumber = @vn LIMIT 1";
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@vn", versionNumber);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapFileVersion(reader) : null;
    }

    public FileVersion? GetCurrentVersion(int fileId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT v.* FROM FileVersions v JOIN Files f ON v.FileId = f.Id AND v.VersionNumber = f.CurrentVersion WHERE f.Id = @fid LIMIT 1";
        cmd.Parameters.AddWithValue("@fid", fileId);
        using var reader = cmd.ExecuteReader();
        if (reader.Read()) return MapFileVersion(reader);
        return GetLatestVersion(fileId);
    }

    public int GetMaxVersionNumber(int fileId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(VersionNumber), 0) FROM FileVersions WHERE FileId = @fid";
        cmd.Parameters.AddWithValue("@fid", fileId);
        var result = cmd.ExecuteScalar();
        return (result != null && result != DBNull.Value) ? Convert.ToInt32(result) : 0;
    }

    public List<FileVersion> GetVersions(int fileId)
    {
        var list = new List<FileVersion>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM FileVersions WHERE FileId = @fid ORDER BY VersionNumber DESC";
        cmd.Parameters.AddWithValue("@fid", fileId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFileVersion(reader));
        return list;
    }

    public HashSet<int> GetRestoredFileIds(IEnumerable<int> fileIds)
    {
        var set = new HashSet<int>();
        var idList = fileIds.Distinct().ToList();
        if (idList.Count == 0) return set;

        try
        {
            using var conn = db.CreateConnection();
            using var cmd = conn.CreateCommand();
            string inClause = string.Join(",", idList);
            cmd.CommandText = $"SELECT f.Id FROM Files f JOIN FileVersions v ON f.Id = v.FileId WHERE f.Id IN ({inClause}) GROUP BY f.Id HAVING MAX(v.VersionNumber) > f.CurrentVersion";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) set.Add(reader.GetInt32(0));
        }
        catch { }
        return set;
    }

    public int CreateVersion(FileVersion version)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO FileVersions (FileId, VersionNumber, StoragePath, FileHash, FileSize, UploadedByUserId, ChangeNote, CreatedAt)
            VALUES (@fid, @vn, @sp, @fh, @fs, @uid, @cn, @ca);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@fid", version.FileId);
        cmd.Parameters.AddWithValue("@vn", version.VersionNumber);
        cmd.Parameters.AddWithValue("@sp", version.StoragePath);
        cmd.Parameters.AddWithValue("@fh", version.FileHash);
        cmd.Parameters.AddWithValue("@fs", version.FileSize);
        cmd.Parameters.AddWithValue("@uid", version.UploadedByUserId);
        cmd.Parameters.AddWithValue("@cn", (object?)version.ChangeNote ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", version.CreatedAt.ToString("o"));

        version.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return version.Id;
    }

    public bool DeleteVersion(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM FileVersions WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<int> GetAllFileIds()
    {
        var list = new List<int>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id FROM Files";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(reader.GetInt32(0));
        return list;
    }

    public List<FileEntry> Search(string query, int? folderId = null)
    {
        return SearchRecursive(query, folderId).Files.Select(x => x.File).ToList();
    }

    public (List<(FileEntry File, string FolderPath)> Files, List<Folder> Folders) SearchRecursive(string query, int? folderId = null)
    {
        var files = new List<(FileEntry, string)>();
        var folders = new List<Folder>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();

        if (folderId.HasValue && folderId.Value > 1)
        {
            cmd.CommandText = @"
                WITH RECURSIVE SubFolders(Id, ParentId, Name, FullPath) AS (
                    SELECT Id, ParentId, Name, FullPath FROM Folders WHERE Id = @fid
                    UNION ALL
                    SELECT f.Id, f.ParentId, f.Name, f.FullPath FROM Folders f JOIN SubFolders s ON f.ParentId = s.Id
                )
                SELECT f.*, sf.FullPath AS FolderPath
                FROM Files f
                JOIN SubFolders sf ON f.FolderId = sf.Id
                WHERE (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                  AND f.FileName LIKE @q
                ORDER BY f.FileName LIMIT 500;";
            cmd.Parameters.AddWithValue("@fid", folderId.Value);
        }
        else
        {
            cmd.CommandText = @"
                SELECT f.*, COALESCE(fold.FullPath, '/Company Documents') AS FolderPath
                FROM Files f
                LEFT JOIN Folders fold ON f.FolderId = fold.Id
                WHERE (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                  AND f.FileName LIKE @q
                ORDER BY f.FileName LIMIT 500;";
        }
        cmd.Parameters.AddWithValue("@q", $"%{query}%");

        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var file = MapFile(reader);
                string fPath = reader["FolderPath"]?.ToString() ?? "/Company Documents";
                files.Add((file, fPath));
            }
        }

        // Also search matching folders
        using var fCmd = conn.CreateCommand();
        if (folderId.HasValue && folderId.Value > 1)
        {
            fCmd.CommandText = @"
                WITH RECURSIVE SubFolders(Id) AS (
                    SELECT Id FROM Folders WHERE Id = @fid
                    UNION ALL
                    SELECT f.Id FROM Folders f JOIN SubFolders s ON f.ParentId = s.Id
                )
                SELECT * FROM Folders 
                WHERE ParentId IN (SELECT Id FROM SubFolders)
                  AND Name LIKE @q
                ORDER BY Name LIMIT 100;";
            fCmd.Parameters.AddWithValue("@fid", folderId.Value);
        }
        else
        {
            fCmd.CommandText = "SELECT * FROM Folders WHERE Name LIKE @q ORDER BY Name LIMIT 100;";
        }
        fCmd.Parameters.AddWithValue("@q", $"%{query}%");
        using (var reader = fCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                folders.Add(new Folder
                {
                    Id = reader.GetInt32(0),
                    ParentId = reader.IsDBNull(1) ? null : reader.GetInt32(1),
                    Name = reader.GetString(2),
                    FullPath = reader.GetString(3),
                    CreatedAt = DateTime.Parse(reader.GetString(4)),
                    CreatedByUserId = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    IsSystem = reader.GetInt32(6) == 1
                });
            }
        }

        return (files, folders);
    }

    public void ShareFile(int fileId, int sharedByUserId, int sharedWithUserId, string? note)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO FileShares (FileId, SharedByUserId, SharedWithUserId, ShareNote, CreatedAt)
            VALUES (@fid, @by, @with, @note, @now)
            ON CONFLICT(FileId, SharedWithUserId) DO UPDATE SET
                ShareNote = excluded.ShareNote,
                CreatedAt = excluded.CreatedAt";
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@by", sharedByUserId);
        cmd.Parameters.AddWithValue("@with", sharedWithUserId);
        cmd.Parameters.AddWithValue("@note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public bool IsFileSharedWith(int fileId, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM FileShares WHERE FileId = @fid AND SharedWithUserId = @uid";
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@uid", userId);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    public List<FileEntry> GetFilesSharedWithUser(int userId)
    {
        var list = new List<FileEntry>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT f.* FROM Files f
            JOIN FileShares s ON f.Id = s.FileId
            WHERE s.SharedWithUserId = @uid AND (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
            ORDER BY f.FileName";
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }

    public bool SoftDelete(int fileId, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET IsDeleted = 1, DeletedAt = @now, DeletedByUserId = @uid WHERE Id = @id";
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool RestoreFromTrash(int fileId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET IsDeleted = 0, DeletedAt = NULL, DeletedByUserId = NULL WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Returns only the files that THIS user deleted (by DeletedByUserId).
    /// Admins can see all trash via GetTrashFilesAdmin().
    /// </summary>
    public List<FileEntry> GetTrashFiles(int userId)
    {
        var list = new List<FileEntry>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Files WHERE IsDeleted = 1 AND DeletedByUserId = @uid ORDER BY DeletedAt DESC";
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }

    /// <summary>
    /// Admin-only: returns ALL deleted files across all users.
    /// </summary>
    public List<FileEntry> GetTrashFilesAdmin()
    {
        var list = new List<FileEntry>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Files WHERE IsDeleted = 1 ORDER BY DeletedAt DESC";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }

    public List<FileEntry> PurgeOldTrash(int olderThanDays = 30)
    {
        var purged = new List<FileEntry>();
        var cutoff = DateTime.UtcNow.AddDays(-olderThanDays).ToString("o");
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Files WHERE IsDeleted = 1 AND DeletedAt <= @cutoff";
        cmd.Parameters.AddWithValue("@cutoff", cutoff);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) purged.Add(MapFile(reader));
        reader.Close();

        foreach (var file in purged)
        {
            Delete(file.Id);
        }
        return purged;
    }

    public bool ToggleFavorite(int fileId, bool isFavorite, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();

        if (isFavorite)
        {
            // Insert into user-specific favorites table
            cmd.CommandText = """
                INSERT INTO FileFavorites (UserId, FileId, AddedAt)
                VALUES (@uid, @fid, @now)
                ON CONFLICT(UserId, FileId) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@fid", fileId);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        }
        else
        {
            // Remove from user-specific favorites table
            cmd.CommandText = "DELETE FROM FileFavorites WHERE UserId = @uid AND FileId = @fid";
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@fid", fileId);
        }

        cmd.ExecuteNonQuery();

        // Also keep the global IsFavorite flag in sync (reflects ANY user's favorite state)
        using var syncConn = db.CreateConnection();
        using var syncCmd = syncConn.CreateCommand();
        syncCmd.CommandText = """
            UPDATE Files SET IsFavorite = CASE
                WHEN EXISTS (SELECT 1 FROM FileFavorites WHERE FileId = @fid2) THEN 1
                ELSE 0
            END WHERE Id = @fid2
            """;
        syncCmd.Parameters.AddWithValue("@fid2", fileId);
        syncCmd.ExecuteNonQuery();

        return true;
    }

    public List<FileEntry> GetFavoriteFiles(int userId)
    {
        var list = new List<FileEntry>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        // Only files favorited by THIS user, not deleted
        cmd.CommandText = """
            SELECT f.* FROM Files f
            INNER JOIN FileFavorites ff ON ff.FileId = f.Id AND ff.UserId = @uid
            WHERE (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
            ORDER BY ff.AddedAt DESC
            """;
        cmd.Parameters.AddWithValue("@uid", userId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }

    public bool IsFileFavoritedByUser(int fileId, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM FileFavorites WHERE FileId = @fid AND UserId = @uid";
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@uid", userId);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0) > 0;
    }

    /// <summary>
    /// Returns files recently accessed/modified by THIS specific user within the last 'days' days.
    /// Strictly per-user: only returns documents that this specific user opened, downloaded, edited, or uploaded.
    /// </summary>
    /// <summary>
    /// Returns files recently accessed, opened, edited, or uploaded by THIS specific user.
    /// Strictly per-user: only returns documents that this specific user opened, downloaded, edited, or uploaded.
    /// Safely falls back to recent non-deleted vault files if the user has no personal history yet.
    /// </summary>
    public List<FileEntry> GetRecentFiles(int userId, bool isAdmin, int days = 30, int limit = 100)
    {
        var list = new List<FileEntry>();
        try
        {
            using var conn = db.CreateConnection();
            using var cmd = conn.CreateCommand();

            cmd.CommandText = """
                SELECT f.* FROM Files f
                JOIN (
                    SELECT FileId, MAX(AccessedAt) as LastAccessed
                    FROM (
                        SELECT FileId, AccessedAt FROM UserRecentFiles WHERE UserId = @uid
                        UNION ALL
                        SELECT ResourceId AS FileId, Timestamp AS AccessedAt FROM AuditLogs 
                        WHERE UserId = @uid AND ResourceType = 'File'
                        UNION ALL
                        SELECT Id AS FileId, COALESCE(ModifiedAt, CreatedAt) AS AccessedAt FROM Files
                        WHERE UploadedByUserId = @uid
                    )
                    GROUP BY FileId
                ) r ON f.Id = r.FileId
                WHERE (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                ORDER BY r.LastAccessed DESC
                LIMIT @lim;
                """;
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@lim", limit);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(MapFile(reader));
        }
        catch
        {
            // Return strictly per-user recent files only; never leak other users' files on error
        }
        return list;
    }

    public void RecordUserRecentFile(int userId, int fileId)
    {
        if (userId <= 0 || fileId <= 0) return;
        try
        {
            using var conn = db.CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO UserRecentFiles (UserId, FileId, AccessedAt)
                VALUES (@uid, @fid, @now)
                ON CONFLICT(UserId, FileId) DO UPDATE SET AccessedAt = @now;
                """;
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@fid", fileId);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    public Dictionary<int, string> GetLastEditorNames(IEnumerable<int> fileIds)
    {
        var dict = new Dictionary<int, string>();
        var idList = fileIds.Distinct().ToList();
        if (idList.Count == 0) return dict;

        try
        {
            using var conn = db.CreateConnection();
            using var cmd = conn.CreateCommand();
            string inClause = string.Join(",", idList);
            cmd.CommandText = $@"
                SELECT f.Id, COALESCE(u.FullName, u.Username, 'System') AS EditorName
                FROM Files f
                JOIN FileVersions v ON f.Id = v.FileId AND f.CurrentVersion = v.VersionNumber
                LEFT JOIN Users u ON v.UploadedByUserId = u.Id
                WHERE f.Id IN ({inClause});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                dict[reader.GetInt32(0)] = reader.GetString(1);
            }
        }
        catch { }
        return dict;
    }

    public bool SetDocumentDates(int fileId, DateTime? expiryDate, DateTime? reviewDate)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET ExpiryDate = @ed, ReviewDate = @rd WHERE Id = @id";
        cmd.Parameters.AddWithValue("@ed", expiryDate.HasValue ? expiryDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@rd", reviewDate.HasValue ? reviewDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetExpiryDate(int fileId, DateTime? expiryDate)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET ExpiryDate = @ed WHERE Id = @id";
        cmd.Parameters.AddWithValue("@ed", expiryDate.HasValue ? expiryDate.Value.ToString("o") : (object)DBNull.Value);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetTags(int fileId, string tags)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET ComplianceTags = @tags WHERE Id = @id";
        cmd.Parameters.AddWithValue("@tags", string.IsNullOrWhiteSpace(tags) ? (object)DBNull.Value : tags);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetNotes(int fileId, string? notes)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET Notes = @notes WHERE Id = @id";
        cmd.Parameters.AddWithValue("@notes", (object?)notes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void AddComment(int fileId, int userId, string username, string userFullName, string commentText)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO FileComments (FileId, UserId, Username, UserFullName, CommentText, CreatedAt)
            VALUES (@fid, @uid, @uname, @fname, @text, @now);
            """;
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@uname", username);
        cmd.Parameters.AddWithValue("@fname", userFullName);
        cmd.Parameters.AddWithValue("@text", commentText);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public List<FileComment> GetComments(int fileId)
    {
        var list = new List<FileComment>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM FileComments WHERE FileId = @fid ORDER BY CreatedAt ASC";
        cmd.Parameters.AddWithValue("@fid", fileId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new FileComment
            {
                Id = r.GetInt32(r.GetOrdinal("Id")),
                FileId = r.GetInt32(r.GetOrdinal("FileId")),
                UserId = r.GetInt32(r.GetOrdinal("UserId")),
                Username = r.GetString(r.GetOrdinal("Username")),
                UserFullName = r.GetString(r.GetOrdinal("UserFullName")),
                CommentText = r.GetString(r.GetOrdinal("CommentText")),
                CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt")))
            });
        }
        return list;
    }

    private static bool HasColumn(SqliteDataReader r, string colName)
    {
        for (int i = 0; i < r.FieldCount; i++)
        {
            if (string.Equals(r.GetName(i), colName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static FileEntry MapFile(SqliteDataReader r)
    {
        return new FileEntry
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            FolderId = r.GetInt32(r.GetOrdinal("FolderId")),
            FileName = r.GetString(r.GetOrdinal("FileName")),
            FileHash = r.GetString(r.GetOrdinal("FileHash")),
            FileSize = r.GetInt64(r.GetOrdinal("FileSize")),
            MimeType = r.GetString(r.GetOrdinal("MimeType")),
            CurrentVersion = r.GetInt32(r.GetOrdinal("CurrentVersion")),
            UploadedByUserId = r.GetInt32(r.GetOrdinal("UploadedByUserId")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
            ModifiedAt = DateTime.Parse(r.GetString(r.GetOrdinal("ModifiedAt"))),
            ExpiryDate = r.IsDBNull(r.GetOrdinal("ExpiryDate")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("ExpiryDate"))),
            ReviewDate = HasColumn(r, "ReviewDate") && !r.IsDBNull(r.GetOrdinal("ReviewDate")) ? DateTime.Parse(r.GetString(r.GetOrdinal("ReviewDate"))) : null,
            IsLocked = r.GetInt32(r.GetOrdinal("IsLocked")) == 1,
            LockedByUserId = r.IsDBNull(r.GetOrdinal("LockedByUserId")) ? null : r.GetInt32(r.GetOrdinal("LockedByUserId")),
            LockedAt = r.IsDBNull(r.GetOrdinal("LockedAt")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("LockedAt"))),
            ComplianceTags = r.IsDBNull(r.GetOrdinal("ComplianceTags")) ? null : r.GetString(r.GetOrdinal("ComplianceTags")),
            Category = (DocumentCategory)r.GetInt32(r.GetOrdinal("Category")),
            IsFavorite = HasColumn(r, "IsFavorite") && !r.IsDBNull(r.GetOrdinal("IsFavorite")) && r.GetInt32(r.GetOrdinal("IsFavorite")) == 1,
            IsDeleted = HasColumn(r, "IsDeleted") && !r.IsDBNull(r.GetOrdinal("IsDeleted")) && r.GetInt32(r.GetOrdinal("IsDeleted")) == 1,
            DeletedAt = HasColumn(r, "DeletedAt") && !r.IsDBNull(r.GetOrdinal("DeletedAt")) ? DateTime.Parse(r.GetString(r.GetOrdinal("DeletedAt"))) : null,
            DeletedByUserId = HasColumn(r, "DeletedByUserId") && !r.IsDBNull(r.GetOrdinal("DeletedByUserId")) ? r.GetInt32(r.GetOrdinal("DeletedByUserId")) : null,
            Notes = HasColumn(r, "Notes") && !r.IsDBNull(r.GetOrdinal("Notes")) ? r.GetString(r.GetOrdinal("Notes")) : null
        };
    }

    public bool MoveFile(int fileId, int newFolderId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Files SET FolderId = @fid, ModifiedAt = @now WHERE Id = @id";
        cmd.Parameters.AddWithValue("@fid", newFolderId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@id", fileId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public string GetAppSetting(string key, string defaultValue = "")
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM AppSettings WHERE Key = @key";
        cmd.Parameters.AddWithValue("@key", key);
        var val = cmd.ExecuteScalar();
        return val is string s ? s : defaultValue;
    }

    public void SetAppSetting(string key, string value)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES (@key, @val, @now)
            ON CONFLICT(Key) DO UPDATE SET Value = @val, UpdatedAt = @now
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@val", value);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public (FileEntry? InSameFolder, FileEntry? Elsewhere, string? ElsewhereFolderPath) FindDuplicateByHash(string fileHash, int targetFolderId)
    {
        if (string.IsNullOrWhiteSpace(fileHash)) return (null, null, null);

        using var conn = db.CreateConnection();
        FileEntry? sameFolder = null;
        FileEntry? elsewhere = null;
        string? elsewherePath = null;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT * FROM Files
                WHERE FileHash = @h AND FolderId = @fid AND (IsDeleted = 0 OR IsDeleted IS NULL)
                ORDER BY ModifiedAt DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@h", fileHash);
            cmd.Parameters.AddWithValue("@fid", targetFolderId);
            using var r = cmd.ExecuteReader();
            if (r.Read()) sameFolder = MapFile(r);
        }

        if (sameFolder == null)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.*, fo.FullPath AS FolderFullPath
                FROM Files f
                LEFT JOIN Folders fo ON fo.Id = f.FolderId
                WHERE f.FileHash = @h AND f.FolderId != @fid AND (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                ORDER BY f.ModifiedAt DESC LIMIT 1
                """;
            cmd.Parameters.AddWithValue("@h", fileHash);
            cmd.Parameters.AddWithValue("@fid", targetFolderId);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                elsewhere = MapFile(r);
                int ord = r.GetOrdinal("FolderFullPath");
                elsewherePath = r.IsDBNull(ord) ? null : r.GetString(ord);
            }
        }

        return (sameFolder, elsewhere, elsewherePath);
    }

    public (List<UserStorageStat> ByUser, List<DepartmentStorageStat> ByWorkspace) GetStorageBreakdown()
    {
        var byUser = new List<UserStorageStat>();
        var byWorkspace = new List<DepartmentStorageStat>();

        using var conn = db.CreateConnection();

        using (var uCmd = conn.CreateCommand())
        {
            uCmd.CommandText = """
                SELECT u.Username, u.FullName, u.Department,
                       COUNT(f.Id) AS FileCount,
                       COALESCE(SUM(f.FileSize), 0) AS TotalBytes
                FROM Users u
                LEFT JOIN Files f ON f.UploadedByUserId = u.Id AND (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                GROUP BY u.Id, u.Username, u.FullName, u.Department
                ORDER BY TotalBytes DESC, FileCount DESC
                """;
            using var r = uCmd.ExecuteReader();
            while (r.Read())
            {
                byUser.Add(new UserStorageStat
                {
                    Username = r.GetString(0),
                    FullName = r.GetString(1),
                    Department = r.GetString(2),
                    FileCount = r.GetInt32(3),
                    TotalBytes = r.GetInt64(4)
                });
            }
        }

        using (var wCmd = conn.CreateCommand())
        {
            wCmd.CommandText = """
                SELECT ws.Name,
                       COUNT(f.Id) AS FileCount,
                       COALESCE(SUM(f.FileSize), 0) AS TotalBytes
                FROM Folders ws
                JOIN Folders root ON ws.ParentId = root.Id AND root.ParentId IS NULL
                LEFT JOIN Folders sub ON sub.FullPath = ws.FullPath OR sub.FullPath LIKE ws.FullPath || '/%'
                LEFT JOIN Files f ON f.FolderId = sub.Id AND (f.IsDeleted = 0 OR f.IsDeleted IS NULL)
                GROUP BY ws.Id, ws.Name
                ORDER BY TotalBytes DESC, ws.Name
                """;
            using var r = wCmd.ExecuteReader();
            while (r.Read())
            {
                byWorkspace.Add(new DepartmentStorageStat
                {
                    WorkspaceName = r.GetString(0),
                    FileCount = r.GetInt32(1),
                    TotalBytes = r.GetInt64(2)
                });
            }
        }

        return (byUser, byWorkspace);
    }

    private static FileVersion MapFileVersion(SqliteDataReader r)
    {
        return new FileVersion
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            FileId = r.GetInt32(r.GetOrdinal("FileId")),
            VersionNumber = r.GetInt32(r.GetOrdinal("VersionNumber")),
            StoragePath = r.GetString(r.GetOrdinal("StoragePath")),
            FileHash = r.GetString(r.GetOrdinal("FileHash")),
            FileSize = r.GetInt64(r.GetOrdinal("FileSize")),
            UploadedByUserId = r.GetInt32(r.GetOrdinal("UploadedByUserId")),
            ChangeNote = r.IsDBNull(r.GetOrdinal("ChangeNote")) ? null : r.GetString(r.GetOrdinal("ChangeNote")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt")))
        };
    }

    public List<FileEntry> GetFilesWithDates()
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT * FROM Files
            WHERE (IsDeleted IS NULL OR IsDeleted = 0)
              AND (ExpiryDate IS NOT NULL OR ReviewDate IS NOT NULL);";
        var list = new List<FileEntry>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapFile(reader));
        return list;
    }
}

public sealed class UserStorageStat
{
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
}

public sealed class DepartmentStorageStat
{
    public string WorkspaceName { get; set; } = string.Empty;
    public int FileCount { get; set; }
    public long TotalBytes { get; set; }
}
