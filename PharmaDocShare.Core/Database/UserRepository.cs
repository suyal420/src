using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Core.Database;

public sealed class UserRepository(DatabaseManager db)
{
    public User? GetById(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Users WHERE Id = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapUser(reader) : null;
    }

    public User? GetByUsername(string username)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM Users WHERE Username = @u LIMIT 1";
        cmd.Parameters.AddWithValue("@u", username);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapUser(reader) : null;
    }

    public List<User> GetAll(bool includeInactive = false)
    {
        var list = new List<User>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includeInactive ? "SELECT * FROM Users ORDER BY FullName" : "SELECT * FROM Users WHERE IsActive = 1 ORDER BY FullName";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) list.Add(MapUser(reader));
        return list;
    }

    public int Create(User user)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Users (Username, PasswordHash, FullName, Email, Role, Department, IsActive, IsApproved, Is2FAEnabled, TotpSecret, CreatedAt)
            VALUES (@u, @p, @fn, @e, @r, @d, @act, @app, @fa, @ts, @ca);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("@u", user.Username);
        cmd.Parameters.AddWithValue("@p", user.PasswordHash);
        cmd.Parameters.AddWithValue("@fn", user.FullName);
        cmd.Parameters.AddWithValue("@e", user.Email);
        cmd.Parameters.AddWithValue("@r", (int)user.Role);
        cmd.Parameters.AddWithValue("@d", user.Department);
        cmd.Parameters.AddWithValue("@act", user.IsActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@app", user.IsApproved ? 1 : 0);
        cmd.Parameters.AddWithValue("@fa", user.Is2FAEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@ts", (object?)user.TotpSecret ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ca", user.CreatedAt.ToString("o"));

        user.Id = Convert.ToInt32(cmd.ExecuteScalar());
        return user.Id;
    }

    public bool Update(User user)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Users SET
                FullName = @fn,
                Email = @e,
                Role = @r,
                Department = @d,
                IsActive = @act,
                IsApproved = @app,
                Is2FAEnabled = @fa,
                TotpSecret = @ts,
                PasswordHash = @p,
                FailedLoginAttempts = @fla,
                IsLockedOut = @ilo,
                LockedOutUntil = @lou
            WHERE Id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", user.Id);
        cmd.Parameters.AddWithValue("@fn", user.FullName);
        cmd.Parameters.AddWithValue("@e", user.Email);
        cmd.Parameters.AddWithValue("@r", (int)user.Role);
        cmd.Parameters.AddWithValue("@d", user.Department);
        cmd.Parameters.AddWithValue("@act", user.IsActive ? 1 : 0);
        cmd.Parameters.AddWithValue("@app", user.IsApproved ? 1 : 0);
        cmd.Parameters.AddWithValue("@fa", user.Is2FAEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@ts", (object?)user.TotpSecret ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@p", user.PasswordHash);
        cmd.Parameters.AddWithValue("@fla", user.FailedLoginAttempts);
        cmd.Parameters.AddWithValue("@ilo", user.IsLockedOut ? 1 : 0);
        cmd.Parameters.AddWithValue("@lou", user.LockedOutUntil.HasValue ? user.LockedOutUntil.Value.ToString("o") : DBNull.Value);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool Delete(int id)
    {
        // Soft delete for pharma audit compliance + remove from all user groups
        using var conn = db.CreateConnection();
        using (var delGrp = conn.CreateCommand())
        {
            delGrp.CommandText = "DELETE FROM UserGroups WHERE UserId = @id";
            delGrp.Parameters.AddWithValue("@id", id);
            delGrp.ExecuteNonQuery();
        }
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET IsActive = 0 WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool HardDelete(int id)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Users WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool UpdateLastLogin(int userId, string ipAddress)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Users SET 
                LastLoginAt = @now, 
                FailedLoginAttempts = 0, 
                IsLockedOut = 0, 
                LockedOutUntil = NULL 
            WHERE Id = @id
            """;
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@id", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool IncrementFailedLogins(int userId, int maxFailed = 5, int lockoutMinutes = 30)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT FailedLoginAttempts FROM Users WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", userId);
        int attempts = Convert.ToInt32(cmd.ExecuteScalar()) + 1;

        bool lockOut = attempts >= maxFailed;
        DateTime? lockUntil = lockOut ? DateTime.UtcNow.AddMinutes(lockoutMinutes) : null;

        using var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = """
            UPDATE Users SET 
                FailedLoginAttempts = @att, 
                IsLockedOut = @lock, 
                LockedOutUntil = @until 
            WHERE Id = @id
            """;
        updateCmd.Parameters.AddWithValue("@att", attempts);
        updateCmd.Parameters.AddWithValue("@lock", lockOut ? 1 : 0);
        updateCmd.Parameters.AddWithValue("@until", lockUntil.HasValue ? lockUntil.Value.ToString("o") : (object)DBNull.Value);
        updateCmd.Parameters.AddWithValue("@id", userId);
        return updateCmd.ExecuteNonQuery() > 0;
    }

    public void AddSearchHistory(int userId, string query, int maxEntries = 10)
    {
        string clean = (query ?? string.Empty).Trim();
        if (clean.Length < 2) return;

        using var conn = db.CreateConnection();
        using (var del = conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM UserSearchHistory WHERE UserId = @uid AND Query = @q COLLATE NOCASE";
            del.Parameters.AddWithValue("@uid", userId);
            del.Parameters.AddWithValue("@q", clean);
            del.ExecuteNonQuery();
        }
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = "INSERT INTO UserSearchHistory (UserId, Query, SearchedAt) VALUES (@uid, @q, @now)";
            ins.Parameters.AddWithValue("@uid", userId);
            ins.Parameters.AddWithValue("@q", clean);
            ins.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
            ins.ExecuteNonQuery();
        }
        using (var trim = conn.CreateCommand())
        {
            trim.CommandText = """
                DELETE FROM UserSearchHistory
                WHERE UserId = @uid AND Id NOT IN (
                    SELECT Id FROM UserSearchHistory WHERE UserId = @uid ORDER BY SearchedAt DESC LIMIT @lim
                )
                """;
            trim.Parameters.AddWithValue("@uid", userId);
            trim.Parameters.AddWithValue("@lim", maxEntries);
            trim.ExecuteNonQuery();
        }
    }

    public List<string> GetSearchHistory(int userId, int limit = 10)
    {
        var list = new List<string>();
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Query FROM UserSearchHistory WHERE UserId = @uid ORDER BY SearchedAt DESC LIMIT @lim";
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public void ClearSearchHistory(int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM UserSearchHistory WHERE UserId = @uid";
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.ExecuteNonQuery();
    }

    public bool ResetFailedLogins(int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET FailedLoginAttempts = 0 WHERE Id = @id";
        cmd.Parameters.AddWithValue("@id", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool SetApproval(int userId, bool isApproved, UserRole role, string? department)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        if (string.IsNullOrWhiteSpace(department))
        {
            cmd.CommandText = "UPDATE Users SET IsApproved = @app, Role = @r WHERE Id = @id";
        }
        else
        {
            cmd.CommandText = "UPDATE Users SET IsApproved = @app, Role = @r, Department = @d WHERE Id = @id";
            cmd.Parameters.AddWithValue("@d", department);
        }
        cmd.Parameters.AddWithValue("@app", isApproved ? 1 : 0);
        cmd.Parameters.AddWithValue("@r", (int)role);
        cmd.Parameters.AddWithValue("@id", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public bool UpdatePassword(int userId, string newPasswordHash)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET PasswordHash = @p, PasswordChangedAt = @now, FailedLoginAttempts = 0 WHERE Id = @id";
        cmd.Parameters.AddWithValue("@p", newPasswordHash);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@id", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static User MapUser(SqliteDataReader r)
    {
        int approvedOrdinal = -1;
        try { approvedOrdinal = r.GetOrdinal("IsApproved"); } catch { }

        int pwdChangedOrdinal = -1;
        try { pwdChangedOrdinal = r.GetOrdinal("PasswordChangedAt"); } catch { }

        return new User
        {
            Id = r.GetInt32(r.GetOrdinal("Id")),
            Username = r.GetString(r.GetOrdinal("Username")),
            PasswordHash = r.GetString(r.GetOrdinal("PasswordHash")),
            FullName = r.GetString(r.GetOrdinal("FullName")),
            Email = r.GetString(r.GetOrdinal("Email")),
            Role = (UserRole)r.GetInt32(r.GetOrdinal("Role")),
            Department = r.GetString(r.GetOrdinal("Department")),
            IsActive = r.GetInt32(r.GetOrdinal("IsActive")) == 1,
            IsApproved = approvedOrdinal >= 0 ? r.GetInt32(approvedOrdinal) == 1 : true,
            Is2FAEnabled = r.GetInt32(r.GetOrdinal("Is2FAEnabled")) == 1,
            TotpSecret = r.IsDBNull(r.GetOrdinal("TotpSecret")) ? null : r.GetString(r.GetOrdinal("TotpSecret")),
            CreatedAt = DateTime.Parse(r.GetString(r.GetOrdinal("CreatedAt"))),
            LastLoginAt = r.IsDBNull(r.GetOrdinal("LastLoginAt")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("LastLoginAt"))),
            FailedLoginAttempts = r.GetInt32(r.GetOrdinal("FailedLoginAttempts")),
            IsLockedOut = r.GetInt32(r.GetOrdinal("IsLockedOut")) == 1,
            LockedOutUntil = r.IsDBNull(r.GetOrdinal("LockedOutUntil")) ? null : DateTime.Parse(r.GetString(r.GetOrdinal("LockedOutUntil"))),
            PasswordChangedAt = pwdChangedOrdinal >= 0 && !r.IsDBNull(pwdChangedOrdinal) ? DateTime.Parse(r.GetString(pwdChangedOrdinal)) : null
        };
    }

    public List<PharmaDocShare.Core.Protocol.PersonalReminderDto> GetPersonalReminders(int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, Message, Frequency, NextDueAt, IsEnabled, CreatedAt, LastTriggeredAt
            FROM UserReminders
            WHERE UserId = @uid
            ORDER BY NextDueAt ASC;";
        cmd.Parameters.AddWithValue("@uid", userId);

        var list = new List<PharmaDocShare.Core.Protocol.PersonalReminderDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PharmaDocShare.Core.Protocol.PersonalReminderDto
            {
                Id = r.GetString(0),
                Message = r.GetString(1),
                Frequency = r.GetString(2),
                NextDueAt = DateTime.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                IsEnabled = r.GetInt32(4) == 1,
                CreatedAt = DateTime.Parse(r.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind),
                LastTriggeredAt = r.IsDBNull(6) ? null : DateTime.Parse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind)
            });
        }
        return list;
    }

    public void SavePersonalReminders(int userId, List<PharmaDocShare.Core.Protocol.PersonalReminderDto> reminders)
    {
        using var conn = db.CreateConnection();
        using var tx = conn.BeginTransaction();

        using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM UserReminders WHERE UserId = @uid;";
            del.Parameters.AddWithValue("@uid", userId);
            del.ExecuteNonQuery();
        }

        foreach (var item in reminders)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"
                INSERT INTO UserReminders (Id, UserId, Message, Frequency, NextDueAt, IsEnabled, CreatedAt, LastTriggeredAt)
                VALUES (@id, @uid, @msg, @freq, @due, @enabled, @created, @last);";
            ins.Parameters.AddWithValue("@id", string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N")[..12] : item.Id);
            ins.Parameters.AddWithValue("@uid", userId);
            ins.Parameters.AddWithValue("@msg", item.Message ?? string.Empty);
            ins.Parameters.AddWithValue("@freq", string.IsNullOrWhiteSpace(item.Frequency) ? "Daily" : item.Frequency);
            ins.Parameters.AddWithValue("@due", item.NextDueAt.ToString("O"));
            ins.Parameters.AddWithValue("@enabled", item.IsEnabled ? 1 : 0);
            ins.Parameters.AddWithValue("@created", (item.CreatedAt == default ? DateTime.Now : item.CreatedAt).ToString("O"));
            ins.Parameters.AddWithValue("@last", item.LastTriggeredAt.HasValue ? item.LastTriggeredAt.Value.ToString("O") : DBNull.Value);
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public bool LockUserImmediately(int userId, int lockoutMinutes = 30)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Users SET IsLockedOut = 1, LockedOutUntil = @until WHERE Id = @id;";
        cmd.Parameters.AddWithValue("@until", DateTime.UtcNow.AddMinutes(lockoutMinutes).ToString("o"));
        cmd.Parameters.AddWithValue("@id", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<PharmaDocShare.Core.Protocol.TeamTaskReminderDto> GetTeamRemindersForUser(int userId, string department, bool isAdmin)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = isAdmin
            ? @"SELECT t.Id, t.AssignedByUserId, t.AssignedByName, t.TargetUserId, COALESCE(u.FullName, ''), t.TargetDepartment, t.Message, t.Frequency, t.NextDueAt, t.IsEnabled, t.CreatedAt
                FROM TeamTaskReminders t
                LEFT JOIN Users u ON u.Id = t.TargetUserId
                ORDER BY t.NextDueAt ASC;"
            : @"SELECT t.Id, t.AssignedByUserId, t.AssignedByName, t.TargetUserId, COALESCE(u.FullName, ''), t.TargetDepartment, t.Message, t.Frequency, t.NextDueAt, t.IsEnabled, t.CreatedAt
                FROM TeamTaskReminders t
                LEFT JOIN Users u ON u.Id = t.TargetUserId
                WHERE t.TargetUserId = @uid
                   OR (t.TargetUserId IS NULL AND (t.TargetDepartment = '' OR LOWER(t.TargetDepartment) = 'all' OR LOWER(t.TargetDepartment) = LOWER(@dept)))
                ORDER BY t.NextDueAt ASC;";
        if (!isAdmin)
        {
            cmd.Parameters.AddWithValue("@uid", userId);
            cmd.Parameters.AddWithValue("@dept", department ?? string.Empty);
        }

        var list = new List<PharmaDocShare.Core.Protocol.TeamTaskReminderDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PharmaDocShare.Core.Protocol.TeamTaskReminderDto
            {
                Id = r.GetString(0),
                AssignedByUserId = r.GetInt32(1),
                AssignedByName = r.GetString(2),
                TargetUserId = r.IsDBNull(3) ? null : r.GetInt32(3),
                TargetUserName = r.GetString(4),
                TargetDepartment = r.GetString(5),
                Message = r.GetString(6),
                Frequency = r.GetString(7),
                NextDueAt = DateTime.Parse(r.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind),
                IsEnabled = r.GetInt32(9) == 1,
                CreatedAt = DateTime.Parse(r.GetString(10), null, System.Globalization.DateTimeStyles.RoundtripKind)
            });
        }
        return list;
    }

    public void AddTeamReminder(PharmaDocShare.Core.Protocol.TeamTaskReminderDto item)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO TeamTaskReminders (Id, AssignedByUserId, AssignedByName, TargetUserId, TargetDepartment, Message, Frequency, NextDueAt, IsEnabled, CreatedAt)
            VALUES (@id, @byId, @byName, @targetId, @dept, @msg, @freq, @due, @enabled, @created);";
        cmd.Parameters.AddWithValue("@id", string.IsNullOrWhiteSpace(item.Id) ? Guid.NewGuid().ToString("N")[..12] : item.Id);
        cmd.Parameters.AddWithValue("@byId", item.AssignedByUserId);
        cmd.Parameters.AddWithValue("@byName", item.AssignedByName ?? string.Empty);
        cmd.Parameters.AddWithValue("@targetId", item.TargetUserId.HasValue ? item.TargetUserId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@dept", item.TargetDepartment ?? string.Empty);
        cmd.Parameters.AddWithValue("@msg", item.Message ?? string.Empty);
        cmd.Parameters.AddWithValue("@freq", string.IsNullOrWhiteSpace(item.Frequency) ? "Daily" : item.Frequency);
        cmd.Parameters.AddWithValue("@due", item.NextDueAt.ToString("O"));
        cmd.Parameters.AddWithValue("@enabled", item.IsEnabled ? 1 : 0);
        cmd.Parameters.AddWithValue("@created", (item.CreatedAt == default ? DateTime.Now : item.CreatedAt).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public bool DeleteTeamReminder(string id, int requesterId, bool isAdmin)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = isAdmin
            ? "DELETE FROM TeamTaskReminders WHERE Id = @id;"
            : "DELETE FROM TeamTaskReminders WHERE Id = @id AND AssignedByUserId = @uid;";
        cmd.Parameters.AddWithValue("@id", id);
        if (!isAdmin) cmd.Parameters.AddWithValue("@uid", requesterId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void AssignSopAcknowledgements(int fileId, int fileVersion, int assignedByUserId, IEnumerable<int> targetUserIds)
    {
        using var conn = db.CreateConnection();
        using var tx = conn.BeginTransaction();
        string now = DateTime.UtcNow.ToString("o");
        foreach (int uid in targetUserIds.Distinct())
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR IGNORE INTO SopAcknowledgements (FileId, FileVersion, TargetUserId, AssignedByUserId, AssignedAt)
                VALUES (@fid, @ver, @uid, @byId, @now);";
            cmd.Parameters.AddWithValue("@fid", fileId);
            cmd.Parameters.AddWithValue("@ver", fileVersion);
            cmd.Parameters.AddWithValue("@uid", uid);
            cmd.Parameters.AddWithValue("@byId", assignedByUserId);
            cmd.Parameters.AddWithValue("@now", now);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public bool SignSopAcknowledgement(int fileId, int fileVersion, int userId)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE SopAcknowledgements
            SET AcknowledgedAt = @now
            WHERE FileId = @fid AND FileVersion = @ver AND TargetUserId = @uid AND AcknowledgedAt IS NULL;";
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("@fid", fileId);
        cmd.Parameters.AddWithValue("@ver", fileVersion);
        cmd.Parameters.AddWithValue("@uid", userId);
        return cmd.ExecuteNonQuery() > 0;
    }

    public List<PharmaDocShare.Core.Protocol.SopAssignmentSummaryDto> GetSopAcknowledgementSummaries(int currentUserId, bool isAdmin)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT s.FileId, f.FileName, COALESCE(fo.FullPath, '/Company Documents'), s.FileVersion,
                   s.TargetUserId, COALESCE(u.FullName, u.Username), s.AcknowledgedAt
            FROM SopAcknowledgements s
            INNER JOIN Files f ON f.Id = s.FileId AND (f.IsDeleted IS NULL OR f.IsDeleted = 0)
            LEFT JOIN Folders fo ON fo.Id = f.FolderId
            INNER JOIN Users u ON u.Id = s.TargetUserId
            ORDER BY s.AssignedAt DESC;";

        var map = new Dictionary<(int FileId, int Version), PharmaDocShare.Core.Protocol.SopAssignmentSummaryDto>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            int fid = r.GetInt32(0);
            string fname = r.GetString(1);
            string fpath = r.GetString(2);
            int ver = r.GetInt32(3);
            int uid = r.GetInt32(4);
            string uname = r.GetString(5);
            bool acked = !r.IsDBNull(6);

            var key = (fid, ver);
            if (!map.TryGetValue(key, out var dto))
            {
                dto = new PharmaDocShare.Core.Protocol.SopAssignmentSummaryDto
                {
                    FileId = fid,
                    FileName = fname,
                    FolderPath = fpath,
                    FileVersion = ver
                };
                map[key] = dto;
            }

            dto.TotalAssigned++;
            if (acked)
            {
                dto.CompletedCount++;
                dto.CompletedUsers.Add(uname);
            }
            else
            {
                dto.PendingUsers.Add(uname);
            }

            if (uid == currentUserId)
            {
                dto.CurrentUserAssigned = true;
                if (acked) dto.CurrentUserCompleted = true;
            }
        }

        return isAdmin
            ? map.Values.ToList()
            : map.Values.Where(x => x.CurrentUserAssigned).ToList();
    }

    public void AddUserNotification(int userId, string type, string title, string message, int? fileId = null, string? folderPath = null)
    {
        using var conn = db.CreateConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO UserNotifications (UserId, Type, Title, Message, FileId, FolderPath, CreatedAt, IsDelivered)
            VALUES (@uid, @type, @title, @msg, @fid, @fpath, @now, 0);";
        cmd.Parameters.AddWithValue("@uid", userId);
        cmd.Parameters.AddWithValue("@type", type ?? "FileShared");
        cmd.Parameters.AddWithValue("@title", title ?? string.Empty);
        cmd.Parameters.AddWithValue("@msg", message ?? string.Empty);
        cmd.Parameters.AddWithValue("@fid", fileId.HasValue ? fileId.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("@fpath", !string.IsNullOrWhiteSpace(folderPath) ? folderPath : DBNull.Value);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public List<PharmaDocShare.Core.Protocol.PendingUserNotificationDto> PopUndeliveredNotifications(int userId)
    {
        using var conn = db.CreateConnection();
        using var tx = conn.BeginTransaction();
        var list = new List<PharmaDocShare.Core.Protocol.PendingUserNotificationDto>();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
                SELECT Id, Type, Title, Message, FileId, FolderPath, CreatedAt
                FROM UserNotifications
                WHERE UserId = @uid AND IsDelivered = 0
                ORDER BY CreatedAt DESC;";
            cmd.Parameters.AddWithValue("@uid", userId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new PharmaDocShare.Core.Protocol.PendingUserNotificationDto
                {
                    Id = r.GetInt32(0),
                    Type = r.GetString(1),
                    Title = r.GetString(2),
                    Message = r.GetString(3),
                    FileId = r.IsDBNull(4) ? null : r.GetInt32(4),
                    FolderPath = r.IsDBNull(5) ? null : r.GetString(5),
                    CreatedAt = DateTime.Parse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind)
                });
            }
        }

        if (list.Count > 0)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE UserNotifications SET IsDelivered = 1 WHERE UserId = @uid AND IsDelivered = 0;";
            upd.Parameters.AddWithValue("@uid", userId);
            upd.ExecuteNonQuery();
        }

        tx.Commit();
        return list;
    }
}

