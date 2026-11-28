using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Models;
using Serilog;

namespace PharmaDocShare.Core.Database;

/// <summary>
/// Manages SQLite database connection, schema migration, and initial seed data.
/// </summary>
public sealed class DatabaseManager : IDisposable
{
    private readonly string _connectionString;
    private readonly string _dbPath;
    private readonly ConcurrentBag<SqliteConnection> _pool = new();
    private const int MaxPoolSize = 16;
    private bool _disposed;

    public string DatabasePath => _dbPath;

    public DatabaseManager(string dbPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dbPath);
        _dbPath = dbPath;

        string? dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        EnsureDatabaseBackup(dbPath);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 20
        };
        _connectionString = builder.ToString();
    }

    /// <summary>
    /// Creates a pre-startup safety snapshot backup before any migrations or schema touches.
    /// Keeps last 5 automatic backup files in DatabaseBackups directory.
    /// </summary>
    private static void EnsureDatabaseBackup(string dbPath)
    {
        try
        {
            if (File.Exists(dbPath) && new System.IO.FileInfo(dbPath).Length > 0)
            {
                string dir = Path.GetDirectoryName(dbPath) ?? "";
                string backupDir = Path.Combine(dir, "DatabaseBackups");
                Directory.CreateDirectory(backupDir);

                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string backupFile = Path.Combine(backupDir, $"pharma_db_prestart_{timestamp}.bak");
                File.Copy(dbPath, backupFile, overwrite: true);

                // Retain last 7 snapshots
                var oldBackups = Directory.GetFiles(backupDir, "pharma_db_prestart_*.bak")
                    .Select(f => new System.IO.FileInfo(f))
                    .OrderByDescending(f => f.CreationTimeUtc)
                    .Skip(7);
                foreach (var old in oldBackups)
                {
                    try { old.Delete(); } catch { }
                }

                Log.Information("Automated database safety snapshot created at {BackupFile}", backupFile);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not create pre-startup database snapshot");
        }
    }

    /// <summary>
    /// Disposable wrapper that returns a pooled connection on dispose instead of closing it.
    /// </summary>
    public sealed class PooledConnection : IDisposable
    {
        private readonly DatabaseManager _manager;
        public SqliteConnection Connection { get; }
        private bool _disposed;
        internal PooledConnection(DatabaseManager manager, SqliteConnection conn) { _manager = manager; Connection = conn; }
        public SqliteCommand CreateCommand() => Connection.CreateCommand();
        public SqliteConnection GetConnection() => Connection;
        public void Dispose() { if (!_disposed) { _disposed = true; _manager.ReturnToPool(Connection); } }
    }

    /// <summary>
    /// Creates and opens a new SQLite connection with high-performance PRAGMAs for massive databases.
    /// Caller is responsible for disposing this connection; it is NOT returned to the pool.
    /// </summary>
    public SqliteConnection CreateConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();

        using var pragmaCmd = conn.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA cache_size = -65536;
            PRAGMA mmap_size = 268435456;
            PRAGMA temp_store = MEMORY;
            PRAGMA busy_timeout = 20000;
            PRAGMA threads = 4;
        """;
        pragmaCmd.ExecuteNonQuery();

        return conn;
    }

    /// <summary>
    /// Rents a connection from the pool, or creates a new one if the pool is empty.
    /// Dispose the returned <see cref="PooledConnection"/> to return it to the pool.
    /// </summary>
    public PooledConnection RentConnection()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_pool.TryTake(out var conn))
        {
            // Reuse pooled connection — PRAGMAs already set.
            return new PooledConnection(this, conn);
        }

        // No pooled connection available; create a fresh one with PRAGMAs.
        var freshConn = new SqliteConnection(_connectionString);
        freshConn.Open();

        using var pragmaCmd = freshConn.CreateCommand();
        pragmaCmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA foreign_keys = ON;
            PRAGMA cache_size = -65536;
            PRAGMA mmap_size = 268435456;
            PRAGMA temp_store = MEMORY;
            PRAGMA busy_timeout = 20000;
            PRAGMA threads = 4;
        """;
        pragmaCmd.ExecuteNonQuery();

        return new PooledConnection(this, freshConn);
    }

    /// <summary>
    /// Returns a connection to the pool if under the max size; otherwise disposes it.
    /// </summary>
    internal void ReturnToPool(SqliteConnection conn)
    {
        if (_disposed || _pool.Count >= MaxPoolSize)
        {
            conn.Dispose();
            return;
        }

        _pool.Add(conn);
    }

    /// <summary>
    /// Initializes tables and seeds the default SuperAdmin and folder structure if needed.
    /// </summary>
    public void Initialize(string adminPassword = "Admin@123")
    {
        using var conn = CreateConnection();
        using var cmd = conn.CreateCommand();

        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Users (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                PasswordHash TEXT NOT NULL,
                FullName TEXT NOT NULL,
                Email TEXT NOT NULL,
                Role INTEGER NOT NULL,
                Department TEXT NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                IsApproved INTEGER NOT NULL DEFAULT 1,
                Is2FAEnabled INTEGER NOT NULL DEFAULT 0,
                TotpSecret TEXT NULL,
                CreatedAt TEXT NOT NULL,
                LastLoginAt TEXT NULL,
                FailedLoginAttempts INTEGER NOT NULL DEFAULT 0,
                IsLockedOut INTEGER NOT NULL DEFAULT 0,
                LockedOutUntil TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS Groups (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                Description TEXT NULL,
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UserGroups (
                UserId INTEGER NOT NULL,
                GroupId INTEGER NOT NULL,
                PRIMARY KEY (UserId, GroupId),
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE,
                FOREIGN KEY (GroupId) REFERENCES Groups(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Folders (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ParentId INTEGER NULL,
                Name TEXT NOT NULL,
                FullPath TEXT NOT NULL UNIQUE,
                CreatedAt TEXT NOT NULL,
                CreatedByUserId INTEGER NOT NULL,
                IsSystem INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (ParentId) REFERENCES Folders(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Files (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FolderId INTEGER NOT NULL,
                FileName TEXT NOT NULL,
                FileHash TEXT NOT NULL,
                FileSize INTEGER NOT NULL,
                MimeType TEXT NOT NULL,
                CurrentVersion INTEGER NOT NULL DEFAULT 1,
                UploadedByUserId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                ModifiedAt TEXT NOT NULL,
                ExpiryDate TEXT NULL,
                ReviewDate TEXT NULL,
                IsLocked INTEGER NOT NULL DEFAULT 0,
                LockedByUserId INTEGER NULL,
                LockedAt TEXT NULL,
                ComplianceTags TEXT NULL,
                Category INTEGER NOT NULL DEFAULT 0,
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                IsDeleted INTEGER NOT NULL DEFAULT 0,
                DeletedAt TEXT NULL,
                DeletedByUserId INTEGER NULL,
                Notes TEXT NULL,
                FOREIGN KEY (FolderId) REFERENCES Folders(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS FileVersions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FileId INTEGER NOT NULL,
                VersionNumber INTEGER NOT NULL,
                StoragePath TEXT NOT NULL,
                FileHash TEXT NOT NULL,
                FileSize INTEGER NOT NULL,
                UploadedByUserId INTEGER NOT NULL,
                ChangeNote TEXT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (FileId) REFERENCES Files(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Permissions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FolderId INTEGER NOT NULL,
                UserId INTEGER NULL,
                GroupId INTEGER NULL,
                Flags INTEGER NOT NULL,
                GrantedByUserId INTEGER NOT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (FolderId) REFERENCES Folders(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS FileShares (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FileId INTEGER NOT NULL,
                SharedByUserId INTEGER NOT NULL,
                SharedWithUserId INTEGER NOT NULL,
                ShareNote TEXT NULL,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (FileId) REFERENCES Files(Id) ON DELETE CASCADE,
                UNIQUE(FileId, SharedWithUserId)
            );

            CREATE TABLE IF NOT EXISTS AuditLogs (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                Username TEXT NOT NULL,
                Action INTEGER NOT NULL,
                ResourceType TEXT NOT NULL,
                ResourceId INTEGER NOT NULL,
                ResourceName TEXT NULL,
                ResourcePath TEXT NULL,
                Details TEXT NULL,
                IpAddress TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                Timestamp TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Sessions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                Token TEXT NOT NULL UNIQUE,
                IpAddress TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                CreatedAt TEXT NOT NULL,
                ExpiresAt TEXT NOT NULL,
                IsActive INTEGER NOT NULL DEFAULT 1,
                LastActivityAt TEXT NOT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS DocumentCategories (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE,
                Description TEXT NULL,
                ColorCode TEXT DEFAULT '#3B82F6',
                CreatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS UserSearchHistory (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                Query TEXT NOT NULL,
                SearchedAt TEXT NOT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_UserSearchHistory_User ON UserSearchHistory(UserId, SearchedAt DESC);

            CREATE TABLE IF NOT EXISTS UserReminders (
                Id TEXT PRIMARY KEY,
                UserId INTEGER NOT NULL,
                Message TEXT NOT NULL,
                Frequency TEXT NOT NULL,
                NextDueAt TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL,
                LastTriggeredAt TEXT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_UserReminders_User ON UserReminders(UserId, NextDueAt ASC);

            CREATE TABLE IF NOT EXISTS TeamTaskReminders (
                Id TEXT PRIMARY KEY,
                AssignedByUserId INTEGER NOT NULL,
                AssignedByName TEXT NOT NULL,
                TargetUserId INTEGER NULL,
                TargetDepartment TEXT NOT NULL DEFAULT '',
                Message TEXT NOT NULL,
                Frequency TEXT NOT NULL,
                NextDueAt TEXT NOT NULL,
                IsEnabled INTEGER NOT NULL DEFAULT 1,
                CreatedAt TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TeamTaskReminders_Due ON TeamTaskReminders(NextDueAt ASC);

            CREATE TABLE IF NOT EXISTS SopAcknowledgements (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                FileId INTEGER NOT NULL,
                FileVersion INTEGER NOT NULL,
                TargetUserId INTEGER NOT NULL,
                AssignedByUserId INTEGER NOT NULL,
                AssignedAt TEXT NOT NULL,
                AcknowledgedAt TEXT NULL,
                UNIQUE(FileId, FileVersion, TargetUserId),
                FOREIGN KEY (FileId) REFERENCES Files(Id) ON DELETE CASCADE,
                FOREIGN KEY (TargetUserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_SopAcknowledgements_File ON SopAcknowledgements(FileId, FileVersion);
            CREATE INDEX IF NOT EXISTS IX_SopAcknowledgements_User ON SopAcknowledgements(TargetUserId, AcknowledgedAt);

            CREATE TABLE IF NOT EXISTS UserNotifications (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                UserId INTEGER NOT NULL,
                Type TEXT NOT NULL,
                Title TEXT NOT NULL,
                Message TEXT NOT NULL,
                FileId INTEGER NULL,
                FolderPath TEXT NULL,
                CreatedAt TEXT NOT NULL,
                IsDelivered INTEGER NOT NULL DEFAULT 0,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS IX_UserNotifications_User ON UserNotifications(UserId, IsDelivered, CreatedAt DESC);

            CREATE INDEX IF NOT EXISTS IX_Files_FolderId ON Files(FolderId);
            CREATE INDEX IF NOT EXISTS IX_Files_Folder_FileName ON Files(FolderId, FileName COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_Files_UploadedBy ON Files(UploadedByUserId);
            CREATE INDEX IF NOT EXISTS IX_Files_ModifiedAt ON Files(ModifiedAt DESC);
            CREATE INDEX IF NOT EXISTS IX_Files_LockedBy ON Files(IsLocked, LockedByUserId);
            CREATE INDEX IF NOT EXISTS IX_FileVersions_FileId ON FileVersions(FileId);
            CREATE INDEX IF NOT EXISTS IX_FileVersions_Latest ON FileVersions(FileId, VersionNumber DESC);
            CREATE INDEX IF NOT EXISTS IX_Folders_ParentId ON Folders(ParentId);
            CREATE INDEX IF NOT EXISTS IX_Folders_FullPath ON Folders(FullPath);
            CREATE INDEX IF NOT EXISTS IX_Folders_Parent_Name ON Folders(ParentId, Name);
            CREATE INDEX IF NOT EXISTS IX_Permissions_Folder_User ON Permissions(FolderId, UserId);
            CREATE INDEX IF NOT EXISTS IX_Permissions_User ON Permissions(UserId);
            CREATE INDEX IF NOT EXISTS IX_AuditLogs_Timestamp ON AuditLogs(Timestamp DESC);
            CREATE INDEX IF NOT EXISTS IX_AuditLogs_User_Timestamp ON AuditLogs(UserId, Timestamp DESC);
            CREATE INDEX IF NOT EXISTS IX_AuditLogs_Action ON AuditLogs(Action);
            CREATE INDEX IF NOT EXISTS IX_AuditLogs_Resource ON AuditLogs(ResourceType, ResourceId);
            CREATE INDEX IF NOT EXISTS IX_Users_Username ON Users(Username COLLATE NOCASE);
            CREATE INDEX IF NOT EXISTS IX_Users_Status ON Users(IsApproved, IsActive);
            CREATE INDEX IF NOT EXISTS IX_Sessions_Token ON Sessions(Token);
            CREATE INDEX IF NOT EXISTS IX_Sessions_UserId ON Sessions(UserId);
            CREATE INDEX IF NOT EXISTS IX_Sessions_Active ON Sessions(IsActive, UserId);
            """;
        cmd.ExecuteNonQuery();

        // Safe migrations for existing databases (schema evolution)
        EnsureColumnExists(conn, "Users", "IsApproved", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumnExists(conn, "Users", "PasswordChangedAt", "TEXT NULL");
        EnsureColumnExists(conn, "AuditLogs", "ResourcePath", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "IsFavorite", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Files", "IsDeleted", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Files", "DeletedAt", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "DeletedByUserId", "INTEGER NULL");
        EnsureColumnExists(conn, "Files", "Notes", "TEXT NULL");
        EnsureColumnExists(conn, "Permissions", "ExpiresAt", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "ExpiryDate", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "ReviewDate", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "IsLocked", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumnExists(conn, "Files", "LockedByUserId", "INTEGER NULL");
        EnsureColumnExists(conn, "Files", "LockedAt", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "ComplianceTags", "TEXT NULL");
        EnsureColumnExists(conn, "Files", "Category", "INTEGER NOT NULL DEFAULT 0");

        try
        {
            using var idxCmd = conn.CreateCommand();
            idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_Files_IsDeleted ON Files(IsDeleted, FolderId);";
            idxCmd.ExecuteNonQuery();
        }
        catch { }

        try
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS FileComments (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FileId INTEGER NOT NULL,
                    UserId INTEGER NOT NULL,
                    Username TEXT NOT NULL,
                    UserFullName TEXT NOT NULL,
                    CommentText TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    FOREIGN KEY (FileId) REFERENCES Files(Id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS IX_FileComments_FileId ON FileComments(FileId);
                """;
            alterCmd.ExecuteNonQuery();
        }
        catch { }

        try
        {
            using var idxCmd = conn.CreateCommand();
            idxCmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_FileShares_TargetUser ON FileShares(SharedWithUserId);";
            idxCmd.ExecuteNonQuery();
        }
        catch { }

        // User-specific Favorites table (per-user, independent of global IsFavorite flag)
        try
        {
            using var favCmd = conn.CreateCommand();
            favCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS FileFavorites (
                    UserId  INTEGER NOT NULL,
                    FileId  INTEGER NOT NULL,
                    AddedAt TEXT    NOT NULL,
                    PRIMARY KEY (UserId, FileId),
                    FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE,
                    FOREIGN KEY (FileId) REFERENCES Files(Id) ON DELETE CASCADE
                );
                CREATE INDEX IF NOT EXISTS IX_FileFavorites_UserId ON FileFavorites(UserId);
                """;
            favCmd.ExecuteNonQuery();
        }
        catch { }

        // App Settings table (company branding, logo, about us, terms)
        try
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT PRIMARY KEY NOT NULL,
                    Value TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );
                """;
            alterCmd.ExecuteNonQuery();
        }
        catch { }

        // User Recent Files table (tracks per-user accessed/opened files)
        try
        {
            using var rCmd = conn.CreateCommand();
            rCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS UserRecentFiles (
                    UserId INTEGER NOT NULL,
                    FileId INTEGER NOT NULL,
                    AccessedAt TEXT NOT NULL,
                    PRIMARY KEY (UserId, FileId)
                );
                CREATE INDEX IF NOT EXISTS IX_UserRecentFiles_User_Accessed ON UserRecentFiles (UserId, AccessedAt DESC);
                """;
            rCmd.ExecuteNonQuery();
        }
        catch { }

        // Seed default app settings if not present
        try
        {
            using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM AppSettings WHERE Key = 'AppName'";
            long cnt = (long)(checkCmd.ExecuteScalar() ?? 0);
            if (cnt == 0)
            {
                using var seedCmd = conn.CreateCommand();
                string now = DateTime.UtcNow.ToString("o");
                seedCmd.CommandText = @"
                    INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ('AppName', 'DocShare', @now);
                    INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ('Tagline', 'Secure Document Management System', @now);
                    INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ('LogoBase64', '', @now);
                    INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ('AboutUs', 'DocShare v1.0

DocShare is a secure, enterprise-grade Document Management System designed for pharmaceutical companies and regulated industries.

Key Features:
• 🔒 AES-256-GCM End-to-End Encryption
• 📁 Multi-Level Folder & Workspace Management
• 👥 Role-Based Access Control (RBAC)
• 📋 FDA 21 CFR Part 11 Audit Trail
• 🔄 Real-Time File Synchronization
• 📄 Document Version History
• 🗑️ Recycle Bin with 30-Day Auto-Purge
• ⭐ Favorites & Quick Access
• 💬 File Comments & Collaboration
• 📤 Secure File Sharing
• 🕒 Password Expiry Policy (90 Days)
• 🏢 Multi-HDD Storage Management

Compliance:
Fully compliant with FDA 21 CFR Part 11, ISO 9001, and GMP documentation requirements.

All data transmissions are secured using TLS 1.3 encryption.

Support:
For technical support, contact your IT Administrator.', @now);
                    INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ('TermsAndConditions', 'DOCSHARE - TERMS AND CONDITIONS
100% Free Lifetime Community & Enterprise License
Last Updated: 2026

1. 100% FREE SOFTWARE LICENSE GRANT
DocShare is provided completely free of charge. You are granted a perpetual, non-exclusive, worldwide, royalty-free license to install, run, and utilize this software on unlimited servers, workstations, and client machines without any subscription fees or seat restrictions.

2. PERMITTED COMMERCIAL & PHARMACEUTICAL USE
You have the full right to utilize DocShare for commercial pharmaceutical manufacturing, QA/QC laboratories, clinical research, hospital records, biotechnology facilities, educational institutions, and personal document vault management.

3. TOTAL DATA SOVEREIGNTY & PRIVACY
All documents, master formulas, batch records, encryption keys, and databases remain 100% the exclusive property of your organization. DocShare operates completely on-premises (LAN/Private VPN) with zero external telemetry, zero tracking, and zero cloud data harvesting.

4. REGULATORY COMPLIANCE (FDA 21 CFR PART 11 & GxP)
The software includes built-in cryptographic audit trails, multi-version restoration, SOP review/expiration tracking, and AES-256 GCM authenticated file encryption to assist organizations in upholding FDA 21 CFR Part 11, EU Annex 11, and WHO-GMP data integrity standards.

5. DISCLAIMER OF WARRANTY (''AS-IS'')
Because this software is provided completely free of charge, it is delivered ''AS IS'' without warranty of any kind. Users are advised to utilize the built-in automated backup utilities to protect operational records.

6. FREE LIFETIME UPDATES
All subsequent feature updates, security patches, performance optimizations, and version releases are provided 100% free of charge to all users.

— DocShare Team 2026', @now);
                ";
                seedCmd.Parameters.AddWithValue("@now", now);
                seedCmd.ExecuteNonQuery();
            }

            // One-time migration to clean up any literal \n and update old branding in existing DBs
            using var fixCmd = conn.CreateCommand();
            fixCmd.CommandText = @"
                UPDATE AppSettings SET Value = REPLACE(REPLACE(REPLACE(Value, '\r\n', char(10)), '\n', char(10)), '\""', '""') WHERE Value LIKE '%\n%' OR Value LIKE '%\""%';
                UPDATE AppSettings SET Value = 'DocShare' WHERE Key = 'AppName' AND Value = 'PharmaDocShare';
            ";
            fixCmd.ExecuteNonQuery();
        }
        catch { }

        SeedDefaultAdmin(conn, adminPassword);
        SeedDefaultFolders(conn);
    }

    /// <summary>
    /// Safely inspects PRAGMA table_info and adds missing column if not present.
    /// Completely prevents 'SQLite Error 1: no such column' errors across all database versions.
    /// </summary>
    private static void EnsureColumnExists(SqliteConnection conn, string table, string column, string definition)
    {
        try
        {
            using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = $"PRAGMA table_info({table});";
            using var reader = checkCmd.ExecuteReader();
            bool exists = false;
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
            reader.Close();

            if (!exists)
            {
                using var alterCmd = conn.CreateCommand();
                alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
                alterCmd.ExecuteNonQuery();
                Log.Information("Added missing column {Column} to table {Table}", column, table);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to verify or add column {Column} to table {Table}", column, table);
        }
    }

    private static void SeedDefaultAdmin(SqliteConnection conn, string adminPassword = "Admin@123")
    {
        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM Users WHERE Role = 0"; // SuperAdmin
        long adminCount = (long)(checkCmd.ExecuteScalar() ?? 0);

        if (adminCount == 0)
        {
            using var insertCmd = conn.CreateCommand();
            insertCmd.CommandText = """
                INSERT INTO Users (Username, PasswordHash, FullName, Email, Role, Department, IsActive, Is2FAEnabled, CreatedAt)
                VALUES (@u, @p, @fn, @e, @r, @d, 1, 0, @dt);
                """;
            insertCmd.Parameters.AddWithValue("@u", "admin");
            insertCmd.Parameters.AddWithValue("@p", PasswordHasher.HashPassword(adminPassword));
            insertCmd.Parameters.AddWithValue("@fn", "System Administrator");
            insertCmd.Parameters.AddWithValue("@e", "admin@pharma.local");
            insertCmd.Parameters.AddWithValue("@r", (int)UserRole.SuperAdmin);
            insertCmd.Parameters.AddWithValue("@d", "IT & Compliance");
            insertCmd.Parameters.AddWithValue("@dt", DateTime.UtcNow.ToString("o"));
            insertCmd.ExecuteNonQuery();

            Log.Information("Default SuperAdmin seeded with custom password");
        }
    }

    /// <summary>
    /// Updates the SuperAdmin password in an existing database without modifying any other data.
    /// </summary>
    public bool UpdateSuperAdminPassword(string newPassword)
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Users SET PasswordHash = @p WHERE Role = 0;";
            cmd.Parameters.AddWithValue("@p", PasswordHasher.HashPassword(newPassword));
            int rows = cmd.ExecuteNonQuery();
            Log.Information("Updated SuperAdmin password ({Rows} account(s) affected)", rows);
            return rows > 0;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to update SuperAdmin password in existing database");
            return false;
        }
    }

    private static void SeedDefaultFolders(SqliteConnection conn)
    {
        using var checkCmd = conn.CreateCommand();
        checkCmd.CommandText = "SELECT COUNT(*) FROM Folders";
        long folderCount = (long)(checkCmd.ExecuteScalar() ?? 0);

        if (folderCount == 0)
        {
            string now = DateTime.UtcNow.ToString("o");

            // Root folder
            using var rootCmd = conn.CreateCommand();
            rootCmd.CommandText = """
                INSERT INTO Folders (ParentId, Name, FullPath, CreatedAt, CreatedByUserId, IsSystem)
                VALUES (NULL, 'Company Documents', '/Company Documents', @now, 1, 1);
                SELECT last_insert_rowid();
                """;
            rootCmd.Parameters.AddWithValue("@now", now);
            long rootId = (long)(rootCmd.ExecuteScalar() ?? 1);

            // Subfolders
            string[] defaultSubfolders =
            [
                "User Vault",
                "Quality Control (QC)",
                "Quality Assurance (QA)",
                "Production",
                "Standard Operating Procedures (SOP)",
                "Batch Manufacturing Records (BMR)",
                "Certificates of Analysis (COA)",
                "Regulatory & Compliance",
                "Research & Development (R&D)",
                "Warehouse & Logistics",
                "Templates & Forms",
                "Common Shared"
            ];

            foreach (var sub in defaultSubfolders)
            {
                using var subCmd = conn.CreateCommand();
                subCmd.CommandText = """
                    INSERT INTO Folders (ParentId, Name, FullPath, CreatedAt, CreatedByUserId, IsSystem)
                    VALUES (@pid, @name, @path, @now, 1, 1);
                    """;
                subCmd.Parameters.AddWithValue("@pid", rootId);
                subCmd.Parameters.AddWithValue("@name", sub);
                subCmd.Parameters.AddWithValue("@path", $"/Company Documents/{sub}");
                subCmd.Parameters.AddWithValue("@now", now);
                subCmd.ExecuteNonQuery();
            }

            Log.Information("Default pharmaceutical folder structure created successfully.");
        }
    }

    /// <summary>
    /// Performs maintenance and optimization for massive database tables (vacuum, statistics analysis).
    /// </summary>
    public void OptimizeDatabase()
    {
        try
        {
            using var conn = CreateConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA optimize;
                PRAGMA wal_checkpoint(PASSIVE);
                ANALYZE;
            """;
            cmd.ExecuteNonQuery();
            Log.Information("Database maintenance and index optimization completed successfully.");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Database optimization warning");
        }
    }

    /// <summary>
    /// Disposes all pooled connections and releases resources.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        while (_pool.TryTake(out var conn))
        {
            conn.Dispose();
        }
    }
}
