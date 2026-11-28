using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Core.Services;
using PharmaDocShare.Server.Services;
using Serilog;
using FileInfo = PharmaDocShare.Core.Protocol.FileInfo;

namespace PharmaDocShare.Server;

/// <summary>
/// Root orchestrator for the server application. Coordinates DB, security,
/// file vault, permission resolution, and TCP communication.
/// </summary>
public sealed class ServerApp : IAsyncDisposable
{
    private readonly AppConfig _config;
    private readonly DatabaseManager _db;
    private readonly UserRepository _userRepo;
    private readonly FolderRepository _folderRepo;
    private readonly FileRepository _fileRepo;
    private readonly PermissionRepository _permRepo;
    private readonly GroupRepository _groupRepo;

    public SessionManager Sessions { get; }
    public DateTime StartTimeUtc { get; } = DateTime.UtcNow;
    public event Action<string>? SecurityAlertRaised;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Queue<DateTime>> _downloadActivityWindow = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Queue<DateTime>> _deleteActivityWindow = new();
    public static string GetServerVersion()
    {
        var v = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version;
        return v != null ? $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}" : "2.0.0.0";
    }
    public AppConfig Config => _config;
    public AuditService Audit { get; }
    public PermissionService Permissions { get; }
    public FileStorageService FileStorage { get; }
    public AuthService Auth { get; }
    public UserRepository Users => _userRepo;
    public FolderRepository Folders => _folderRepo;
    public FileRepository Files => _fileRepo;
    public PermissionRepository PermissionsRepo => _permRepo;
    public IReadOnlyList<ClientConnection> GetActiveClients() => TcpServer.GetConnectedClients();
    public TcpServer TcpServer { get; private set; } = null!;
    public void OptimizeDatabase() => _db.OptimizeDatabase();

    // Auto-discovery beacon for client zero-configuration detection
    private readonly NetworkDiscoveryService _discovery = new();

    // Download concurrency limiter to keep RAM usage predictable with 200+ users
    private readonly SemaphoreSlim _downloadLimiter = new(30, 30);

    // Tracks ongoing uploads
    private readonly ConcurrentDictionary<string, UploadSessionState> _uploadSessions = new();

    // Cache for AppSettings to avoid hitting SQLite repeatedly for 200+ clients
    private AppSettingsResponse? _cachedAppSettings;
    private readonly object _appSettingsLock = new();

    public ServerApp(AppConfig config)
    {
        _config = config;

        string dbPath = config.Server.DatabasePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pharma.db");
        _db = new DatabaseManager(dbPath);
        _db.Initialize();

        _userRepo = new UserRepository(_db);
        _folderRepo = new FolderRepository(_db);
        _fileRepo = new FileRepository(_db);
        _permRepo = new PermissionRepository(_db);
        _groupRepo = new GroupRepository(_db);

        Sessions = new SessionManager(_db, config);
        Audit = new AuditService(_db);
        Permissions = new PermissionService(_db);
        FileStorage = new FileStorageService(config);
        Auth = new AuthService(_db, Sessions, Audit, config);
        Auth.AccountLockedAlert += (uname, ip, attempts) =>
        {
            string msg = $"🔒 Security Alert: Account '{uname}' was auto-locked after {attempts} failed login attempts from {ip}.";
            SecurityAlertRaised?.Invoke(msg);
            _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "Alert",
                Title = "🚨 Account Auto-Locked",
                Message = msg
            }), c => c.Role is UserRole.SuperAdmin or UserRole.Admin);
        };

        // TLS Certificate
        string certPath = config.Server.CertificatePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "certs", "server.pfx");
        string certPass = config.Server.CertificatePassword ?? "";
        var certificate = CertificateManager.GetOrCreateCertificate(certPath, certPass);

        int port = config.Server.Port;
        TcpServer = new TcpServer(port, certificate, HandleMessageAsync);
    }

    private System.Threading.Timer? _dailyBackupTimer;

    public void Start()
    {
        RunDatabaseIntegrityPreflight();
        _folderRepo.PurgeOrphanedFolders();
        EnsureDefaultWorkspacesAndFolders();
        MigrateStorageToVaultSubfolder();   // Issue 7 fix: move numbered folders into hidden vault
        _ = Task.Run(PruneAllFilesToMaxVersions); // Auto-prune existing files exceeding MaxFileVersions on startup
        TcpServer.Start();
        _discovery.StartServerResponder(_config.Server.Port);
        StartDailyBackupScheduler();
        Log.Information("PharmaDocShare Server, UDP Beacon, and Daily Auto-Backup scheduler started successfully on port {Port}.", _config.Server.Port);
    }

    private void RunDatabaseIntegrityPreflight()
    {
        try
        {
            // Verify core repository queries execute without SQL syntax or schema mismatch errors
            _fileRepo.GetRecentFiles(1, isAdmin: true, days: 30, limit: 1);
            _fileRepo.GetRecentFiles(1, isAdmin: false, days: 30, limit: 1);
            _fileRepo.GetFavoriteFiles(1);
            _fileRepo.GetTrashFilesAdmin();
            _folderRepo.GetFullTree();
            _userRepo.GetAll(includeInactive: true);
            _permRepo.GetForFolder(1);
            _ = _fileRepo.GetAppSetting("SelectedIndustry", "Pharma");
            Log.Information("Pre-flight: All database queries and schema bindings verified successfully.");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "FATAL PRE-FLIGHT CHECK: Database query verification failed on server startup!");
        }
    }

    /// <summary>
    /// One-time migration: moves existing numbered file-storage folders from the base
    /// StoragePath into the hidden ".pharma_vault" subfolder so the user-visible folder
    /// stays clean.  Safe to call repeatedly — only moves folders not already inside
    /// .pharma_vault.
    /// </summary>
    private void MigrateStorageToVaultSubfolder()
    {
        try
        {
            string basePath = _config.Server?.StoragePath ?? string.Empty;
            if (string.IsNullOrWhiteSpace(basePath) || !Directory.Exists(basePath)) return;

            string vaultPath = Path.Combine(basePath, ".pharma_vault");
            Directory.CreateDirectory(vaultPath);

            foreach (string dir in Directory.GetDirectories(basePath))
            {
                string dirName = Path.GetFileName(dir);
                // Only migrate directories whose names are purely numeric (file IDs)
                if (dirName == ".pharma_vault") continue;
                if (!int.TryParse(dirName, out _)) continue;

                string dest = Path.Combine(vaultPath, dirName);
                if (!Directory.Exists(dest))
                {
                    Directory.Move(dir, dest);
                    Log.Information("Migrated file-storage folder {Name} → .pharma_vault/{Name}", dirName, dirName);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Storage migration to .pharma_vault subfolder encountered an error (non-fatal).");
        }
    }

    private void EnsureDefaultWorkspacesAndFolders()
    {
        try
        {
            var root = _folderRepo.GetByPath("/Company Documents");
            if (root == null)
            {
                int rid = _folderRepo.Create(new Folder
                {
                    ParentId = null,
                    Name = "Company Documents",
                    FullPath = "/Company Documents",
                    CreatedAt = DateTime.UtcNow,
                    CreatedByUserId = 1,
                    IsSystem = true
                });
                root = _folderRepo.GetById(rid);
            }

            string rootDir = Path.Combine(_config.Server.StoragePath, "Company Documents");
            if (!Directory.Exists(rootDir)) Directory.CreateDirectory(rootDir);

            // Clean up old static "User Vault" and "My Workspace" folders
            var oldUserVault = _folderRepo.GetByPath("/Company Documents/User Vault");
            if (oldUserVault != null)
            {
                try { _folderRepo.Delete(oldUserVault.Id); } catch { }
            }
            var oldMyWs = _folderRepo.GetByPath("/Company Documents/My Workspace");
            if (oldMyWs != null)
            {
                try { _folderRepo.Delete(oldMyWs.Id); } catch { }
            }

            // Purge orphaned folders and root permission records
            _folderRepo.PurgeOrphanedFolders();

            if (root != null)
            {
                string activeIndustry = _fileRepo.GetAppSetting("SelectedIndustry", "Pharma");
                var defaultCategories = GetIndustryFolderCatalog(activeIndustry);

                foreach (var cat in defaultCategories)
                {
                    string catPath = $"/Company Documents/{cat}";
                    var folder = _folderRepo.GetByPath(catPath);
                    if (folder == null)
                    {
                        _folderRepo.Create(new Folder
                        {
                            ParentId = root.Id,
                            Name = cat,
                            FullPath = catPath,
                            CreatedByUserId = 1,
                            CreatedAt = DateTime.UtcNow,
                            IsSystem = false
                        });
                        Log.Information("Created default workspace category '{Name}'", cat);
                    }

                    // Ensure physical directory on server storage disk
                    string catDir = Path.Combine(_config.Server.StoragePath, "Company Documents", cat);
                    if (!Directory.Exists(catDir))
                    {
                        Directory.CreateDirectory(catDir);
                        Log.Information("Created physical directory for '{Name}' at {Dir}", cat, catDir);
                    }
                }

                // Ensure Root "Shared with Me" container exists
                string smRootPath = "/Company Documents/Shared with Me";
                var smRootFolder = _folderRepo.GetByPath(smRootPath);
                if (smRootFolder == null)
                {
                    _folderRepo.Create(new Folder
                    {
                        ParentId = root.Id,
                        Name = "Shared with Me",
                        FullPath = smRootPath,
                        CreatedByUserId = 1,
                        CreatedAt = DateTime.UtcNow,
                        IsSystem = false
                    });
                }
                string smRootDir = Path.Combine(_config.Server.StoragePath, "Company Documents", "Shared with Me");
                if (!Directory.Exists(smRootDir)) Directory.CreateDirectory(smRootDir);

                // Ensure personal vault & shared folders for every existing user
                var allUsers = _userRepo.GetAll(includeInactive: false);
                var commonSharedFolder = _folderRepo.GetByPath("/Company Documents/Common Shared");
                var activeSmFolder = _folderRepo.GetByPath("/Company Documents/Shared with Me");

                foreach (var u in allUsers)
                {
                    EnsureUserPersonalVault(u);

                    // Ensure every user has Read, Write, Share access to Common Shared
                    if (commonSharedFolder != null)
                    {
                        Permissions.SetPermission(commonSharedFolder.Id, u.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, 1);
                    }
                    // Ensure every user has Read, Write, Share access to Shared with Me root
                    if (activeSmFolder != null)
                    {
                        Permissions.SetPermission(activeSmFolder.Id, u.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, 1);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to ensure default workspaces and directories");
        }
    }

    /// <summary>
    /// Creates and configures the personal vault for a specific employee.
    /// Named directly after the user (e.g. 'Pankaj Vault', 'Neeraj Vault')
    /// under /Company Documents, with full permissions for the owner.
    /// </summary>
    public Folder? EnsureUserPersonalVault(User user)
    {
        try
        {
            var root = _folderRepo.GetByPath("/Company Documents");
            if (root == null) return null;

            string cleanName = string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName.Trim();
            string vaultName = $"{cleanName} Vault";
            string vaultPath = $"/Company Documents/{vaultName}";

            var folder = _folderRepo.GetByPath(vaultPath);
            if (folder == null)
            {
                int fid = _folderRepo.Create(new Folder
                {
                    ParentId = root.Id,
                    Name = vaultName,
                    FullPath = vaultPath,
                    CreatedByUserId = user.Id,
                    CreatedAt = DateTime.UtcNow,
                    IsSystem = false
                });
                folder = _folderRepo.GetById(fid);
                Log.Information("Created Personal Vault for user {FullName} (@{Username}) at {Path}", cleanName, user.Username, vaultPath);
            }

            if (folder != null)
            {
                // Explicitly grant owner user full permissions: Read, Write, Delete, Share
                Permissions.SetPermission(folder.Id, user.Id, null,
                    PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Delete | PermissionFlags.Share, 1);

                // Ensure physical directory on server storage disk
                string physicalDir = Path.Combine(_config.Server.StoragePath, "Company Documents", vaultName);
                if (!Directory.Exists(physicalDir))
                {
                    Directory.CreateDirectory(physicalDir);
                    Log.Information("Created physical directory for Personal Vault at {Dir}", physicalDir);
                }
            }

            // Grant department-specific workspace permissions (Read + Write + Share, NO Delete)
            GrantDepartmentDefaultPermissions(user);

            return folder;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to ensure personal vault for user {Username}", user.Username);
            return null;
        }
    }

    private void GrantDepartmentDefaultPermissions(User user)
    {
        if (user.Role is (UserRole.SuperAdmin or UserRole.Admin)) return;

        string dept = (user.Department ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(dept)) return;

        // Auto-create department group and add user to it
        try
        {
            var existingGroup = _groupRepo.GetAll().FirstOrDefault(g => string.Equals(g.Name, dept, StringComparison.OrdinalIgnoreCase));
            int grpId = existingGroup?.Id ?? _groupRepo.Create(new Group
            {
                Name = dept,
                Description = $"Auto-managed department group for {dept}",
                CreatedAt = DateTime.UtcNow
            });
            _groupRepo.AddMember(grpId, user.Id);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed auto-assigning user {Username} to department group {Dept}", user.Username, dept);
        }

        var targetFolders = new List<string>();
        if (dept.Contains("QA", StringComparison.OrdinalIgnoreCase) || dept.Contains("Quality Assurance", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Quality Assurance (QA)");
            targetFolders.Add("Standard Operating Procedures (SOP)");
        }
        else if (dept.Contains("QC", StringComparison.OrdinalIgnoreCase) || dept.Contains("Quality Control", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Quality Control (QC)");
            targetFolders.Add("Certificates of Analysis (COA)");
        }
        else if (dept.Contains("Production", StringComparison.OrdinalIgnoreCase) || dept.Contains("Manufacturing", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Production & Manufacturing");
            targetFolders.Add("Production");
            targetFolders.Add("Batch Manufacturing Records (BMR)");
        }
        else if (dept.Contains("R&D", StringComparison.OrdinalIgnoreCase) || dept.Contains("Research", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Research & Development (R&D)");
        }
        else if (dept.Contains("Regulatory", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Regulatory & Compliance");
        }
        else if (dept.Contains("Warehouse", StringComparison.OrdinalIgnoreCase) || dept.Contains("Logistics", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Warehouse & Logistics");
        }
        else if (dept.Contains("IT", StringComparison.OrdinalIgnoreCase) || dept.Contains("Compliance", StringComparison.OrdinalIgnoreCase))
        {
            targetFolders.Add("Regulatory & Compliance");
            targetFolders.Add("Standard Operating Procedures (SOP)");
        }

        // Read + Write + Share ONLY (Delete permission is strictly reserved for the user's own Personal Vault)
        PermissionFlags defaultDeptFlags = user.Role == UserRole.Auditor
            ? PermissionFlags.Read
            : PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share;

        foreach (var folderName in targetFolders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var f = _folderRepo.GetByPath($"/Company Documents/{folderName}");
            if (f == null) continue;
            if (!_permRepo.GetForFolder(f.Id).Any(p => p.UserId == user.Id))
            {
                Permissions.SetPermission(f.Id, user.Id, null, defaultDeptFlags, 1);
                Log.Information("Auto-granted {Flags} on '{Folder}' to {User} ({Dept})", defaultDeptFlags, folderName, user.Username, dept);
            }
        }
    }

    public async Task StopAsync()
    {
        _dailyBackupTimer?.Dispose();
        _dailyBackupTimer = null;
        _discovery.Stop();
        await TcpServer.StopAsync();
    }

    private string? _lastMorningBackupDate;
    private string? _lastEveningBackupDate;

    private void StartDailyBackupScheduler()
    {
        // Check every 30 seconds for scheduled morning and evening backup slots
        _dailyBackupTimer = new System.Threading.Timer(async _ =>
        {
            if (!_config.Server.AutoBackupEnabled) return;

            var now = DateTime.Now;
            string today = now.ToString("yyyyMMdd");
            string currentHm = now.ToString("HH:mm");

            string morningTarget = string.IsNullOrWhiteSpace(_config.Server.BackupMorningTime) ? "10:00" : _config.Server.BackupMorningTime.Trim();
            string eveningTarget = string.IsNullOrWhiteSpace(_config.Server.BackupEveningTime) ? "18:00" : _config.Server.BackupEveningTime.Trim();

            if (currentHm == morningTarget && _lastMorningBackupDate != today)
            {
                _lastMorningBackupDate = today;
                await PerformScheduledBackupAsync($"Morning ({morningTarget})");
            }
            else if (currentHm == eveningTarget && _lastEveningBackupDate != today)
            {
                _lastEveningBackupDate = today;
                await PerformScheduledBackupAsync($"Evening ({eveningTarget})");
            }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
    }

    public async Task<string?> PerformScheduledBackupAsync(string slotName)
    {
        try
        {
            string backupDir = _config.Server.BackupPath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Backups");
            Directory.CreateDirectory(backupDir);

            string dbPath = _config.Server.DatabasePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pharma.db");
            string backupPath = await FileStorage.CreateBackupAsync(backupDir, dbPath);

            Audit.Log(1, "System", AuditAction.Login, "System", 0, "DailyBackup",
                $"Automated scheduled {slotName} backup generated: {Path.GetFileName(backupPath)}", "127.0.0.1", Environment.MachineName);

            Log.Information("Automated scheduled {Slot} backup created successfully at {Path}", slotName, backupPath);
            int retentionDays = int.TryParse(_fileRepo.GetAppSetting("BackupRetentionDays", "365"), out int brd) && brd > 0 ? brd : 365;
            CleanOldBackups(backupDir, keepDays: retentionDays);
            return backupPath;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error in scheduled {Slot} backup generation", slotName);
            return null;
        }
    }

    /// <summary>
    /// Checks if today's automatic daily backup exists. If not, generates a complete live snapshot.
    /// </summary>
    public async Task<string?> CheckAndPerformDailyBackupAsync(bool force = false)
    {
        return await PerformScheduledBackupAsync(force ? "Manual/Forced" : "Daily");
    }

    private static void CleanOldBackups(string backupDir, int keepDays = 30)
    {
        try
        {
            var files = new DirectoryInfo(backupDir).GetFiles("PharmaBackup_*.zip");
            var threshold = DateTime.UtcNow.AddDays(-keepDays);
            foreach (var f in files)
            {
                if (f.CreationTimeUtc < threshold)
                {
                    try { f.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Main packet dispatcher handling all client requests.
    /// </summary>
    public async Task<Packet?> HandleMessageAsync(ClientConnection client, Packet packet)
    {
        try
        {
            switch (packet.Type)
            {
                case MessageType.AUTH_LOGIN:
                    return await HandleLoginAsync(client, packet);

                case MessageType.AUTH_2FA:
                    return HandleTwoFactor(client, packet);

                case MessageType.AUTH_LOGOUT:
                    HandleLogout(client);
                    return null;

                case MessageType.LIST_DIR:
                    return HandleListDirectory(client, packet);

                case MessageType.CREATE_DIR:
                    return HandleCreateDirectory(client, packet);

                case MessageType.RENAME_DIR:
                    return HandleRenameDirectory(client, packet);

                case MessageType.DELETE_DIR:
                    return HandleDeleteDirectory(client, packet);

                case MessageType.GET_FOLDER_TREE:
                    return HandleGetFolderTree(client);

                case MessageType.GENERATE_INDUSTRY_WORKSPACES:
                    return await HandleGenerateIndustryWorkspacesAsync(client, packet);

                case MessageType.FILE_DOWNLOAD_REQ:
                    return await HandleFileDownloadAsync(client, packet);

                case MessageType.FILE_UPLOAD_START:
                    return HandleFileUploadStart(client, packet);

                case MessageType.FILE_UPLOAD_DATA:
                    return HandleFileUploadData(client, packet);

                case MessageType.FILE_UPLOAD_COMPLETE:
                    return await HandleFileUploadCompleteAsync(client, packet);

                case MessageType.FILE_LOCK:
                    return await HandleFileLockAsync(client, packet);

                case MessageType.FILE_DELETE:
                    return HandleFileDelete(client, packet);

                case MessageType.FILE_DUPLICATE:
                    return HandleFileDuplicate(client, packet);

                case MessageType.FILE_CREATE_NEW:
                    return await HandleFileCreateNewAsync(client, packet);

                case MessageType.FILE_SHARE:
                    return await HandleFileShareAsync(client, packet);

                case MessageType.FILE_RENAME:
                    return await HandleFileRenameAsync(client, packet);

                case MessageType.FILE_MOVE:
                    return await HandleFileMoveAsync(client, packet);

                case MessageType.APP_SETTINGS_GET:
                    return HandleGetAppSettings(client);

                case MessageType.APP_SETTINGS_SET:
                    return await HandleSetAppSettingsAsync(client, packet);

                case MessageType.PERM_GET:
                    return HandleGetPermissions(client, packet);

                case MessageType.PERM_SET:
                    return HandleSetPermissions(client, packet);

                case MessageType.USER_LIST:
                    return HandleUserList(client);

                case MessageType.USER_CREATE:
                    return HandleUserCreate(client, packet);

                case MessageType.USER_UPDATE:
                    return HandleUserUpdate(client, packet);

                case MessageType.USER_SIGNUP:
                    return HandleUserSignUp(client, packet);

                case MessageType.USER_APPROVE:
                    return HandleUserApprove(client, packet);

                case MessageType.USER_DELETE:
                    return HandleUserDelete(client, packet);

                case MessageType.LOG_QUERY:
                    return HandleLogQuery(client, packet);

                case MessageType.FILE_VERSIONS_LIST:
                    return HandleListVersions(client, packet);

                case MessageType.FILE_VERSION_RESTORE:
                    return await HandleRestoreVersionAsync(client, packet);

                case MessageType.FILE_TRASH_LIST:
                    return HandleListTrash(client, packet);

                case MessageType.FILE_TRASH_RESTORE:
                    return await HandleRestoreTrashAsync(client, packet);

                case MessageType.FILE_TRASH_PURGE:
                    return await HandlePurgeTrashAsync(client, packet);

                case MessageType.FILE_FAVORITE_TOGGLE:
                    return HandleToggleFavorite(client, packet);

                case MessageType.FILE_SET_EXPIRY:
                    return HandleSetExpiry(client, packet);

                case MessageType.FILE_COMMENTS_LIST:
                    return HandleListComments(client, packet);

                case MessageType.FILE_COMMENT_ADD:
                    return await HandleAddCommentAsync(client, packet);

                case MessageType.USER_ACTIVITY_REPORT:
                    return HandleUserActivityReport(client);

                case MessageType.PASSWORD_CHANGE:
                    return HandleChangePassword(client, packet);

                case MessageType.FILE_SEARCH:
                    return HandleFileSearch(client, packet);

                case MessageType.FILE_SET_TAGS:
                    return HandleSetFileTags(client, packet);

                case MessageType.SEARCH_HISTORY_GET:
                    return HandleGetSearchHistory(client);

                case MessageType.SEARCH_HISTORY_CLEAR:
                    return HandleClearSearchHistory(client);

                case MessageType.FILE_CHECK_DUPLICATE:
                    return HandleCheckDuplicate(client, packet);

                case MessageType.USER_REMINDERS_GET:
                    return HandleGetUserReminders(client);

                case MessageType.USER_REMINDERS_SYNC:
                    return HandleSyncUserReminders(client, packet);

                case MessageType.DOC_REMINDERS_GET:
                    return HandleGetDocReminders(client);

                case MessageType.EXPORT_INDEX_GET:
                    return HandleExportIndex(client, packet);

                case MessageType.TEAM_REMINDERS_GET:
                    return HandleGetTeamReminders(client);

                case MessageType.TEAM_REMINDERS_ASSIGN:
                    return HandleAssignTeamReminder(client, packet);

                case MessageType.TEAM_REMINDERS_DELETE:
                    return HandleDeleteTeamReminder(client, packet);

                case MessageType.SOP_ASSIGN_ACK:
                    return HandleAssignSopAck(client, packet);

                case MessageType.SOP_SIGN_ACK:
                    return HandleSignSopAck(client, packet);

                case MessageType.SOP_STATUS_GET:
                    return HandleGetSopStatus(client);

                case MessageType.USER_NOTIFICATIONS_GET:
                    return HandleGetUserNotifications(client);

                default:
                    return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = $"Unknown message type: 0x{packet.Type:X2}" });
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error handling message type 0x{Type:X2} from client {ClientId}", packet.Type, client.Id);
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 500, Message = ex.Message });
        }
    }

    private async Task<Packet> HandleLoginAsync(ClientConnection client, Packet packet)
    {
        var req = packet.GetPayload<LoginRequest>();
        if (!string.IsNullOrWhiteSpace(req.DeviceName))
        {
            client.DeviceName = req.DeviceName.Trim();
        }

        // Local loopback administrator auto-authentication for the server machine Admin UI
        if ((client.IpAddress is "127.0.0.1" or "::1" or "localhost" || client.IpAddress.EndsWith("127.0.0.1")) &&
            string.Equals(req.Username, "admin", StringComparison.OrdinalIgnoreCase) &&
            req.Password == "__LOCAL_ADMIN_LOOPBACK__")
        {
            var adminUser = _userRepo.GetById(1) ?? _userRepo.GetByUsername("admin");
            if (adminUser != null)
            {
                var session = Sessions.CreateSession(adminUser.Id, client.IpAddress, client.DeviceName);
                client.UserId = adminUser.Id;
                client.Username = adminUser.Username;
                client.SessionToken = session.Token;
                client.Role = adminUser.Role;
                TcpServer.NotifyClientStateChanged();

                EnsureUserPersonalVault(adminUser);

                return Packet.Create(MessageType.AUTH_RESPONSE, new LoginResponse
                {
                    Success = true,
                    UserId = adminUser.Id,
                    FullName = string.IsNullOrWhiteSpace(adminUser.FullName) ? "System Administrator" : adminUser.FullName,
                    Role = adminUser.Role,
                    Token = session.Token,
                    MustChangePassword = false,
                    LastLoginAt = adminUser.LastLoginAt,
                    ServerStartTimeUtc = StartTimeUtc,
                    ServerVersion = GetServerVersion()
                });
            }
        }

        var response = await Auth.LoginAsync(req.Username, req.Password, client.IpAddress, client.DeviceName);
        response.ServerStartTimeUtc = StartTimeUtc;
        response.ServerVersion = GetServerVersion();

        if (response.Success && !response.Requires2FA)
        {
            client.UserId = response.UserId;
            client.Username = req.Username;
            client.SessionToken = response.Token;
            client.Role = response.Role;
            TcpServer.NotifyClientStateChanged();

            // Ensure personal vault (e.g. "Pankaj Vault") is in place immediately
            var loggedInUser = _userRepo.GetById(response.UserId);
            if (loggedInUser != null)
            {
                EnsureUserPersonalVault(loggedInUser);

                // Check 90-day password expiry policy
                DateTime lastPwdChange = loggedInUser.PasswordChangedAt ?? loggedInUser.CreatedAt;
                if ((DateTime.UtcNow - lastPwdChange).TotalDays >= 90)
                {
                    response.MustChangePassword = true;
                }
            }
        }

        return Packet.Create(MessageType.AUTH_RESPONSE, response);
    }

    private Packet HandleTwoFactor(ClientConnection client, Packet packet)
    {
        var req = packet.GetPayload<TwoFactorRequest>();
        var session = Sessions.ValidateSession(req.Token);
        if (session == null)
        {
            return Packet.Create(MessageType.AUTH_RESPONSE, new LoginResponse { Success = false, ErrorMessage = "Session expired or invalid." });
        }

        bool valid = Auth.ValidateTwoFactor(session.UserId, req.Token, req.TotpCode);
        if (!valid)
        {
            return Packet.Create(MessageType.AUTH_RESPONSE, new LoginResponse { Success = false, ErrorMessage = "Invalid 2FA code." });
        }

        var user = _userRepo.GetById(session.UserId)!;
        client.UserId = user.Id;
        client.Username = user.Username;
        client.SessionToken = req.Token;
        client.Role = user.Role;
        TcpServer.NotifyClientStateChanged();

        EnsureUserPersonalVault(user);

        return Packet.Create(MessageType.AUTH_RESPONSE, new LoginResponse
        {
            Success = true,
            Token = req.Token,
            UserId = user.Id,
            FullName = user.FullName,
            Role = user.Role,
            AutoLockMinutes = _config.Server.AutoLockMinutes
        });
    }

    private void HandleLogout(ClientConnection client)
    {
        if (!string.IsNullOrEmpty(client.SessionToken))
        {
            Auth.Logout(client.SessionToken);
            client.SessionToken = null;
            client.UserId = null;
            client.Username = null;
            TcpServer.NotifyClientStateChanged();
        }
    }

    private Packet HandleListDirectory(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<DirectoryListRequest>();
        string path = string.IsNullOrWhiteSpace(req.Path) ? "/Company Documents" : req.Path;

        // Auto-route "Shared with Me" root OR any personal subfolder to this user's personal shared repo
        bool isSharedWithMeRoot = string.Equals(path, "/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase)
                                   || path.StartsWith("/Company Documents/Shared with Me/", StringComparison.OrdinalIgnoreCase);

        if (isSharedWithMeRoot)
        {
            string userSharedPath = $"/Company Documents/Shared with Me/{user.Username}";
            var userSharedFolder = _folderRepo.GetByPath(userSharedPath);
            if (userSharedFolder == null)
            {
                var smRootFolder = _folderRepo.GetByPath("/Company Documents/Shared with Me");
                int smRootId = smRootFolder?.Id ?? 1;
                int usId = _folderRepo.Create(new Folder
                {
                    ParentId = smRootId,
                    Name = user.Username,
                    FullPath = userSharedPath,
                    CreatedByUserId = user.Id,
                    CreatedAt = DateTime.UtcNow,
                    IsSystem = false
                });
                userSharedFolder = _folderRepo.GetById(usId);
                string usDir = Path.Combine(_config.Server.StoragePath, "Company Documents", "Shared with Me", user.Username);
                if (!Directory.Exists(usDir)) Directory.CreateDirectory(usDir);
            }

            if (userSharedFolder != null)
            {
                path = userSharedFolder.FullPath;
                // Always ensure explicit Read+Write+Share permission so the reload never hits 403
                Permissions.SetPermission(userSharedFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, user.Id);
            }
            // Re-normalise: always treat sub-paths the same as the root flag
            isSharedWithMeRoot = true;
        }

        bool isFavorites = string.Equals(path, "/Favorites", StringComparison.OrdinalIgnoreCase);
        bool isRecent = string.Equals(path, "/Recent", StringComparison.OrdinalIgnoreCase);
        bool isTrash = string.Equals(path, "/Trash", StringComparison.OrdinalIgnoreCase) || string.Equals(path, "/Recycle Bin", StringComparison.OrdinalIgnoreCase);

        var folder = (isFavorites || isRecent || isTrash) 
            ? (_folderRepo.GetByPath("/Company Documents") ?? _folderRepo.GetChildren(null).FirstOrDefault())
            : _folderRepo.GetByPath(path);

        if (folder == null)
        {
            folder = _folderRepo.GetByPath("/Company Documents") ?? _folderRepo.GetChildren(null).FirstOrDefault();
            if (folder == null)
            {
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Folder not found." });
            }
            path = folder.FullPath;
        }

        // Check read permission on the requested directory (Root container /Company Documents ALWAYS grants Read for discovery)
        bool isRoot = folder.Id == 1 || folder.ParentId == null || string.Equals(folder.FullPath, "/Company Documents", StringComparison.OrdinalIgnoreCase);
        bool isSpecialFolder = string.Equals(folder.FullPath, "/Company Documents/Common Shared", StringComparison.OrdinalIgnoreCase) ||
                               folder.FullPath.StartsWith("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase);

        if (!isRoot && !isSpecialFolder && !isFavorites && !isRecent && !isTrash)
        {
            var perms = Permissions.GetEffectivePermissions(user.Id, folder.Id);
            if ((perms & PermissionFlags.Read) == 0 && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            {
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Access denied: You do not have permission to access this folder." });
            }
        }

        // 1. Root Workspaces list (persistent departments under /Company Documents)
        var rootFolder = _folderRepo.GetByPath("/Company Documents");
        int rootId = rootFolder?.Id ?? 1;
        var topLevelFolders = _folderRepo.GetChildren(rootId);
        if (topLevelFolders.Count == 0 && rootFolder != null && folder.Id != rootFolder.Id)
        {
            topLevelFolders = _folderRepo.GetChildren(null);
        }

        // Build workspace list — admins see all categories but NOT other users' vaults;
        // Personal Vaults (* Vault) are strictly personal and must NEVER appear in Workspaces list.
        // Even Admins must NOT see other users' personal vault folders in Workspaces.
        bool isAdminUser = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        string myVaultSuffix = "Vault";
        string myCleanName = string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName.Trim();
        string myVaultName = $"{myCleanName} Vault";

        var workspacesList = topLevelFolders
            .Where(w =>
            {
                // Admins have full access and can see all workspaces and employee vaults
                if (isAdminUser) return true;

                // For regular employees: other users' personal vaults are hidden
                if (w.Name.EndsWith(myVaultSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (string.Equals(w.Name, "Common Shared", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(w.Name, "Shared with Me", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                var wPerms = Permissions.GetEffectivePermissions(user.Id, w.Id);
                return (wPerms & PermissionFlags.Read) != 0;
            })
            .Select(w =>
            {
                var wPerms = Permissions.GetEffectivePermissions(user.Id, w.Id);
                bool isSpecial = string.Equals(w.Name, "Common Shared", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(w.Name, "Shared with Me", StringComparison.OrdinalIgnoreCase);
                return new FolderInfo
                {
                    Id = w.Id,
                    Name = w.Name,
                    FullPath = w.FullPath,
                    IsSystem = w.IsSystem,
                    IsLocked = false, // user has Read permission — not locked
                    CanWrite = isSpecial || (wPerms & PermissionFlags.Write) != 0 || isAdminUser,
                    CanDelete = !isSpecial && ((wPerms & PermissionFlags.Delete) != 0 || isAdminUser)
                };
            }).ToList();

        // 2. Direct Subfolders of the currently viewed folder
        var children = _folderRepo.GetChildren(folder.Id);
        var subfolders = (isSharedWithMeRoot || isFavorites || isRecent || isTrash) ? new List<FolderInfo>() : children
            .Where(f =>
            {
                if (isAdminUser) return true;
                if (f.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase)) return false;
                var fPerms = Permissions.GetEffectivePermissions(user.Id, f.Id);
                return (fPerms & PermissionFlags.Read) != 0;
            })
            .Select(f =>
            {
                var fPerms = Permissions.GetEffectivePermissions(user.Id, f.Id);
                bool isVaultOrOwner = f.CreatedByUserId == user.Id ||
                                      f.FullPath.Contains($"{myCleanName} Vault", StringComparison.OrdinalIgnoreCase) ||
                                      folder.FullPath.Contains($"{myCleanName} Vault", StringComparison.OrdinalIgnoreCase);
                return new FolderInfo
                {
                    Id = f.Id,
                    Name = f.Name,
                    FullPath = f.FullPath,
                    IsSystem = f.IsSystem,
                    IsLocked = false,
                    CanWrite = isVaultOrOwner || (fPerms & PermissionFlags.Write) != 0 || isAdminUser,
                    CanDelete = isVaultOrOwner || (fPerms & PermissionFlags.Delete) != 0 || isAdminUser
                };
            }).ToList();

        // Populate ItemCount and TotalSizeBytes on workspace & subfolder cards
        var allFolderIds = workspacesList.Select(w => w.Id).Concat(subfolders.Select(s => s.Id));
        var summaries = _folderRepo.GetFolderSummaries(allFolderIds);
        foreach (var w in workspacesList)
        {
            if (summaries.TryGetValue(w.Id, out var s))
            {
                w.ItemCount = s.ItemCount;
                w.TotalSizeBytes = s.TotalSizeBytes;
            }
        }
        foreach (var sf in subfolders)
        {
            if (summaries.TryGetValue(sf.Id, out var s))
            {
                sf.ItemCount = s.ItemCount;
                sf.TotalSizeBytes = s.TotalSizeBytes;
            }
        }

        // 3. Parent path for "Up" navigation
        string parentPath = string.Empty;
        if (folder.ParentId.HasValue)
        {
            var parent = _folderRepo.GetById(folder.ParentId.Value);
            parentPath = parent?.FullPath ?? "/Company Documents";
        }

        // 4. Files
        List<FileEntry> files = isTrash
            ? (isAdminUser ? _fileRepo.GetTrashFilesAdmin() : _fileRepo.GetTrashFiles(user.Id))
            : isFavorites
                ? _fileRepo.GetFavoriteFiles(user.Id)
                : isRecent
                    ? _fileRepo.GetRecentFiles(user.Id, isAdmin: isAdminUser, days: 30, limit: 100)
                    : isSharedWithMeRoot
                        ? _fileRepo.GetFilesSharedWithUser(user.Id)
                        : _fileRepo.GetByFolderId(folder.Id);

        string relFolderForFiles = folder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        string physicalFolderForFiles = Path.Combine(_config.Server.StoragePath, relFolderForFiles);

        var restoredIds = _fileRepo.GetRestoredFileIds(files.Select(x => x.Id));
        var editorNames = _fileRepo.GetLastEditorNames(files.Select(x => x.Id));
        var fileList = new List<FileInfo>();
        foreach (var f in files)
        {
            if (isRecent)
            {
                var fileFolder = _folderRepo.GetById(f.FolderId);
                // Exclude personal vaults belonging to OTHER users
                if (fileFolder != null && fileFolder.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase))
                {
                    if (!fileFolder.Name.Equals(myVaultName, StringComparison.OrdinalIgnoreCase) &&
                        !fileFolder.Name.Equals($"{user.Username} Vault", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                // Normal users must have read permission
                if (!isAdminUser)
                {
                    bool canRead = Permissions.HasPermission(user.Id, f.FolderId, PermissionFlags.Read)
                                   || _fileRepo.IsFileSharedWith(f.Id, user.Id);
                    if (!canRead) continue;
                }
            }

            if (!isSharedWithMeRoot && !isFavorites && !isRecent && !isTrash)
            {
                // Check if the mirrored physical file still exists on disk for normal folders
                string physicalFile = Path.Combine(physicalFolderForFiles, f.FileName);
                bool physicalExists = File.Exists(physicalFile);

                if (!physicalExists)
                {
                    // Admin deleted this file from the physical storage folder on the server.
                    // Purge from DB and vault so client dashboards immediately stop showing it.
                    try
                    {
                        _fileRepo.Delete(f.Id);
                        FileStorage.DeleteFileDirectory(f.Id);
                        Log.Information("Reconciler: Admin deleted file '{FileName}' (id={Id}) from server disk — purged from DB & vault", f.FileName, f.Id);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Reconciler: failed to purge file '{FileName}'", f.FileName);
                    }
                    continue; // skip — do not return to client
                }
            }

            string? lockedByUser = null;
            if (f.IsLocked && f.LockedByUserId.HasValue)
                lockedByUser = _userRepo.GetById(f.LockedByUserId.Value)?.FullName;

            var uploader = _userRepo.GetById(f.UploadedByUserId)?.FullName ?? "System";

            fileList.Add(new FileInfo
            {
                Id = f.Id,
                FileName = f.FileName,
                FileSize = f.FileSize,
                CurrentVersion = f.CurrentVersion,
                IsRestored = (f.ComplianceTags != null && f.ComplianceTags.Contains("RESTORED", StringComparison.OrdinalIgnoreCase)) || restoredIds.Contains(f.Id),
                MimeType = f.MimeType,
                Category = f.Category,
                IsLocked = f.IsLocked,
                LockedByUsername = lockedByUser,
                ModifiedAt = f.ModifiedAt,
                UploadedBy = uploader,
                LastModifiedBy = editorNames.TryGetValue(f.Id, out var en) && !string.IsNullOrWhiteSpace(en) ? en : uploader,
                ExpiryDate = f.ExpiryDate,
                ReviewDate = f.ReviewDate,
                IsFavorite = isFavorites || _fileRepo.IsFileFavoritedByUser(f.Id, user.Id),
                Notes = f.Notes,
                IsDeleted = isTrash || f.IsDeleted,
                DeletedAt = f.DeletedAt,
                Tags = f.ComplianceTags,
                FolderPath = (isRecent || isFavorites || isTrash || isSharedWithMeRoot) ? (_folderRepo.GetById(f.FolderId)?.FullPath ?? "") : null
            });
        }

        // Auto-discover files placed directly onto server disk by Admin in Windows Explorer
        if (!isTrash && !isFavorites && !isRecent && Directory.Exists(physicalFolderForFiles))
        {
            try
            {
                var diskFiles = Directory.GetFiles(physicalFolderForFiles);
                var deletedNames = _fileRepo.GetTrashFilesAdmin().Where(tf => tf.FolderId == folder.Id).Select(tf => tf.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var knownNames = new HashSet<string>(files.Select(x => x.FileName), StringComparer.OrdinalIgnoreCase);
                foreach (var df in diskFiles)
                {
                    string dfName = Path.GetFileName(df);
                    if (!knownNames.Contains(dfName) && !deletedNames.Contains(dfName) && !dfName.StartsWith("~$") && !dfName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            byte[] raw = File.ReadAllBytes(df);
                            string hash = FileHashService.ComputeHash(raw);
                            var newEntry = new FileEntry
                            {
                                FolderId = folder.Id,
                                FileName = dfName,
                                FileHash = hash,
                                FileSize = raw.Length,
                                MimeType = GetMimeType(dfName),
                                CurrentVersion = 1,
                                UploadedByUserId = 1,
                                CreatedAt = DateTime.UtcNow,
                                ModifiedAt = File.GetLastWriteTimeUtc(df),
                                Category = DocumentCategory.General,
                                IsLocked = false
                            };
                            int newId = _fileRepo.Create(newEntry);
                            string sp = FileStorage.StoreFileAsync(raw, newId, 1).GetAwaiter().GetResult();
                            _fileRepo.CreateVersion(new FileVersion
                            {
                                FileId = newId,
                                VersionNumber = 1,
                                StoragePath = sp,
                                FileHash = hash,
                                FileSize = raw.Length,
                                UploadedByUserId = 1,
                                CreatedAt = DateTime.UtcNow,
                                ChangeNote = "Auto-ingested from server disk"
                            });
                            Audit.Log(1, "ServerAdmin", AuditAction.FileUpload, "File", newId, dfName,
                                $"Admin placed file '{dfName}' on server disk — auto-imported to vault", "127.0.0.1", Environment.MachineName);

                            fileList.Add(new FileInfo
                            {
                                Id = newId,
                                FileName = dfName,
                                FileSize = raw.Length,
                                CurrentVersion = 1,
                                MimeType = newEntry.MimeType,
                                Category = DocumentCategory.General,
                                IsLocked = false,
                                LockedByUsername = null,
                                ModifiedAt = newEntry.ModifiedAt,
                                UploadedBy = "Server Storage"
                            });
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(ex, "Failed to auto-ingest file '{FileName}' from server disk", dfName);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed scanning physical folder '{Path}' for direct files", physicalFolderForFiles);
            }
        }

        var currentFolderPerms = Permissions.GetEffectivePermissions(user.Id, folder.Id);
        bool currentCanWrite = !isFavorites && !isRecent && (isSpecialFolder || (currentFolderPerms & PermissionFlags.Write) != 0 || isAdminUser);
        bool currentCanDelete = !isFavorites && !isRecent && !isSpecialFolder && ((currentFolderPerms & PermissionFlags.Delete) != 0 || isAdminUser);

        return Packet.Create(MessageType.DIR_CONTENTS, new DirectoryListResponse
        {
            FolderId = folder.Id,
            Path = isFavorites ? "/Favorites" : (isRecent ? "/Recent" : (isSharedWithMeRoot ? "/Company Documents/Shared with Me" : path)),
            ParentPath = (isFavorites || isRecent) ? "/Company Documents" : (isSharedWithMeRoot ? "/Company Documents" : parentPath),
            CanWrite = currentCanWrite,
            CanDelete = currentCanDelete,
            Workspaces = workspacesList,
            Folders = subfolders,
            Files = fileList,
            AutoLockMinutes = _config.Server.AutoLockMinutes
        });
    }

    private async Task<Packet> HandleCreateDirectoryAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<CreateDirectoryRequest>();
        var parent = _folderRepo.GetByPath(req.ParentPath);
        if (parent == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Parent directory not found." });

        // RESTRICT: Only Admins can create top-level workspace categories under /Company Documents
        if (parent.FullPath == "/Company Documents" && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Only Administrators can create new top-level workspace categories." });

        // Check write permission on parent
        if (!Permissions.HasPermission(user.Id, parent.Id, PermissionFlags.Write) && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission required." });

        // Ensure unique folder name to prevent SQLite UNIQUE constraint failure and allow unlimited subfolders
        string baseName = string.IsNullOrWhiteSpace(req.Name) ? "New Folder" : req.Name.Trim();
        string candidateName = baseName;
        string fullPath = $"{parent.FullPath.TrimEnd('/')}/{candidateName}";
        int counter = 2;
        while (_folderRepo.GetByPath(fullPath) != null)
        {
            candidateName = $"{baseName} ({counter++})";
            fullPath = $"{parent.FullPath.TrimEnd('/')}/{candidateName}";
        }

        var newFolder = new Folder
        {
            ParentId = parent.Id,
            Name = candidateName,
            FullPath = fullPath,
            CreatedByUserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            IsSystem = false
        };

        int id = _folderRepo.Create(newFolder);
        Permissions.SetPermission(id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share | PermissionFlags.Delete, user.Id);

        // Also create the physical directory on disk
        try
        {
            string relPath = fullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string physicalDir = Path.Combine(_config.Server.StoragePath, relPath);
            if (!Directory.Exists(physicalDir))
                Directory.CreateDirectory(physicalDir);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not create physical directory for folder '{Name}' at path '{Path}'", newFolder.Name, fullPath);
        }

        Audit.Log(user.Id, user.Username, AuditAction.FolderCreate, "Folder", id, newFolder.Name, $"Created directory '{newFolder.Name}' from IP {client.IpAddress}", client.IpAddress, client.DeviceName, resourcePath: fullPath);

        // Broadcast to other clients so everyone's folder list auto-syncs in real time
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "Folder Created",
            Message = $"{user.FullName} created folder '{newFolder.Name}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = parent.FullPath }));
    }

    private Packet HandleCreateDirectory(ClientConnection client, Packet packet)
    {
        return HandleCreateDirectoryAsync(client, packet).GetAwaiter().GetResult();
    }

    private async Task<Packet> HandleRenameDirectoryAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Administrator privileges required to rename folders." });

        var req = packet.GetPayload<RenameDirectoryRequest>();
        var folder = req.FolderId > 0 ? _folderRepo.GetById(req.FolderId) : _folderRepo.GetByPath(req.OldPath);
        if (folder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Folder not found." });

        if (folder.ParentId == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Cannot rename root directory." });

        var parent = _folderRepo.GetById(folder.ParentId.Value);
        string parentPath = parent?.FullPath ?? "/Company Documents";
        string newFullPath = $"{parentPath.TrimEnd('/')}/{req.NewName.Trim()}";
        string oldName = folder.Name;
        string oldFullPath = folder.FullPath;

        _folderRepo.Rename(folder.Id, req.NewName.Trim(), newFullPath, folder.FullPath);

        // Also rename the physical directory on disk
        try
        {
            string oldRelPath = oldFullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string newRelPath = newFullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string oldPhysicalDir = Path.Combine(_config.Server.StoragePath, oldRelPath);
            string newPhysicalDir = Path.Combine(_config.Server.StoragePath, newRelPath);
            if (Directory.Exists(oldPhysicalDir) && !Directory.Exists(newPhysicalDir))
                Directory.Move(oldPhysicalDir, newPhysicalDir);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not rename physical directory from '{OldPath}' to '{NewPath}'", oldFullPath, newFullPath);
        }

        Audit.Log(user.Id, user.Username, AuditAction.FolderCreate, "Folder", folder.Id, req.NewName.Trim(), $"Renamed folder from '{oldName}' to '{req.NewName.Trim()}' from IP {client.IpAddress}", client.IpAddress, client.DeviceName, resourcePath: newFullPath);

        // Broadcast to other clients so everyone's workspace list auto-syncs in real time
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "Folder Renamed",
            Message = $"{user.FullName} renamed folder '{oldName}' to '{req.NewName.Trim()}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = newFullPath }));
    }

    private Packet HandleRenameDirectory(ClientConnection client, Packet packet)
    {
        return HandleRenameDirectoryAsync(client, packet).GetAwaiter().GetResult();
    }

    private async Task<Packet> HandleDeleteDirectoryAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<DeleteDirectoryRequest>();
        var folder = _folderRepo.GetByPath(req.Path);
        if (folder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Folder not found." });

        if (folder.ParentId == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Cannot delete root system folder." });

        // STRICT DELETE RESTRICTION: Shared folders cannot be deleted by non-admin users
        if (folder.FullPath.Contains("Shared", StringComparison.OrdinalIgnoreCase) && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Shared folders cannot be deleted by users. Delete permission is restricted." });

        string myCleanName = string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName.Trim();
        bool isVaultOrOwner = folder.CreatedByUserId == user.Id ||
                              folder.FullPath.Contains($"{myCleanName} Vault", StringComparison.OrdinalIgnoreCase);

        if (!isVaultOrOwner && !Permissions.HasPermission(user.Id, folder.Id, PermissionFlags.Delete) && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Delete permission required." });

        string parentPath = "/Company Documents";
        if (folder.ParentId.HasValue)
        {
            var parent = _folderRepo.GetById(folder.ParentId.Value);
            if (parent != null) parentPath = parent.FullPath;
        }

        _folderRepo.Delete(folder.Id);

        // Also delete the physical directory on disk (if it exists)
        try
        {
            string relPath = folder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
            string physicalDir = Path.Combine(_config.Server.StoragePath, relPath);
            if (Directory.Exists(physicalDir))
                Directory.Delete(physicalDir, recursive: true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not delete physical directory for folder '{Name}'", folder.Name);
        }

        Audit.Log(user.Id, user.Username, AuditAction.FolderDelete, "Folder", folder.Id, folder.Name, $"Deleted directory '{folder.Name}' from IP {client.IpAddress}", client.IpAddress, client.DeviceName, resourcePath: folder.FullPath);

        // Broadcast to other clients so everyone's workspace list auto-syncs in real time
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "Folder Deleted",
            Message = $"{user.FullName} deleted folder '{folder.Name}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = parentPath }));
    }

    private Packet HandleDeleteDirectory(ClientConnection client, Packet packet)
    {
        return HandleDeleteDirectoryAsync(client, packet).GetAwaiter().GetResult();
    }

    private async Task<Packet> HandleFileDownloadAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileDownloadRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Document not found." });

        bool canRead = Permissions.HasPermission(user.Id, file.FolderId, PermissionFlags.Read)
                       || user.Role is (UserRole.SuperAdmin or UserRole.Admin)
                       || _fileRepo.IsFileSharedWith(file.Id, user.Id);
        if (!canRead)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Read permission denied." });

        if (!TrackAndCheckBulkAnomaly(user, "download", _downloadActivityWindow, client.IpAddress))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Security Alert: Account auto-locked due to 50+ rapid downloads. Contact your administrator." });

        int targetVersionNumber = (req.VersionNumber.HasValue && req.VersionNumber.Value > 0)
            ? req.VersionNumber.Value
            : file.CurrentVersion;

        var dlFolder = _folderRepo.GetById(file.FolderId);
        string relFolder = (dlFolder?.FullPath ?? "/Company Documents").TrimStart('/');
        string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
        string physicalFile = Path.Combine(physicalDir, file.FileName);

        byte[]? fileData = null;

        // 1. If download is for the current active version and physical file exists on server disk,
        // read directly from physical file (guarantees freshly restored and saved contents are returned immediately).
        if (targetVersionNumber == file.CurrentVersion && File.Exists(physicalFile))
        {
            try
            {
                fileData = await File.ReadAllBytesAsync(physicalFile);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read physical file {Path}, falling back to vault storage", physicalFile);
            }
        }

        // 2. If physical file is absent or specific older version requested, retrieve from encrypted vault storage
        if (fileData == null || fileData.Length == 0)
        {
            var targetVersion = _fileRepo.GetVersion(file.Id, targetVersionNumber)
                                ?? _fileRepo.GetCurrentVersion(file.Id)
                                ?? _fileRepo.GetLatestVersion(file.Id);

            if (targetVersion == null)
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = $"File content version v{targetVersionNumber} not found." });

            // Throttle downloads to ensure RAM remains predictable under 200+ concurrency
            await _downloadLimiter.WaitAsync();
            try
            {
                if (!string.IsNullOrEmpty(targetVersion.StoragePath) && File.Exists(targetVersion.StoragePath))
                {
                    fileData = await File.ReadAllBytesAsync(targetVersion.StoragePath);
                }
                else
                {
                    fileData = await FileStorage.RetrieveFileAsync(targetVersion.StoragePath);
                }
            }
            finally
            {
                _downloadLimiter.Release();
            }
        }

        string dlPath = (dlFolder?.FullPath ?? "") + "/" + file.FileName;
        Audit.Log(user.Id, user.Username, AuditAction.FileDownload, "File", file.Id, file.FileName,
            $"Downloaded v{targetVersionNumber} ({fileData.Length} bytes)", client.IpAddress, client.DeviceName, resourcePath: dlPath);

        // Record into user-specific recent files
        _fileRepo.RecordUserRecentFile(user.Id, file.Id);

        return Packet.Create(MessageType.FILE_DATA, new FileChunkData
        {
            TransferId = Guid.NewGuid().ToString("N"),
            ChunkIndex = 0,
            Data = fileData,
            IsLastChunk = true
        });
    }

    private Packet HandleFileUploadStart(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileUploadStartRequest>();
        int targetFolderId = req.FolderId;

        // If FileId is provided, resolve folder directly from file
        if (req.FileId > 0)
        {
            var existingFile = _fileRepo.GetById(req.FileId);
            if (existingFile != null)
            {
                targetFolderId = existingFile.FolderId;
            }
        }

        var folder = _folderRepo.GetById(targetFolderId);
        if (folder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Target folder not found." });

        bool canWrite = (Permissions.HasPermission(user.Id, folder.Id, PermissionFlags.Write) || user.Role is (UserRole.SuperAdmin or UserRole.Admin))
                        || (req.FileId > 0 && _fileRepo.IsFileSharedWith(req.FileId, user.Id));
        if (!canWrite)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission denied on target folder." });

        string transferId = Guid.NewGuid().ToString("N");
        var session = new UploadSessionState(transferId, targetFolderId, req.FileName, req.FileSize, req.FileHash, user.Id, req.FileId);
        _uploadSessions[transferId] = session;

        return Packet.Create(MessageType.FILE_UPLOAD_START, new FileUploadStartResponse
        {
            TransferId = transferId,
            Accepted = true
        });
    }

    private Packet HandleFileUploadData(ClientConnection client, Packet packet)
    {
        var chunk = packet.GetPayload<FileChunkData>();
        if (!_uploadSessions.TryGetValue(chunk.TransferId, out var uploadSession))
        {
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Upload transfer session not found." });
        }

        if (chunk.Data != null && chunk.Data.Length > 0)
        {
            uploadSession.AppendChunk(chunk.Data);
        }

        return Packet.Create(MessageType.FILE_UPLOAD_DATA, new FileChunkData
        {
            TransferId = chunk.TransferId,
            ChunkIndex = chunk.ChunkIndex,
            IsLastChunk = false
        });
    }

    private async Task<Packet> HandleFileUploadCompleteAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var chunk = packet.GetPayload<FileChunkData>();
        if (!_uploadSessions.TryRemove(chunk.TransferId, out var uploadSession))
        {
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Upload transfer session not found." });
        }

        if (chunk.Data != null && chunk.Data.Length > 0)
        {
            uploadSession.AppendChunk(chunk.Data);
        }

        byte[] completeBytes = uploadSession.GetCombinedBytes();
        uploadSession.Dispose();

        FileEntry? existing = null;
        if (uploadSession.FileId > 0)
        {
            existing = _fileRepo.GetById(uploadSession.FileId);
        }
        if (existing == null)
        {
            existing = _fileRepo.GetByFolderId(uploadSession.FolderId)
                .FirstOrDefault(f => string.Equals(f.FileName, uploadSession.FileName, StringComparison.OrdinalIgnoreCase));
        }

        int fileId;
        int nextVersion;

        if (existing == null)
        {
            var newFile = new FileEntry
            {
                FolderId = uploadSession.FolderId,
                FileName = uploadSession.FileName,
                FileHash = uploadSession.ExpectedHash,
                FileSize = completeBytes.Length,
                MimeType = GetMimeType(uploadSession.FileName),
                CurrentVersion = 1,
                UploadedByUserId = user.Id,
                CreatedAt = DateTime.UtcNow,
                ModifiedAt = DateTime.UtcNow,
                Category = DocumentCategory.General
            };

            fileId = _fileRepo.Create(newFile);
            nextVersion = 1;

            var uploadFolder = _folderRepo.GetById(uploadSession.FolderId);
            string fileLocationPath = (uploadFolder?.FullPath ?? "") + "/" + uploadSession.FileName;

            Audit.Log(user.Id, user.Username, AuditAction.FileUpload, "File", fileId, newFile.FileName,
                $"Uploaded new file ({completeBytes.Length} bytes) directly to vault from IP {client.IpAddress} ({client.DeviceName})", client.IpAddress, client.DeviceName, resourcePath: fileLocationPath);
        }
        else
        {
            fileId = existing.Id;
            nextVersion = Math.Max(existing.CurrentVersion, _fileRepo.GetMaxVersionNumber(existing.Id)) + 1;

            // Archive previous version to FileVersions
            try
            {
                var targetFolder = _folderRepo.GetById(uploadSession.FolderId);
                string relFolder = (targetFolder?.FullPath ?? "/Company Documents").TrimStart('/');
                string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
                string physicalFile = Path.Combine(physicalDir, existing.FileName);
                if (File.Exists(physicalFile))
                {
                    string versionsDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "versions", fileId.ToString());
                    Directory.CreateDirectory(versionsDir);
                    string archiveFile = Path.Combine(versionsDir, $"v{existing.CurrentVersion}_{existing.FileName}");
                    File.Copy(physicalFile, archiveFile, overwrite: true);

                    _fileRepo.CreateVersion(new FileVersion
                    {
                        FileId = fileId,
                        VersionNumber = existing.CurrentVersion,
                        StoragePath = archiveFile,
                        FileHash = existing.FileHash,
                        FileSize = existing.FileSize,
                        UploadedByUserId = existing.UploadedByUserId,
                        ChangeNote = $"Auto-archived prior to update v{nextVersion}",
                        CreatedAt = existing.ModifiedAt
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to archive previous version of file {FileName}", existing.FileName);
            }

            existing.CurrentVersion = nextVersion;
            existing.FileSize = completeBytes.Length;
            existing.FileHash = uploadSession.ExpectedHash;
            existing.UploadedByUserId = user.Id;
            existing.ModifiedAt = DateTime.UtcNow;
            existing.ComplianceTags = null; // Clear restored tag when updating with a new version
            _fileRepo.Update(existing);

            var uploadFolder = _folderRepo.GetById(uploadSession.FolderId);
            string fileLocationPath = (uploadFolder?.FullPath ?? "") + "/" + uploadSession.FileName;

            Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", fileId, existing.FileName,
                $"Direct auto-saved update v{nextVersion} ({completeBytes.Length} bytes) from IP {client.IpAddress} ({client.DeviceName})", client.IpAddress, client.DeviceName, resourcePath: fileLocationPath);
        }

        string storagePath = await FileStorage.StoreFileAsync(completeBytes, fileId, nextVersion);

        // Mirror physical file into department/workspace folder on server disk
        try
        {
            var targetFolder = _folderRepo.GetById(uploadSession.FolderId);
            string relFolder = (targetFolder?.FullPath ?? "/Company Documents").TrimStart('/');
            string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(physicalDir);
            string physicalFile = Path.Combine(physicalDir, uploadSession.FileName);
            await File.WriteAllBytesAsync(physicalFile, completeBytes);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to mirror file {FileName} to physical folder", uploadSession.FileName);
        }

        _fileRepo.CreateVersion(new FileVersion
        {
            FileId = fileId,
            VersionNumber = nextVersion,
            StoragePath = storagePath,
            FileHash = uploadSession.ExpectedHash,
            FileSize = completeBytes.Length,
            UploadedByUserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ChangeNote = $"Direct save via client app"
        });

        // Enforce version retention limit set by Admin (e.g. 3 versions)
        int maxVersions = _config.Server.MaxVersionsPerFile > 0 
            ? _config.Server.MaxVersionsPerFile 
            : (int.TryParse(_fileRepo.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : 10);
        PruneFileVersions(fileId, maxVersions);

        // Record into user-specific recent files
        _fileRepo.RecordUserRecentFile(user.Id, fileId);

        // Broadcast to all other clients so their folder view refreshes in real time
        await TcpServer.BroadcastAsync(
            Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FileUpdate",
                Title = "File Updated",
                Message = $"{user.FullName} saved '{uploadSession.FileName}' (v{nextVersion})"
            }),
            c => c.Id != client.Id);

        return Packet.Create(MessageType.FILE_UPLOAD_COMPLETE, new FileInfoResponse
        {
            Id = fileId,
            FolderId = uploadSession.FolderId,
            FileName = uploadSession.FileName,
            FileSize = completeBytes.Length,
            CurrentVersion = nextVersion,
            FileHash = uploadSession.ExpectedHash,
            UploadedByUserId = user.Id,
            ModifiedAt = DateTime.UtcNow
        });
    }

    private async Task<Packet> HandleFileLockAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileLockRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.FILE_LOCK, new FileLockResponse { Success = false, ErrorMessage = "File not found." });

        bool canEdit = (Permissions.HasPermission(user.Id, file.FolderId, PermissionFlags.Write) || user.Role is (UserRole.SuperAdmin or UserRole.Admin))
                       || _fileRepo.IsFileSharedWith(file.Id, user.Id);
        if (req.Lock && !canEdit)
            return Packet.Create(MessageType.FILE_LOCK, new FileLockResponse { Success = false, ErrorMessage = "Write permission denied to lock this document." });

        if (req.Lock)
        {
            if (file.IsLocked && file.LockedByUserId != user.Id)
            {
                var lockHolder = file.LockedByUserId.HasValue ? _userRepo.GetById(file.LockedByUserId.Value)?.FullName : "Another user";
                return Packet.Create(MessageType.FILE_LOCK, new FileLockResponse
                {
                    Success = false,
                    LockedBy = lockHolder,
                    ErrorMessage = $"File is currently locked for editing by {lockHolder}."
                });
            }

            var lockFolder = _folderRepo.GetById(file.FolderId);
            string lockPath = (lockFolder?.FullPath ?? "") + "/" + file.FileName;

            _fileRepo.SetLock(file.Id, user.Id);
            _fileRepo.RecordUserRecentFile(user.Id, file.Id);
            // File lock/unlock audit logging removed per user request

            await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FileLock",
                Title = "File Locked",
                Message = $"{file.FileName} is now locked by {user.FullName}"
            }));

            return Packet.Create(MessageType.FILE_LOCK, new FileLockResponse { Success = true, LockedBy = user.FullName });
        }
        else
        {
            if (file.IsLocked && file.LockedByUserId == user.Id)
            {
                var unlockFolder = _folderRepo.GetById(file.FolderId);
                string unlockPath = (unlockFolder?.FullPath ?? "") + "/" + file.FileName;

                _fileRepo.SetLock(file.Id, null);
                // File lock/unlock audit logging removed per user request

                await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "FileUnlock",
                    Title = "File Unlocked",
                    Message = $"{file.FileName} was unlocked"
                }));
            }

            return Packet.Create(MessageType.FILE_LOCK, new FileLockResponse { Success = true });
        }
    }

    private Packet HandleFileDelete(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileLockRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        var delFolder = _folderRepo.GetById(file.FolderId);
        string delPath = (delFolder?.FullPath ?? "") + "/" + file.FileName;

        // STRICT DELETE RESTRICTION: No user can delete files inside any Shared or Common Shared workspace!
        if (delPath.Contains("Shared", StringComparison.OrdinalIgnoreCase) && user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Delete permission is strictly prohibited in shared folders (Pharma Data Integrity & Compliance Policy)." });

        // Permission check — SuperAdmin/Admin, Personal Vault owners, or users explicitly granted Delete permission
        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        string personalVaultPrefix = $"/Company Documents/{(string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName.Trim())} Vault";
        bool isInOwnPersonalVault = delPath.StartsWith(personalVaultPrefix, StringComparison.OrdinalIgnoreCase);
        if (!isAdmin && !isInOwnPersonalVault && !Permissions.HasPermission(user.Id, file.FolderId, PermissionFlags.Delete))
            return Packet.Create(MessageType.ERROR, new ErrorResponse
            {
                Code = 403,
                Message = $"You do not have DELETE permission on this folder. Contact your administrator to enable Delete access on '{delFolder?.Name ?? "this folder"}'."
            });

        if (!TrackAndCheckBulkAnomaly(user, "delete", _deleteActivityWindow, client.IpAddress))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Security Alert: Account auto-locked due to 50+ rapid deletions. Contact your administrator." });

        // Soft delete to Recycle Bin
        _fileRepo.SoftDelete(file.Id, user.Id);

        // Move mirrored physical file out of the workspace folder into vault trash
        // (prevents auto-discover from immediately re-ingesting it into the workspace)
        if (delFolder != null)
        {
            try
            {
                string relFolder = delFolder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder);
                string physicalFile = Path.Combine(physicalDir, file.FileName);
                if (File.Exists(physicalFile))
                {
                    string trashDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "trash", file.Id.ToString());
                    Directory.CreateDirectory(trashDir);
                    string trashFile = Path.Combine(trashDir, file.FileName);
                    if (File.Exists(trashFile)) File.Delete(trashFile);
                    File.Move(physicalFile, trashFile);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed moving physical file to trash for {FileName}", file.FileName);
            }
        }

        Audit.Log(user.Id, user.Username, AuditAction.FileDelete, "File", file.Id, file.FileName, "Moved file to Recycle Bin", client.IpAddress, client.DeviceName, resourcePath: delPath);

        // Broadcast to other clients so file list immediately removes deleted file
        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "File Moved to Trash",
            Message = $"{user.FullName} moved '{file.FileName}' to Recycle Bin"
        }), c => c.Id != client.Id);

        return Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "Success", Title = "Recycle Bin", Message = $"{file.FileName} was moved to Recycle Bin." });
    }

    private Packet HandleListTrash(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var trash = isAdmin ? _fileRepo.GetTrashFilesAdmin() : _fileRepo.GetTrashFiles(user.Id);
        var editorNames = _fileRepo.GetLastEditorNames(trash.Select(x => x.Id));
        var files = trash.Select(f =>
        {
            var uploader = _userRepo.GetById(f.UploadedByUserId)?.FullName ?? "System";
            return new FileInfo
            {
                Id = f.Id,
                FileName = f.FileName,
                FileSize = f.FileSize,
                CurrentVersion = f.CurrentVersion,
                MimeType = f.MimeType,
                Category = f.Category,
                ModifiedAt = f.ModifiedAt,
                UploadedBy = uploader,
                LastModifiedBy = editorNames.TryGetValue(f.Id, out var en) && !string.IsNullOrWhiteSpace(en) ? en : uploader,
                ExpiryDate = f.ExpiryDate,
                ReviewDate = f.ReviewDate,
                IsFavorite = _fileRepo.IsFileFavoritedByUser(f.Id, user.Id),
                Notes = f.Notes,
                IsDeleted = true,
                DeletedAt = f.DeletedAt
            };
        }).ToList();

        return Packet.Create(MessageType.FILE_TRASH_LIST, new TrashListResponse { Files = files });
    }

    private async Task<Packet> HandleRestoreTrashAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<TrashActionRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        bool isAdminUser = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        if (req.TargetFolderId.HasValue && req.TargetFolderId.Value != file.FolderId)
        {
            var destFolder = _folderRepo.GetById(req.TargetFolderId.Value);
            if (destFolder == null)
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Destination folder not found." });

            bool isDestSpecial = string.Equals(destFolder.FullPath, "/Company Documents/Common Shared", StringComparison.OrdinalIgnoreCase)
                                 || destFolder.FullPath.StartsWith("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase);
            var destPerms = Permissions.GetEffectivePermissions(user.Id, destFolder.Id);
            if (!isAdminUser && !isDestSpecial && (destPerms & PermissionFlags.Write) == 0)
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission required on destination folder." });

            file.FolderId = destFolder.Id;
            _fileRepo.Update(file);
        }

        _fileRepo.RestoreFromTrash(file.Id);

        // Move mirrored physical file back from vault trash to workspace folder
        var resFolder = _folderRepo.GetById(file.FolderId);
        if (resFolder != null)
        {
            try
            {
                string relFolder = resFolder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder);
                Directory.CreateDirectory(physicalDir);
                string physicalFile = Path.Combine(physicalDir, file.FileName);

                string trashDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "trash", file.Id.ToString());
                string trashFile = Path.Combine(trashDir, file.FileName);
                if (File.Exists(trashFile))
                {
                    File.Move(trashFile, physicalFile, overwrite: true);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed restoring physical file from trash for {FileName}", file.FileName);
            }
        }

        Audit.Log(user.Id, user.Username, AuditAction.FileUpload, "File", file.Id, file.FileName, "Restored file from Recycle Bin", client.IpAddress, client.DeviceName);

        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "File Restored",
            Message = $"{user.FullName} restored '{file.FileName}' from Recycle Bin"
        }), c => c.Id != client.Id);

        return HandleListTrash(client, packet);
    }

    private async Task<Packet> HandlePurgeTrashAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<TrashActionRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin) && file.UploadedByUserId != user.Id && file.DeletedByUserId != user.Id)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Only administrators or the owner can permanently delete files from Trash." });

        var delFolder = _folderRepo.GetById(file.FolderId);
        string delPath = (delFolder?.FullPath ?? "") + "/" + file.FileName;

        _fileRepo.Delete(file.Id);
        FileStorage.DeleteFileDirectory(file.Id);

        try
        {
            // Clean up vault trash directory
            string trashDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "trash", file.Id.ToString());
            if (Directory.Exists(trashDir))
            {
                Directory.Delete(trashDir, recursive: true);
            }

            // Clean up workspace mirror if present
            if (delFolder != null)
            {
                string relFolder = delFolder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder);
                string physicalFile = Path.Combine(physicalDir, file.FileName);
                if (File.Exists(physicalFile))
                {
                    File.Delete(physicalFile);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not delete physical file during purge: {FileName}", file.FileName);
        }

        Audit.Log(user.Id, user.Username, AuditAction.FileDelete, "File", file.Id, file.FileName, "Permanently purged file from Recycle Bin", client.IpAddress, client.DeviceName, resourcePath: delPath);

        return HandleListTrash(client, packet);
    }

    private Packet HandleToggleFavorite(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<ToggleFavoriteRequest>();
        _fileRepo.ToggleFavorite(req.FileId, req.IsFavorite, user.Id);
        return Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "Success", Title = "Favorites", Message = req.IsFavorite ? "Added to Favorites" : "Removed from Favorites" });
    }

    private Packet HandleSetExpiry(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<SetExpiryRequest>();
        _fileRepo.SetDocumentDates(req.FileId, req.ExpiryDate, req.ReviewDate);
        var f = _fileRepo.GetById(req.FileId);
        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", req.FileId, f?.FileName,
            $"Updated document dates - Expiry: {(req.ExpiryDate.HasValue ? req.ExpiryDate.Value.ToString("yyyy-MM-dd HH:mm") : "None")}, Review: {(req.ReviewDate.HasValue ? req.ReviewDate.Value.ToString("yyyy-MM-dd HH:mm") : "None")}",
            client.IpAddress, client.DeviceName);
        return Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "Success", Title = "Document Dates", Message = "Document review and expiry dates saved." });
    }

    private Packet HandleListComments(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileCommentsRequest>();
        var comments = _fileRepo.GetComments(req.FileId).Select(c => new FileCommentDto
        {
            Id = c.Id,
            FileId = c.FileId,
            UserId = c.UserId,
            Username = c.Username,
            UserFullName = c.UserFullName,
            CommentText = c.CommentText,
            CreatedAt = c.CreatedAt
        }).ToList();

        return Packet.Create(MessageType.FILE_COMMENTS_LIST, new FileCommentsResponse { FileId = req.FileId, Comments = comments });
    }

    private async Task<Packet> HandleAddCommentAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<AddCommentRequest>();
        _fileRepo.AddComment(req.FileId, user.Id, user.Username, user.FullName, req.CommentText);

        var file = _fileRepo.GetById(req.FileId);
        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", req.FileId, file?.FileName, $"Added comment: {req.CommentText}", client.IpAddress, client.DeviceName);

        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "CommentAdded",
            Title = "New Comment",
            Message = $"{user.FullName} commented on '{file?.FileName}': {req.CommentText}",
            SenderUserId = user.Id,
            SenderUsername = user.Username
        }), c => c.Id != client.Id);

        // Check for user mentions/tags e.g. @username
        var matches = System.Text.RegularExpressions.Regex.Matches(req.CommentText, @"@([a-zA-Z0-9_\.\-]+)");
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            string taggedName = m.Groups[1].Value;
            var targetUser = _userRepo.GetByUsername(taggedName);
            if (targetUser != null && targetUser.Id != user.Id && file != null)
            {
                // Auto-grant READ-ONLY permission to tagged user (even if in a personal vault)
                _fileRepo.ShareFile(file.Id, user.Id, targetUser.Id, $"Tagged by @{user.Username}: \"{req.CommentText}\"");

                Audit.Log(user.Id, user.Username, AuditAction.FileShare, "File", file.Id, file.FileName,
                    $"Auto-granted Read-Only access to @{targetUser.Username} via comment tag", client.IpAddress, client.DeviceName);

                _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "UserMentioned",
                    Title = "💬 You Were Tagged in a Comment",
                    Message = $"{user.FullName} tagged you on '{file.FileName}': \"{req.CommentText}\"",
                    SenderUserId = user.Id,
                    SenderUsername = user.Username,
                    TargetUserId = targetUser.Id,
                    TargetUsername = targetUser.Username
                }), c => c.UserId == targetUser.Id);

                _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "FileShared",
                    Title = "📁 File Shared with You",
                    Message = $"{user.FullName} tagged you on '{file.FileName}'. You now have Read-Only access.",
                    SenderUserId = user.Id,
                    SenderUsername = user.Username,
                    TargetUserId = targetUser.Id,
                    TargetUsername = targetUser.Username
                }), c => c.UserId == targetUser.Id);
            }
        }

        // Notify file owner if different from commenter
        if (file != null && file.UploadedByUserId > 0 && file.UploadedByUserId != user.Id)
        {
            var owner = _userRepo.GetById(file.UploadedByUserId);
            if (owner != null)
            {
                _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "CommentAdded",
                    Title = "💬 New Comment on Your Document",
                    Message = $"{user.FullName} commented on your file '{file.FileName}': \"{req.CommentText}\"",
                    SenderUserId = user.Id,
                    SenderUsername = user.Username,
                    TargetUserId = owner.Id,
                    TargetUsername = owner.Username
                }), c => c.UserId == owner.Id);
            }
        }

        return HandleListComments(client, Packet.Create(MessageType.FILE_COMMENTS_LIST, new FileCommentsRequest { FileId = req.FileId }));
    }

    private Packet HandleListVersions(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileVersionsRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        int maxVersions = _config.Server.MaxVersionsPerFile > 0 
            ? _config.Server.MaxVersionsPerFile 
            : (int.TryParse(_fileRepo.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : 10);
        PruneFileVersions(file.Id, maxVersions);

        var versions = _fileRepo.GetVersions(req.FileId).Select(v =>
        {
            var uploader = _userRepo.GetById(v.UploadedByUserId)?.FullName ?? "User";
            return new FileVersionDto
            {
                Id = v.Id,
                VersionNumber = v.VersionNumber,
                FileSize = v.FileSize,
                FileHash = v.FileHash,
                UploadedByUserId = v.UploadedByUserId,
                UploadedByName = uploader,
                ChangeNote = v.ChangeNote,
                CreatedAt = v.CreatedAt
            };
        }).ToList();

        return Packet.Create(MessageType.FILE_VERSIONS_LIST, new FileVersionsResponse
        {
            FileId = file.Id,
            FileName = file.FileName,
            CurrentVersion = file.CurrentVersion,
            Versions = versions
        });
    }

    private async Task<Packet> HandleRestoreVersionAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<RestoreVersionRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        var versions = _fileRepo.GetVersions(req.FileId);
        var targetVersion = versions.FirstOrDefault(v => v.VersionNumber == req.VersionNumber);
        if (targetVersion == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = $"Version v{req.VersionNumber} record not found." });

        byte[] restoredBytes;
        try
        {
            if (!string.IsNullOrEmpty(targetVersion.StoragePath) && File.Exists(targetVersion.StoragePath))
            {
                restoredBytes = await File.ReadAllBytesAsync(targetVersion.StoragePath);
            }
            else
            {
                restoredBytes = await FileStorage.RetrieveFileAsync(targetVersion.StoragePath);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed retrieving version v{Version} for file {FileId}", req.VersionNumber, req.FileId);
            string versionsDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "versions", file.Id.ToString());
            string archiveFile = Path.Combine(versionsDir, $"v{targetVersion.VersionNumber}_{file.FileName}");
            if (File.Exists(archiveFile))
            {
                restoredBytes = await File.ReadAllBytesAsync(archiveFile);
            }
            else
            {
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = $"Version v{req.VersionNumber} data could not be retrieved: {ex.Message}" });
            }
        }

        // Archive current version
        var targetFolder = _folderRepo.GetById(file.FolderId);
        string relFolder = (targetFolder?.FullPath ?? "/Company Documents").TrimStart('/');
        string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
        string physicalFile = Path.Combine(physicalDir, file.FileName);

        if (File.Exists(physicalFile))
        {
            string versionsDir = Path.Combine(_config.Server.StoragePath, ".pharma_vault", "versions", file.Id.ToString());
            Directory.CreateDirectory(versionsDir);
            string archiveFile = Path.Combine(versionsDir, $"v{file.CurrentVersion}_{file.FileName}");
            File.Copy(physicalFile, archiveFile, overwrite: true);

            if (!versions.Any(v => v.VersionNumber == file.CurrentVersion))
            {
                _fileRepo.CreateVersion(new FileVersion
                {
                    FileId = file.Id,
                    VersionNumber = file.CurrentVersion,
                    StoragePath = archiveFile,
                    FileHash = file.FileHash,
                    FileSize = file.FileSize,
                    UploadedByUserId = file.UploadedByUserId,
                    ChangeNote = $"Archived prior to restoring v{req.VersionNumber}",
                    CreatedAt = file.ModifiedAt
                });
            }
        }

        // Apply restored version directly: file version becomes the restored version (req.VersionNumber)
        // Does NOT increment to a new version (e.g. v4 restored to v3 stays v3, not v5)
        file.CurrentVersion = req.VersionNumber;
        file.FileSize = restoredBytes.Length;
        file.FileHash = targetVersion.FileHash;
        file.ModifiedAt = DateTime.UtcNow;
        file.ComplianceTags = "RESTORED";
        _fileRepo.Update(file);

        // Record into user-specific recent files
        _fileRepo.RecordUserRecentFile(user.Id, file.Id);

        Directory.CreateDirectory(physicalDir);
        await File.WriteAllBytesAsync(physicalFile, restoredBytes);

        try
        {
            await FileStorage.StoreFileAsync(restoredBytes, file.Id, req.VersionNumber);
        }
        catch { }

        // Prune older versions if total exceeds Admin MaxFileVersions setting
        int maxVersions = _config.Server.MaxVersionsPerFile > 0 
            ? _config.Server.MaxVersionsPerFile 
            : (int.TryParse(_fileRepo.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : 10);
        PruneFileVersions(file.Id, maxVersions);

        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", file.Id, file.FileName,
            $"Restored file '{file.FileName}' back to version v{req.VersionNumber} ({restoredBytes.Length} bytes)",
            client.IpAddress, client.DeviceName, resourcePath: (targetFolder?.FullPath ?? "") + "/" + file.FileName);

        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "Version Restored",
            Message = $"{user.FullName} restored '{file.FileName}' to v{req.VersionNumber}"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = targetFolder?.FullPath ?? "/Company Documents" }));
    }

    private void PruneFileVersions(int fileId, int maxVersions)
    {
        if (maxVersions <= 0) return;
        try
        {
            var allVers = _fileRepo.GetVersions(fileId); // Ordered by VersionNumber DESC
            if (allVers.Count > maxVersions)
            {
                var toPrune = allVers.Skip(maxVersions).ToList();
                foreach (var pv in toPrune)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(pv.StoragePath) && File.Exists(pv.StoragePath))
                            File.Delete(pv.StoragePath);
                        FileStorage.DeleteFile(pv.StoragePath);
                    }
                    catch { }
                    _fileRepo.DeleteVersion(pv.Id);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to prune older versions for file {FileId}", fileId);
        }
    }

    private void PruneAllFilesToMaxVersions()
    {
        try
        {
            int maxVersions = _config.Server.MaxVersionsPerFile > 0 
                ? _config.Server.MaxVersionsPerFile 
                : (int.TryParse(_fileRepo.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : 10);
            if (maxVersions <= 0) return;

            var allFileIds = _fileRepo.GetAllFileIds();
            foreach (var fid in allFileIds)
            {
                PruneFileVersions(fid, maxVersions);
            }
            Log.Information("Startup version pruning completed across {Count} files (MaxVersions={Max}).", allFileIds.Count, maxVersions);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed background pruning of older file versions");
        }
    }

    private Packet HandleGetFolderTree(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        bool isAdminUser = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        string myCleanName = !string.IsNullOrWhiteSpace(user.FullName) ? user.FullName.Trim() : user.Username.Trim();
        string myVaultSuffix = $"{myCleanName} Vault";

        var allDbFolders = _folderRepo.GetFullTree();
        var accessibleFolders = allDbFolders.Where(f =>
        {
            if (f.ParentId == null && f.FullPath == "/Company Documents") return false; // Root container
            // "Shared with Me" is a virtual shared-document inbox backed by FileShares, NOT a move destination;
            // its per-user subfolders (/Shared with Me/{username}) are internal mailboxes and must never be shown.
            if (f.FullPath.Equals("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase) ||
                f.FullPath.StartsWith("/Company Documents/Shared with Me/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (isAdminUser) return true;
            // For regular employees, other users' personal vaults and their subfolders are hidden
            if (!isAdminUser)
            {
                if (f.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase) && 
                    !f.Name.EndsWith(myVaultSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                if (f.FullPath.Contains(" Vault/", StringComparison.OrdinalIgnoreCase) &&
                    !f.FullPath.Contains($"{myCleanName} Vault/", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            if (string.Equals(f.Name, "Common Shared", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (f.FullPath.Contains($"{myCleanName} Vault", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            var perms = Permissions.GetEffectivePermissions(user.Id, f.Id);
            return (perms & PermissionFlags.Read) != 0;
        })
        .Select(f =>
        {
            var perms = Permissions.GetEffectivePermissions(user.Id, f.Id);
            bool isVaultOrOwner = f.CreatedByUserId == user.Id ||
                                  f.FullPath.Contains($"{myCleanName} Vault", StringComparison.OrdinalIgnoreCase);
            bool isSpecial = string.Equals(f.Name, "Common Shared", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(f.Name, "Shared with Me", StringComparison.OrdinalIgnoreCase);
            return new FolderInfo
            {
                Id = f.Id,
                ParentId = f.ParentId,
                Name = f.Name,
                FullPath = f.FullPath,
                IsSystem = f.IsSystem,
                IsLocked = false,
                CanWrite = isVaultOrOwner || isSpecial || (perms & PermissionFlags.Write) != 0 || isAdminUser,
                CanDelete = (isVaultOrOwner || (perms & PermissionFlags.Delete) != 0 || isAdminUser) && !isSpecial
            };
        }).ToList();

        return Packet.Create(MessageType.FOLDER_TREE_RESPONSE, new FolderTreeResponse
        {
            Folders = accessibleFolders
        });
    }

    public static List<string> GetIndustryFolderCatalog(string industry)
    {
        return industry switch
        {
            "None" or "Blank" or "Manual" or "Blank Vault" or "Blank Vault (Admin creates manually)" or "Custom / Blank" => [],
            "Pharma" or "Pharma & Healthcare" =>
            [
                "Quality Control (QC)",
                "Quality Assurance (QA)",
                "Production & Manufacturing",
                "Standard Operating Procedures (SOP)",
                "Batch Manufacturing Records (BMR)",
                "Certificates of Analysis (COA)",
                "Regulatory & Compliance",
                "Research & Development (R&D)",
                "Warehouse & Logistics",
                "Common Shared"
            ],
            "Finance" or "Finance & Tax" =>
            [
                "Invoices & Billing",
                "Tax Filings & GST Returns",
                "Audit Reports & Compliance",
                "Financial Statements & Balance Sheets",
                "Banking & Reconciliations",
                "Client Accounts & Ledgers",
                "Payroll & Expense Claims",
                "Vendor Bills & Receipts",
                "Common Shared"
            ],
            "Legal" or "Legal & Contracts" =>
            [
                "Active Client Case Files",
                "Contracts & Agreements",
                "NDAs & Confidentiality",
                "Court Filings & Affidavits",
                "Legal Notices & Correspondence",
                "Regulatory Filings & Patents",
                "Closed & Archived Cases",
                "Templates & Legal Drafts",
                "Common Shared"
            ],
            "Manufacturing" or "Manufacturing & QC" =>
            [
                "Production & Assembly",
                "Quality Inspection & Testing",
                "Bills of Materials (BOM)",
                "CAD Drawings & Blueprints",
                "Machine Maintenance & Calibration",
                "Supply Chain & Procurement",
                "Safety & Environmental (HSE)",
                "Standard Operating Procedures (SOP)",
                "Common Shared"
            ],
            "IT" or "IT & Software" =>
            [
                "Architecture & Tech Specs",
                "Release Notes & Deployments",
                "Security & Penetration Testing",
                "Server Configurations & Cloud",
                "API & Developer Documentation",
                "IT Policies & Guidelines",
                "Customer Contracts & SLAs",
                "Research & Prototypes",
                "Common Shared"
            ],
            "HR" or "HR & Admin" =>
            [
                "Employee Records & Resumes",
                "Offer Letters & Contracts",
                "Company Policies & Handbooks",
                "Payroll & Benefits",
                "Performance Appraisals",
                "Training & Certifications",
                "Exit & Offboarding",
                "Common Shared"
            ],
            "Hospital" or "Hospital & Healthcare" =>
            [
                "Patient Records & Histories",
                "Diagnostic Reports & Labs",
                "Billing & Insurance Claims",
                "Doctor Schedules & Rotas",
                "Clinical Protocols & Guidelines",
                "Pharmacy & Medical Equipment",
                "NABH & Hospital Compliance",
                "Common Shared"
            ],
            _ => // General Corporate Business
            [
                "Executive & Board Minutes",
                "Operations & Projects",
                "Marketing & Sales Proposals",
                "Procurement & Purchase Orders",
                "Human Resources (HR)",
                "Accounting & Finance",
                "Legal & Compliance",
                "Templates & Forms",
                "Common Shared"
            ]
        };
    }

    private async Task<Packet> HandleGenerateIndustryWorkspacesAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin privileges required." });

        var req = packet.GetPayload<GenerateIndustryWorkspacesRequest>();
        var root = _folderRepo.GetByPath("/Company Documents") ?? _folderRepo.GetById(1);
        if (root == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 500, Message = "Root folder not found." });

        var foldersToCreate = req.CustomFolders != null && req.CustomFolders.Count > 0
            ? req.CustomFolders
            : GetIndustryFolderCatalog(req.Industry);

        var created = new List<string>();
        foreach (var name in foldersToCreate)
        {
            var cleanName = name.Trim();
            if (string.IsNullOrWhiteSpace(cleanName)) continue;
            string catPath = $"/Company Documents/{cleanName}";
            var existing = _folderRepo.GetByPath(catPath);
            if (existing == null)
            {
                var newFolder = new Folder
                {
                    ParentId = root.Id,
                    Name = cleanName,
                    FullPath = catPath,
                    CreatedByUserId = user.Id,
                    CreatedAt = DateTime.UtcNow,
                    IsSystem = false
                };
                int newId = _folderRepo.Create(newFolder);
                _permRepo.Create(new Permission { FolderId = newId, UserId = user.Id, Flags = PermissionFlags.All, GrantedByUserId = user.Id });
                created.Add(cleanName);
            }

            // Ensure physical disk directory on server
            string catDir = Path.Combine(_config.Server.StoragePath, "Company Documents", cleanName);
            if (!Directory.Exists(catDir))
            {
                Directory.CreateDirectory(catDir);
            }
        }

        // Save selected industry into AppSettings
        _fileRepo.SetAppSetting("SelectedIndustry", req.Industry);

        Audit.Log(user.Id, user.Username, AuditAction.FolderCreate, "Workspace", 0, req.Industry,
            $"Generated {created.Count} workspace folders for industry '{req.Industry}'", client.IpAddress, client.DeviceName);

        // Broadcast notification so all client machines auto-refresh their workspaces
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "WorkspaceRefresh",
            Title = "📁 Workspaces Updated",
            Message = $"Admin updated workspace folders for industry: {req.Industry}"
        }));

        return Packet.Create(MessageType.GENERATE_INDUSTRY_WORKSPACES_RESPONSE, new GenerateIndustryWorkspacesResponse
        {
            Success = true,
            Industry = req.Industry,
            CreatedCount = created.Count,
            CreatedFolders = created,
            Message = $"Successfully created {created.Count} workspace folders for {req.Industry}."
        });
    }

    private Packet HandleUserActivityReport(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var currentUser))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var allUsers = _userRepo.GetAll(includeInactive: true);
        var logs = Audit.Query(null, null, null, null, null, 1, 5000);

        var list = new List<UserActivitySummaryDto>();
        foreach (var u in allUsers)
        {
            var userLogs = logs.Where(l => l.UserId == u.Id).ToList();
            int logins = userLogs.Count(l => l.Action == AuditAction.Login);
            int uploaded = userLogs.Count(l => l.Action == AuditAction.FileUpload);
            int modified = userLogs.Count(l => l.Action == AuditAction.FileEdit);

            DateTime lastPwdChange = u.PasswordChangedAt ?? u.CreatedAt;
            bool isExpired = (DateTime.UtcNow - lastPwdChange).TotalDays >= 90;

            list.Add(new UserActivitySummaryDto
            {
                UserId = u.Id,
                Username = u.Username,
                FullName = u.FullName,
                Department = u.Department,
                Role = u.Role,
                TotalLogins = logins > 0 ? logins : (u.LastLoginAt.HasValue ? 1 : 0),
                LastLoginAt = u.LastLoginAt,
                DocumentsUploaded = uploaded,
                DocumentsModified = modified,
                IsActive = u.IsActive,
                IsPasswordExpired = isExpired
            });
        }

        return Packet.Create(MessageType.USER_ACTIVITY_REPORT, new UserActivityReportResponse { Users = list });
    }

    private Packet HandleChangePassword(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<ChangePasswordRequest>();
        if (string.IsNullOrWhiteSpace(req.NewPassword) || req.NewPassword.Length < 6)
            return Packet.Create(MessageType.PASSWORD_CHANGE, new ChangePasswordResponse { Success = false, ErrorMessage = "Password must be at least 6 characters long." });

        if (!PasswordHasher.VerifyPassword(req.OldPassword, user.PasswordHash))
            return Packet.Create(MessageType.PASSWORD_CHANGE, new ChangePasswordResponse { Success = false, ErrorMessage = "Current password is incorrect." });

        string newHash = PasswordHasher.HashPassword(req.NewPassword);
        _userRepo.UpdatePassword(user.Id, newHash);

        Audit.Log(user.Id, user.Username, AuditAction.UserEdit, "User", user.Id, user.Username, "Changed account password (90-day expiry policy / user change)", client.IpAddress, client.DeviceName);

        return Packet.Create(MessageType.PASSWORD_CHANGE, new ChangePasswordResponse { Success = true });
    }

    private Packet HandleFileDuplicate(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileDuplicateRequest>();
        var original = _fileRepo.GetById(req.FileId);
        if (original == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        if (!Permissions.HasPermission(user.Id, original.FolderId, PermissionFlags.Read))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Read permission denied." });

        if (!Permissions.HasPermission(user.Id, original.FolderId, PermissionFlags.Write))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission denied." });

        var dupFolder = _folderRepo.GetById(original.FolderId);
        string relFolder = (dupFolder?.FullPath ?? "/Company Documents").TrimStart('/');
        string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
        string originalPhysical = Path.Combine(physicalDir, original.FileName);

        // Compute unique name if copy already exists
        string ext = Path.GetExtension(original.FileName);
        string nameWithoutExt = Path.GetFileNameWithoutExtension(original.FileName);
        string candidateName = string.IsNullOrWhiteSpace(req.NewFileName) ? $"Copy of {original.FileName}" : req.NewFileName.Trim();
        int counter = 2;
        var existingFilesInFolder = _fileRepo.GetByFolderId(original.FolderId);
        while (existingFilesInFolder.Any(f => string.Equals(f.FileName, candidateName, StringComparison.OrdinalIgnoreCase)))
        {
            candidateName = $"Copy ({counter++}) of {nameWithoutExt}{ext}";
        }
        string newName = candidateName;

        // Retrieve bytes: from physical disk first, fallback to FileStorage
        byte[]? fileBytes = null;
        if (File.Exists(originalPhysical))
        {
            try { fileBytes = File.ReadAllBytes(originalPhysical); } catch { }
        }

        if (fileBytes == null || fileBytes.Length == 0)
        {
            var latest = _fileRepo.GetLatestVersion(original.Id);
            if (latest != null && !string.IsNullOrEmpty(latest.StoragePath))
            {
                try { fileBytes = FileStorage.RetrieveFileAsync(latest.StoragePath).GetAwaiter().GetResult(); } catch { }
            }
        }

        fileBytes ??= Array.Empty<byte>();

        var newFile = new FileEntry
        {
            FolderId = original.FolderId,
            FileName = newName,
            FileHash = original.FileHash,
            FileSize = fileBytes.Length > 0 ? fileBytes.Length : original.FileSize,
            MimeType = original.MimeType,
            CurrentVersion = 1,
            UploadedByUserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow,
            Category = original.Category
        };
        int newId = _fileRepo.Create(newFile);

        // Write physical file on server disk so Reconciler won't delete it
        try
        {
            Directory.CreateDirectory(physicalDir);
            string newPhysical = Path.Combine(physicalDir, newName);
            File.WriteAllBytes(newPhysical, fileBytes);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to mirror duplicate file '{FileName}' to physical disk", newName);
        }

        // Store into vault storage
        try
        {
            string storagePath = FileStorage.StoreFileAsync(fileBytes, newId, 1).GetAwaiter().GetResult();
            _fileRepo.CreateVersion(new FileVersion
            {
                FileId = newId,
                VersionNumber = 1,
                StoragePath = storagePath,
                FileHash = original.FileHash,
                FileSize = fileBytes.Length,
                UploadedByUserId = user.Id,
                CreatedAt = DateTime.UtcNow,
                ChangeNote = $"Duplicated from {original.FileName}"
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to store duplicate file '{FileName}' in vault", newName);
        }

        string dupPath = (dupFolder?.FullPath ?? "") + "/" + newName;
        Audit.Log(user.Id, user.Username, AuditAction.FileUpload, "File", newId, newName, $"Duplicated from {original.FileName}", client.IpAddress, client.DeviceName, resourcePath: dupPath);
        _fileRepo.RecordUserRecentFile(user.Id, newId);

        // Broadcast to other clients so everyone sees the duplicated file
        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "File Duplicated",
            Message = $"{user.FullName} duplicated '{original.FileName}' as '{newName}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = dupFolder?.FullPath ?? "/Company Documents" }));
    }

    private async Task<Packet> HandleFileRenameAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileRenameRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        if (string.IsNullOrWhiteSpace(req.NewFileName))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "File name cannot be empty." });

        string newName = req.NewFileName.Trim();
        string oldName = file.FileName;

        var folder = _folderRepo.GetById(file.FolderId);
        if (string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase))
            return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = folder?.FullPath ?? "/Company Documents" }));

        // Check permissions
        bool isAdminUser = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var fPerms = Permissions.GetEffectivePermissions(user.Id, file.FolderId);
        if (!isAdminUser && (fPerms & PermissionFlags.Write) == 0 && file.UploadedByUserId != user.Id)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission required to rename files." });

        string relFolder = (folder?.FullPath ?? "/Company Documents").TrimStart('/');
        string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
        string oldPhysical = Path.Combine(physicalDir, oldName);
        string newPhysical = Path.Combine(physicalDir, newName);

        // Check if destination file already exists
        if (_fileRepo.GetByFolderId(file.FolderId).Any(f => f.Id != file.Id && string.Equals(f.FileName, newName, StringComparison.OrdinalIgnoreCase)))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 409, Message = $"A file named '{newName}' already exists in this folder." });

        try
        {
            if (File.Exists(oldPhysical))
            {
                File.Move(oldPhysical, newPhysical, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not rename physical file from '{Old}' to '{New}'", oldName, newName);
        }

        file.FileName = newName;
        file.ModifiedAt = DateTime.UtcNow;
        _fileRepo.Update(file);

        string newPath = (folder?.FullPath ?? "") + "/" + newName;
        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", file.Id, newName, $"Renamed file from '{oldName}' to '{newName}'", client.IpAddress, client.DeviceName, resourcePath: newPath);

        // Broadcast to other clients
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "File Renamed",
            Message = $"{user.FullName} renamed '{oldName}' to '{newName}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = folder?.FullPath ?? "/Company Documents" }));
    }

    private async Task<Packet> HandleFileMoveAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileMoveRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        var destFolder = _folderRepo.GetById(req.DestinationFolderId);
        if (destFolder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Destination folder not found." });

        if (destFolder.FullPath.Equals("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase) ||
            destFolder.FullPath.StartsWith("/Company Documents/Shared with Me/", StringComparison.OrdinalIgnoreCase))
        {
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Cannot move documents into 'Shared with Me'. Please use the Share button instead." });
        }

        if (file.FolderId == destFolder.Id)
            return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = destFolder.FullPath }));

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var destPerms = Permissions.GetEffectivePermissions(user.Id, destFolder.Id);
        if (!isAdmin && (destPerms & PermissionFlags.Write) == 0)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission required on destination folder." });

        var srcFolder = _folderRepo.GetById(file.FolderId);
        string srcRel = (srcFolder?.FullPath ?? "/Company Documents").TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        string dstRel = destFolder.FullPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);

        string srcPhysical = Path.Combine(_config.Server.StoragePath, srcRel, file.FileName);
        string dstPhysical = Path.Combine(_config.Server.StoragePath, dstRel, file.FileName);

        // Check collision in destination folder
        string candidateName = file.FileName;
        int counter = 2;
        string nameWithoutExt = Path.GetFileNameWithoutExtension(file.FileName);
        string ext = Path.GetExtension(file.FileName);

        while (_fileRepo.GetByFolderId(destFolder.Id).Any(f => f.Id != file.Id && string.Equals(f.FileName, candidateName, StringComparison.OrdinalIgnoreCase)))
        {
            candidateName = $"{nameWithoutExt} ({counter++}){ext}";
        }
        dstPhysical = Path.Combine(_config.Server.StoragePath, dstRel, candidateName);

        try
        {
            string? dstDir = Path.GetDirectoryName(dstPhysical);
            if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);

            if (File.Exists(srcPhysical))
            {
                File.Move(srcPhysical, dstPhysical, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not move physical file '{FileName}' from '{Src}' to '{Dst}'", file.FileName, srcPhysical, dstPhysical);
        }

        if (candidateName != file.FileName)
        {
            file.FileName = candidateName;
            _fileRepo.Update(file);
        }

        _fileRepo.MoveFile(file.Id, destFolder.Id);

        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", file.Id, file.FileName,
            $"Moved file '{file.FileName}' from '{srcFolder?.Name ?? "Folder"}' to '{destFolder.Name}'", client.IpAddress, client.DeviceName, resourcePath: $"{destFolder.FullPath}/{file.FileName}");

        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "📂 File Moved",
            Message = $"{user.FullName} moved '{file.FileName}' to '{destFolder.Name}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = srcFolder?.FullPath ?? "/Company Documents" }));
    }

    private Packet HandleGetAppSettings(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out _))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        lock (_appSettingsLock)
        {
            if (_cachedAppSettings != null)
                return Packet.Create(MessageType.APP_SETTINGS_GET, _cachedAppSettings);
        }

        var resp = new AppSettingsResponse
        {
            AppName = _fileRepo.GetAppSetting("AppName", "DocShare"),
            Tagline = _fileRepo.GetAppSetting("Tagline", "Secure Document Management System"),
            LogoBase64 = _fileRepo.GetAppSetting("LogoBase64", ""),
            AboutUs = _fileRepo.GetAppSetting("AboutUs", ""),
            TermsAndConditions = _fileRepo.GetAppSetting("TermsAndConditions", ""),
            MaxFileVersions = int.TryParse(_fileRepo.GetAppSetting("MaxFileVersions", "10"), out int mv) ? mv : 10,
            BackupRetentionDays = int.TryParse(_fileRepo.GetAppSetting("BackupRetentionDays", "365"), out int brd) ? brd : 365,
            CustomTags = _fileRepo.GetAppSetting("CustomTags", "#Urgent, #UnderReview, #Approved, #AuditReady, #Confidential, #SOP, #Draft, #Invoice, #Tax, #Contract, #NDA, #QC-Passed, #Release, #HR")
        };

        lock (_appSettingsLock)
        {
            _cachedAppSettings = resp;
        }

        return Packet.Create(MessageType.APP_SETTINGS_GET, resp);
    }

    private async Task<Packet> HandleSetAppSettingsAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin privileges required." });

        var req = packet.GetPayload<AppSettingsSetRequest>();
        _fileRepo.SetAppSetting("AppName", req.AppName);
        _fileRepo.SetAppSetting("Tagline", req.Tagline);
        _fileRepo.SetAppSetting("LogoBase64", req.LogoBase64);
        _fileRepo.SetAppSetting("AboutUs", req.AboutUs);
        _fileRepo.SetAppSetting("TermsAndConditions", req.TermsAndConditions);
        _fileRepo.SetAppSetting("MaxFileVersions", req.MaxFileVersions > 0 ? req.MaxFileVersions.ToString() : "10");
        _fileRepo.SetAppSetting("BackupRetentionDays", req.BackupRetentionDays > 0 ? req.BackupRetentionDays.ToString() : "365");
        _fileRepo.SetAppSetting("CustomTags", req.CustomTags ?? "");

        _config.Server.MaxVersionsPerFile = req.MaxFileVersions > 0 ? req.MaxFileVersions : 10;
        _config.Server.BackupRetentionDays = req.BackupRetentionDays > 0 ? req.BackupRetentionDays : 365;

        // Immediately prune all existing files down to the newly configured max version limit
        if (req.MaxFileVersions > 0)
        {
            try
            {
                var allFileIds = _fileRepo.GetAllFileIds();
                foreach (var fid in allFileIds)
                {
                    PruneFileVersions(fid, req.MaxFileVersions);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to bulk prune files after settings update");
            }
        }

        lock (_appSettingsLock)
        {
            _cachedAppSettings = null;
        }

        Audit.Log(user.Id, user.Username, AuditAction.UserEdit, "Settings", 0, "AppSettings",
            $"Updated application settings (MaxVersions={req.MaxFileVersions}, BackupDays={req.BackupRetentionDays})", client.IpAddress, client.DeviceName);

        // Broadcast to all clients so everybody refreshes logo and branding instantly!
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "AppSettingsChanged",
            Title = "🏢 Branding Updated",
            Message = "Company branding and settings updated."
        }));

        return HandleGetAppSettings(client);
    }

    private Packet HandleFileSearch(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileSearchRequest>();
        if (string.IsNullOrWhiteSpace(req.Query))
        {
            return Packet.Create(MessageType.FILE_SEARCH_RESPONSE, new FileSearchResponse { Query = "" });
        }

        _userRepo.AddSearchHistory(user.Id, req.Query.Trim());

        int? rootFolderId = req.BaseFolderId;
        if (!rootFolderId.HasValue && !string.IsNullOrWhiteSpace(req.BasePath))
        {
            var bFolder = _folderRepo.GetByPath(req.BasePath);
            rootFolderId = bFolder?.Id;
        }

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var (rawFiles, rawFolders) = _fileRepo.SearchRecursive(req.Query.Trim(), rootFolderId);
        var searchRestoredIds = _fileRepo.GetRestoredFileIds(rawFiles.Select(x => x.File.Id));
        var editorNames = _fileRepo.GetLastEditorNames(rawFiles.Select(x => x.File.Id));

        var matchingFiles = new List<FileInfo>();
        foreach (var (f, folderPath) in rawFiles)
        {
            bool canRead = isAdmin
                || _fileRepo.IsFileSharedWith(f.Id, user.Id)
                || (Permissions.GetEffectivePermissions(user.Id, f.FolderId) & PermissionFlags.Read) != 0;

            if (!canRead) continue;

            string? lockedByUser = null;
            if (f.IsLocked && f.LockedByUserId.HasValue)
                lockedByUser = _userRepo.GetById(f.LockedByUserId.Value)?.FullName;

            var uploader = _userRepo.GetById(f.UploadedByUserId)?.FullName ?? "System";

            matchingFiles.Add(new FileInfo
            {
                Id = f.Id,
                FileName = f.FileName,
                FileSize = f.FileSize,
                CurrentVersion = f.CurrentVersion,
                IsRestored = (f.ComplianceTags != null && f.ComplianceTags.Contains("RESTORED", StringComparison.OrdinalIgnoreCase)) || searchRestoredIds.Contains(f.Id),
                MimeType = f.MimeType,
                Category = f.Category,
                IsLocked = f.IsLocked,
                LockedByUsername = lockedByUser,
                ModifiedAt = f.ModifiedAt,
                UploadedBy = uploader,
                LastModifiedBy = editorNames.TryGetValue(f.Id, out var en) && !string.IsNullOrWhiteSpace(en) ? en : uploader,
                ExpiryDate = f.ExpiryDate,
                ReviewDate = f.ReviewDate,
                IsFavorite = _fileRepo.IsFileFavoritedByUser(f.Id, user.Id),
                Notes = f.Notes,
                IsDeleted = f.IsDeleted,
                DeletedAt = f.DeletedAt,
                FolderPath = folderPath,
                Tags = f.ComplianceTags
            });
        }

        var matchingFolders = new List<FolderInfo>();
        foreach (var f in rawFolders)
        {
            bool canRead = isAdmin || (Permissions.GetEffectivePermissions(user.Id, f.Id) & PermissionFlags.Read) != 0;
            if (!canRead) continue;

            matchingFolders.Add(new FolderInfo
            {
                Id = f.Id,
                Name = f.Name,
                FullPath = f.FullPath,
                IsSystem = f.IsSystem,
                IsLocked = false,
                CanWrite = isAdmin || (Permissions.GetEffectivePermissions(user.Id, f.Id) & PermissionFlags.Write) != 0,
                CanDelete = isAdmin || (Permissions.GetEffectivePermissions(user.Id, f.Id) & PermissionFlags.Delete) != 0
            });
        }

        return Packet.Create(MessageType.FILE_SEARCH_RESPONSE, new FileSearchResponse
        {
            Query = req.Query,
            Files = matchingFiles,
            Folders = matchingFolders
        });
    }

    private Packet HandleGetSearchHistory(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        return Packet.Create(MessageType.SEARCH_HISTORY_RESPONSE, new SearchHistoryResponse
        {
            Queries = _userRepo.GetSearchHistory(user.Id)
        });
    }

    private Packet HandleClearSearchHistory(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        _userRepo.ClearSearchHistory(user.Id);
        return Packet.Create(MessageType.SEARCH_HISTORY_RESPONSE, new SearchHistoryResponse { Queries = [] });
    }

    private Packet HandleCheckDuplicate(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out _))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<CheckDuplicateRequest>();
        var (inSame, elsewhere, elsewherePath) = _fileRepo.FindDuplicateByHash(req.FileHash, req.FolderId);
        return Packet.Create(MessageType.FILE_CHECK_DUPLICATE_RESPONSE, new CheckDuplicateResponse
        {
            ExistsInFolder = inSame != null,
            ExistingFileId = inSame?.Id ?? elsewhere?.Id ?? 0,
            ExistingFileName = inSame?.FileName ?? elsewhere?.FileName ?? string.Empty,
            ExistingVersion = inSame?.CurrentVersion ?? elsewhere?.CurrentVersion ?? 0,
            ExistsElsewhere = elsewhere != null,
            ElsewherePath = elsewherePath
        });
    }

    private Packet HandleGetUserReminders(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var reminders = _userRepo.GetPersonalReminders(user.Id);
        return Packet.Create(MessageType.USER_REMINDERS_RESPONSE, new PersonalRemindersResponse
        {
            Reminders = reminders
        });
    }

    private Packet HandleSyncUserReminders(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<PersonalRemindersSyncRequest>();
        _userRepo.SavePersonalReminders(user.Id, req.Reminders ?? new List<PersonalReminderDto>());
        var saved = _userRepo.GetPersonalReminders(user.Id);
        return Packet.Create(MessageType.USER_REMINDERS_RESPONSE, new PersonalRemindersResponse
        {
            Reminders = saved
        });
    }

    private Packet HandleGetDocReminders(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var files = _fileRepo.GetFilesWithDates();
        var pathCache = new Dictionary<int, string>();
        var list = new List<DocReminderDto>();

        foreach (var f in files)
        {
            bool canRead = isAdmin
                || _fileRepo.IsFileSharedWith(f.Id, user.Id)
                || (Permissions.GetEffectivePermissions(user.Id, f.FolderId) & PermissionFlags.Read) != 0;
            if (!canRead) continue;

            if (!pathCache.TryGetValue(f.FolderId, out var folderPath))
            {
                folderPath = _folderRepo.GetById(f.FolderId)?.FullPath ?? string.Empty;
                pathCache[f.FolderId] = folderPath;
            }

            list.Add(new DocReminderDto
            {
                FileId = f.Id,
                FileName = f.FileName,
                FolderPath = folderPath,
                ExpiryDate = f.ExpiryDate,
                ReviewDate = f.ReviewDate
            });
        }

        return Packet.Create(MessageType.DOC_REMINDERS_RESPONSE, new DocRemindersResponse
        {
            Reminders = list
        });
    }

    private bool TrackAndCheckBulkAnomaly(User user, string actionType, System.Collections.Concurrent.ConcurrentDictionary<int, Queue<DateTime>> store, string ip)
    {
        if (user.Role == UserRole.SuperAdmin) return true;

        var queue = store.GetOrAdd(user.Id, _ => new Queue<DateTime>());
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-2);
        int count;
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < cutoff)
                queue.Dequeue();
            queue.Enqueue(now);
            count = queue.Count;
        }

        if (count < 50) return true;

        _userRepo.LockUserImmediately(user.Id, 30);
        Audit.Log(user.Id, user.Username, AuditAction.LoginFailed, "User", user.Id, user.Username,
            $"SECURITY ANOMALY: {count} rapid {actionType}s in 2 minutes. Account auto-locked for 30 minutes.", ip);
        SecurityAlertRaised?.Invoke(
            $"🚨 SECURITY ANOMALY ALERT\n\nUser '{user.FullName}' ({user.Username}) attempted {count} rapid file {actionType}s within 2 minutes from {ip}.\n\nThe account has been AUTO-LOCKED for 30 minutes.");
        return false;
    }

    private Packet HandleExportIndex(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<ExportIndexRequest>();
        int? rootFolderId = req.FolderId;
        if (!rootFolderId.HasValue && !string.IsNullOrWhiteSpace(req.FolderPath))
            rootFolderId = _folderRepo.GetByPath(req.FolderPath)?.Id;

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin);
        var (rawFiles, _) = _fileRepo.SearchRecursive("", rootFolderId);
        var editorNames = _fileRepo.GetLastEditorNames(rawFiles.Select(x => x.File.Id));

        var rows = new List<ExportIndexRowDto>();
        foreach (var (f, folderPath) in rawFiles)
        {
            bool canRead = isAdmin
                || _fileRepo.IsFileSharedWith(f.Id, user.Id)
                || (Permissions.GetEffectivePermissions(user.Id, f.FolderId) & PermissionFlags.Read) != 0;
            if (!canRead) continue;

            var uploader = _userRepo.GetById(f.UploadedByUserId)?.FullName ?? "System";

            rows.Add(new ExportIndexRowDto
            {
                FolderPath = folderPath,
                FileName = f.FileName,
                Version = f.CurrentVersion,
                FileSize = f.FileSize,
                UploadedBy = uploader,
                LastModifiedBy = editorNames.TryGetValue(f.Id, out var en) && !string.IsNullOrWhiteSpace(en) ? en : uploader,
                ModifiedAt = f.ModifiedAt,
                ReviewDate = f.ReviewDate,
                ExpiryDate = f.ExpiryDate,
                Tags = f.ComplianceTags ?? string.Empty,
                Notes = f.Notes ?? string.Empty,
                IsSigned = !string.IsNullOrWhiteSpace(f.ComplianceTags) && f.ComplianceTags.Contains("SIGNED", StringComparison.OrdinalIgnoreCase)
            });
        }

        return Packet.Create(MessageType.EXPORT_INDEX_RESPONSE, new ExportIndexResponse { Rows = rows });
    }

    private Packet HandleGetTeamReminders(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager);
        var list = _userRepo.GetTeamRemindersForUser(user.Id, user.Department ?? string.Empty, isAdmin);
        return Packet.Create(MessageType.TEAM_REMINDERS_RESPONSE, new TeamRemindersResponse { Reminders = list });
    }

    private Packet HandleAssignTeamReminder(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });
        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Only Managers or Admins can assign team reminders." });

        var req = packet.GetPayload<TeamReminderAssignRequest>();
        _userRepo.AddTeamReminder(new TeamTaskReminderDto
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            AssignedByUserId = user.Id,
            AssignedByName = user.FullName,
            TargetUserId = req.TargetUserId,
            TargetDepartment = string.IsNullOrWhiteSpace(req.TargetDepartment) ? "All" : req.TargetDepartment.Trim(),
            Message = req.Message.Trim(),
            Frequency = string.IsNullOrWhiteSpace(req.Frequency) ? "Daily" : req.Frequency,
            NextDueAt = req.NextDueAt,
            IsEnabled = true,
            CreatedAt = DateTime.Now
        });

        var list = _userRepo.GetTeamRemindersForUser(user.Id, user.Department ?? string.Empty, true);
        return Packet.Create(MessageType.TEAM_REMINDERS_RESPONSE, new TeamRemindersResponse { Reminders = list });
    }

    private Packet HandleDeleteTeamReminder(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<TeamReminderDeleteRequest>();
        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager);
        _userRepo.DeleteTeamReminder(req.Id, user.Id, isAdmin);
        var list = _userRepo.GetTeamRemindersForUser(user.Id, user.Department ?? string.Empty, isAdmin);
        return Packet.Create(MessageType.TEAM_REMINDERS_RESPONSE, new TeamRemindersResponse { Reminders = list });
    }

    private Packet HandleAssignSopAck(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });
        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Only Admins/QA Managers can assign SOP read-acknowledgements." });

        var req = packet.GetPayload<SopAssignRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Document not found." });

        var targetIds = req.TargetUserIds?.Where(id => id > 0).ToList() ?? new List<int>();
        if (targetIds.Count == 0)
        {
            var activeUsers = _userRepo.GetAll().Where(u => u.IsActive && u.IsApproved).ToList();
            string deptFilter = (req.TargetDepartment ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(deptFilter) ||
                deptFilter.Equals("All", StringComparison.OrdinalIgnoreCase) ||
                deptFilter.Equals("All Departments", StringComparison.OrdinalIgnoreCase))
            {
                targetIds = activeUsers.Select(u => u.Id).ToList();
            }
            else
            {
                var grp = _groupRepo.GetAll().FirstOrDefault(g => string.Equals(g.Name, deptFilter, StringComparison.OrdinalIgnoreCase));
                var groupMemberIds = grp != null ? _groupRepo.GetMembers(grp.Id).ToHashSet() : new HashSet<int>();
                targetIds = activeUsers
                    .Where(u => groupMemberIds.Contains(u.Id) || string.Equals(u.Department?.Trim(), deptFilter, StringComparison.OrdinalIgnoreCase))
                    .Select(u => u.Id)
                    .ToList();
            }
        }

        _userRepo.AssignSopAcknowledgements(file.Id, file.CurrentVersion, user.Id, targetIds);
        foreach (int uid in targetIds)
        {
            string sopTitle = "🎓 New SOP Read-Acknowledgement";
            string sopMsg = $"{user.FullName} assigned '{file.FileName}' (v{file.CurrentVersion}) for your Read-Acknowledgement.";
            bool online = TcpServer.GetConnectedClients().Any(c => c.UserId == uid);
            if (!online)
                _userRepo.AddUserNotification(uid, "SopAssigned", sopTitle, sopMsg, file.Id, null);
            else
                _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "SopAssigned",
                    Title = sopTitle,
                    Message = sopMsg,
                    TargetUserId = uid
                }), c => c.UserId == uid);
        }

        Audit.Log(user.Id, user.Username, AuditAction.FileShare, "File", file.Id, file.FileName,
            $"Assigned SOP Read-Acknowledgement for '{file.FileName}' v{file.CurrentVersion} to {targetIds.Count} user(s) [{req.TargetDepartment}].", client.IpAddress);

        var items = _userRepo.GetSopAcknowledgementSummaries(user.Id, true);
        return Packet.Create(MessageType.SOP_STATUS_RESPONSE, new SopStatusResponse { Items = items });
    }

    private Packet HandleSignSopAck(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<SopSignRequest>();
        if (_userRepo.SignSopAcknowledgement(req.FileId, req.FileVersion, user.Id))
        {
            Audit.Log(user.Id, user.Username, AuditAction.FileUpload, "File", req.FileId, $"v{req.FileVersion}",
                $"SOP Read-Acknowledgement signed ('I Acknowledge / Read') for v{req.FileVersion}.", client.IpAddress);
        }

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager);
        var items = _userRepo.GetSopAcknowledgementSummaries(user.Id, isAdmin);
        return Packet.Create(MessageType.SOP_STATUS_RESPONSE, new SopStatusResponse { Items = items });
    }

    private Packet HandleGetSopStatus(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        bool isAdmin = user.Role is (UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager);
        var items = _userRepo.GetSopAcknowledgementSummaries(user.Id, isAdmin);
        return Packet.Create(MessageType.SOP_STATUS_RESPONSE, new SopStatusResponse { Items = items });
    }

    private Packet HandleGetUserNotifications(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var list = _userRepo.PopUndeliveredNotifications(user.Id);
        return Packet.Create(MessageType.USER_NOTIFICATIONS_RESPONSE, new UserNotificationsResponse
        {
            Notifications = list
        });
    }

    private Packet HandleSetFileTags(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileSetTagsRequest>();
        _fileRepo.SetTags(req.FileId, req.Tags ?? "");
        var f = _fileRepo.GetById(req.FileId);
        Audit.Log(user.Id, user.Username, AuditAction.FileEdit, "File", req.FileId, f?.FileName,
            $"Tags updated: {req.Tags}", client.IpAddress, client.DeviceName);
        return Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "Success", Title = "Tags Updated", Message = "Document tags saved." });
    }

    private async Task<Packet> HandleFileCreateNewAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<CreateNewFileRequest>();
        var folder = _folderRepo.GetById(req.FolderId);
        if (folder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Target folder not found." });

        if (!Permissions.HasPermission(user.Id, folder.Id, PermissionFlags.Write))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Write permission denied." });

        string docTitle = Path.GetFileNameWithoutExtension(req.FileName);
        byte[] content = TemplateGenerator.CreateDocument(req.FileType, docTitle);
        string hash = FileHashService.ComputeHash(content);

        var newFile = new FileEntry
        {
            FolderId = folder.Id,
            FileName = req.FileName,
            FileHash = hash,
            FileSize = content.Length,
            MimeType = GetMimeType(req.FileName),
            CurrentVersion = 1,
            UploadedByUserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ModifiedAt = DateTime.UtcNow,
            Category = DocumentCategory.General
        };
        int fileId = _fileRepo.Create(newFile);
        string storagePath = await FileStorage.StoreFileAsync(content, fileId, 1);

        // Mirror physical template file into department/workspace folder on server disk
        try
        {
            string relFolder = (folder?.FullPath ?? "/Company Documents").TrimStart('/');
            string physicalDir = Path.Combine(_config.Server.StoragePath, relFolder.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(physicalDir);
            string physicalFile = Path.Combine(physicalDir, req.FileName);
            await File.WriteAllBytesAsync(physicalFile, content);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to mirror new template file {FileName} to physical folder", req.FileName);
        }

        _fileRepo.CreateVersion(new FileVersion
        {
            FileId = fileId,
            VersionNumber = 1,
            StoragePath = storagePath,
            FileHash = hash,
            FileSize = content.Length,
            UploadedByUserId = user.Id,
            CreatedAt = DateTime.UtcNow,
            ChangeNote = "Created new document"
        });

        string newDocPath = folder.FullPath + "/" + req.FileName;
        Audit.Log(user.Id, user.Username, AuditAction.FileUpload, "File", fileId, req.FileName, $"Created new {req.FileType} template", client.IpAddress, client.DeviceName, resourcePath: newDocPath);
        _fileRepo.RecordUserRecentFile(user.Id, fileId);

        // Broadcast to all clients so newly created file appears immediately
        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FileUpdate",
            Title = "New Document",
            Message = $"{user.FullName} created '{req.FileName}'"
        }), c => c.Id != client.Id);

        return HandleListDirectory(client, Packet.Create(MessageType.LIST_DIR, new DirectoryListRequest { Path = folder.FullPath }));
    }

    private Packet HandleGetPermissions(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out _))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<PermissionRequest>();
        var folder = _folderRepo.GetById(req.FolderId);
        if (folder == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "Folder not found." });

        var allUsers = _userRepo.GetAll(includeInactive: false);
        var resp = new FolderPermissionsResponse
        {
            FolderId = folder.Id,
            FolderName = folder.Name,
            FullPath = folder.FullPath,
            UserPermissions = allUsers.Select(u =>
            {
                var flags = Permissions.GetEffectivePermissions(u.Id, folder.Id);
                return new FolderUserPermissionDto
                {
                    UserId = u.Id,
                    Username = u.Username,
                    FullName = u.FullName,
                    Department = u.Department,
                    Role = u.Role,
                    CanRead = (flags & PermissionFlags.Read) != 0,
                    CanWrite = (flags & PermissionFlags.Write) != 0,
                    CanDelete = (flags & PermissionFlags.Delete) != 0,
                    CanShare = (flags & PermissionFlags.Share) != 0
                };
            }).ToList()
        };

        return Packet.Create(MessageType.PERM_LIST, resp);
    }

    private async Task<Packet> HandleSetPermissionsAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin privileges required." });

        var req = packet.GetPayload<PermissionRequest>();
        var folder = _folderRepo.GetById(req.FolderId);
        string folderName = folder?.Name ?? $"Folder {req.FolderId}";

        Permissions.SetPermission(req.FolderId, req.UserId, req.GroupId, req.Flags, user.Id);
        Audit.Log(user.Id, user.Username, AuditAction.PermissionChange, "Folder", req.FolderId, folderName, $"Updated permissions for User {req.UserId}/Group {req.GroupId}: {req.Flags}", client.IpAddress, client.DeviceName, resourcePath: folder?.FullPath);

        // Broadcast to all clients so folder lock/unlock indicators refresh immediately
        await TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "Permissions Updated",
            Message = $"Access permissions updated for '{folderName}'"
        }));

        return Packet.Create(MessageType.NOTIFY, new NotificationMessage { Type = "Success", Title = "Permissions Saved", Message = "Permissions updated successfully." });
    }

    private Packet HandleSetPermissions(ClientConnection client, Packet packet)
    {
        return HandleSetPermissionsAsync(client, packet).GetAwaiter().GetResult();
    }

    private Packet HandleUserList(ClientConnection client)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var users = _userRepo.GetAll(includeInactive: true);
        var dtos = users.Select(u => new UserDto
        {
            Id = u.Id,
            Username = u.Username,
            FullName = u.FullName,
            Email = u.Email,
            Role = u.Role,
            Department = u.Department,
            IsActive = u.IsActive,
            IsApproved = u.IsApproved,
            Is2FAEnabled = u.Is2FAEnabled,
            CreatedAt = u.CreatedAt,
            LastLoginAt = u.LastLoginAt,
            IsLockedOut = u.IsLockedOut
        }).ToList();

        return Packet.Create(MessageType.USER_LIST, new UserListResponse { Users = dtos });
    }

    private Packet HandleUserCreate(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var adminUser))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (adminUser.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin rights required." });

        var req = packet.GetPayload<UserCreateRequest>();
        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Username and password required." });

        string username = req.Username.Trim();
        var existing = _userRepo.GetByUsername(username);
        if (existing != null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 409, Message = $"Username '{username}' already exists." });

        var newUser = new User
        {
            Username = username,
            PasswordHash = PasswordHasher.HashPassword(req.Password),
            FullName = string.IsNullOrWhiteSpace(req.FullName) ? username : req.FullName.Trim(),
            Email = req.Email?.Trim() ?? string.Empty,
            Role = req.Role,
            Department = string.IsNullOrWhiteSpace(req.Department) ? "Quality Control (QC)" : req.Department.Trim(),
            IsActive = true,
            IsApproved = true, // Directly approved by administrator
            FailedLoginAttempts = 0,
            IsLockedOut = false,
            LockedOutUntil = null,
            CreatedAt = DateTime.UtcNow
        };

        int id = _userRepo.Create(newUser);
        newUser.Id = id;
        Audit.Log(adminUser.Id, adminUser.Username, AuditAction.UserCreate, "User", id, newUser.Username, $"Administrator created employee '{newUser.FullName}' with role {newUser.Role} in {newUser.Department}", client.IpAddress, client.DeviceName);

        // Pre-create department folder, personal workspace, and shared folders
        try
        {
            CreateUserWorkspaceFolder(newUser, adminUser.Id);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not pre-create workspace folder during user creation for {User}", username);
        }

        // Broadcast to all clients so directory list auto-updates
        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "New Employee Created",
            Message = $"{adminUser.FullName} created employee '{newUser.FullName}' ({newUser.Username})"
        }));

        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "UserApproved",
            Title = "User Created",
            Message = $"Employee account '{newUser.Username}' was created."
        }));

        return HandleUserList(client);
    }

    private Packet HandleUserSignUp(ClientConnection client, Packet packet)
    {
        try
        {
            var req = packet.GetPayload<UserSignUpRequest>();
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Username and password required." });

            string username = req.Username.Trim();
            var existing = _userRepo.GetByUsername(username);
            if (existing != null)
            {
                if (!existing.IsApproved)
                {
                    return Packet.Create(MessageType.ERROR, new ErrorResponse
                    {
                        Code = 409,
                        Message = $"An account request for '{username}' has already been submitted and is pending administrator approval."
                    });
                }
                return Packet.Create(MessageType.ERROR, new ErrorResponse
                {
                    Code = 409,
                    Message = $"Username '{username}' is already registered. If you forgot your password, please contact the administrator."
                });
            }

            var newUser = new User
            {
                Username = username,
                PasswordHash = PasswordHasher.HashPassword(req.Password),
                FullName = string.IsNullOrWhiteSpace(req.FullName) ? username : req.FullName.Trim(),
                Email = req.Email?.Trim() ?? string.Empty,
                Role = UserRole.Staff,
                Department = string.IsNullOrWhiteSpace(req.Department) ? "Quality Control (QC)" : req.Department.Trim(),
                IsActive = true,
                IsApproved = false,
                CreatedAt = DateTime.UtcNow
            };
            int id = _userRepo.Create(newUser);
            newUser.Id = id;
            Audit.Log(id, newUser.Username, AuditAction.UserCreate, "User", id, newUser.Username, $"Self-registration for {newUser.Department} pending approval", client.IpAddress, client.DeviceName);

            // Pre-create dedicated workspace folder for this user and department structure
            try
            {
                CreateUserWorkspaceFolder(newUser, 1);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not pre-create workspace folder during user signup for {User}", username);
            }

            // Broadcast alert to connected administrators so their pending approval lists update in real-time
            try
            {
                _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
                {
                    Type = "PendingUser",
                    Title = "New Registration Request",
                    Message = $"{newUser.FullName} ({newUser.Username}) requested an account for {newUser.Department}."
                }), c => c.Role is UserRole.SuperAdmin or UserRole.Admin);
            }
            catch { }

            return Packet.Create(MessageType.USER_SIGNUP_RESPONSE, new NotificationMessage
            {
                Type = "Success",
                Title = "Registration Submitted",
                Message = "Account request submitted successfully! Your account is currently pending administrator approval."
            });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to process user signup for client {ClientId}", client.Id);
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 500, Message = $"Registration error: {ex.Message}" });
        }
    }

    private async Task<Packet> HandleFileShareAsync(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<FileShareRequest>();
        var file = _fileRepo.GetById(req.FileId);
        if (file == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "File not found." });

        if (!Permissions.HasPermission(user.Id, file.FolderId, PermissionFlags.Read))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Read permission required to share this file." });

        if (req.TargetUserIds == null || req.TargetUserIds.Count == 0)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Please select at least one colleague to share with." });

        // Ensure Root /Company Documents/Shared with Me exists
        var root = _folderRepo.GetByPath("/Company Documents");
        int rootId = root?.Id ?? 1;
        var smRoot = _folderRepo.GetByPath("/Company Documents/Shared with Me");
        if (smRoot == null)
        {
            int smId = _folderRepo.Create(new Folder
            {
                ParentId = rootId,
                Name = "Shared with Me",
                FullPath = "/Company Documents/Shared with Me",
                CreatedByUserId = user.Id,
                CreatedAt = DateTime.UtcNow,
                IsSystem = false
            });
            smRoot = _folderRepo.GetById(smId);
        }

        int sharedCount = 0;
        foreach (int targetUserId in req.TargetUserIds)
        {
            var targetUser = _userRepo.GetById(targetUserId);
            if (targetUser == null || !targetUser.IsActive) continue;

            // Find or create recipient's shared folder: /Company Documents/Shared with Me/{Username}
            string targetSharedPath = $"/Company Documents/Shared with Me/{targetUser.Username}";
            // Direct pointer share reference in FileShares table (ZERO FILE DUPLICATION!)
            _fileRepo.ShareFile(file.Id, user.Id, targetUser.Id, req.ShareNote);

            // Audit log
            Audit.Log(user.Id, user.Username, AuditAction.FileShare, "File", file.Id, file.FileName,
                $"Shared document with {targetUser.FullName} (@{targetUser.Username}). Note: {req.ShareNote}",
                client.IpAddress, client.DeviceName, resourcePath: $"/Company Documents/Shared with Me/{file.FileName}");

            sharedCount++;

            string shareTitle = "\uD83D\uDCC1 New Document Shared";
            string shareMsg = $"{user.FullName} shared '{file.FileName}' with you.";
            bool targetOnline = TcpServer.GetConnectedClients().Any(c => c.UserId == targetUser.Id);
            if (!targetOnline)
            {
                _userRepo.AddUserNotification(targetUser.Id, "FileShared", shareTitle, shareMsg, file.Id, "/Company Documents/Shared with Me");
            }

            // Broadcast live notification to recipient
            _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "FileShared",
                Title = shareTitle,
                Message = shareMsg,
                SenderUserId = user.Id,
                SenderUsername = user.Username,
                TargetUserId = targetUser.Id,
                TargetUsername = targetUser.Username
            }), c => c.UserId == targetUser.Id);
        }

        // Broadcast general update so all connected file explorers auto-sync
        _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
        {
            Type = "FolderTreeChanged",
            Title = "File Shared",
            Message = $"{user.FullName} shared a document with colleagues"
        }));

        return Packet.Create(MessageType.FILE_SHARE, new FileShareResponse
        {
            Success = true,
            SharedCount = sharedCount,
            Message = $"Successfully shared '{file.FileName}' with {sharedCount} colleague(s)!"
        });
    }

    private Packet HandleUserApprove(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var adminUser))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (adminUser.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin rights required." });

        var req = packet.GetPayload<UserApprovalRequest>();
        var target = _userRepo.GetById(req.UserId);
        if (target == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "User not found." });

        if (req.Approve)
        {
            target.IsApproved = true;
            target.IsActive = true;
            target.FailedLoginAttempts = 0;
            target.IsLockedOut = false;
            target.LockedOutUntil = null;
            target.Role = req.AssignedRole;
            if (!string.IsNullOrWhiteSpace(req.AssignedDepartment))
                target.Department = req.AssignedDepartment!;
            _userRepo.Update(target);

            // Ensure user private workspace folder exists with permissions
            try
            {
                CreateUserWorkspaceFolder(target, adminUser.Id);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to create user workspace folder during approval for {User}", target.Username);
            }

            Audit.Log(adminUser.Id, adminUser.Username, AuditAction.UserCreate, "User", target.Id, target.Username, $"Approved with role {target.Role}", client.IpAddress, client.DeviceName);

            // Broadcast to all connected clients that user status has changed
            _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "UserApproved",
                Title = "User Approved",
                Message = $"User '{target.Username}' has been approved."
            }));
        }
        else
        {
            target.IsActive = false;
            _userRepo.Update(target);
            Audit.Log(adminUser.Id, adminUser.Username, AuditAction.UserCreate, "User", target.Id, target.Username, "Registration rejected", client.IpAddress, client.DeviceName);

            _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "UserApproved",
                Title = "User Rejected",
                Message = $"Registration for '{target.Username}' was rejected."
            }));
        }

        return HandleUserList(client);
    }

    private Packet HandleUserDelete(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var adminUser))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (adminUser.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin privileges required." });

        var req = packet.GetPayload<UserDeleteRequest>();
        if (req.UserId == 1)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "The primary SuperAdmin account cannot be deleted." });

        if (req.UserId == adminUser.Id)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "You cannot delete your own active account." });

        var target = _userRepo.GetById(req.UserId);
        if (target == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "User not found." });

        bool deleted = _userRepo.HardDelete(req.UserId);
        if (deleted)
        {
            Audit.Log(adminUser.Id, adminUser.Username, AuditAction.UserDelete, "User", target.Id, target.Username, $"Permanently deleted user account '{target.Username}' ({target.FullName})", client.IpAddress, client.DeviceName);

            // Broadcast to all connected clients that user has been deleted
            _ = TcpServer.BroadcastAsync(Packet.Create(MessageType.NOTIFY, new NotificationMessage
            {
                Type = "UserDeleted",
                Title = "User Deleted",
                Message = $"User account '{target.Username}' was removed by Administrator."
            }));
        }

        return HandleUserList(client);
    }

    private Packet HandleUserUpdate(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var adminUser))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        if (adminUser.Role is not (UserRole.SuperAdmin or UserRole.Admin))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 403, Message = "Admin privileges required." });

        var req = packet.GetPayload<UserUpdateRequest>();
        var target = _userRepo.GetById(req.UserId);
        if (target == null)
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 404, Message = "User not found." });

        // Protect root SuperAdmin (ID 1)
        if (target.Id == 1 && (req.IsActive == false || (req.Role.HasValue && req.Role.Value != UserRole.SuperAdmin)))
        {
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 400, Message = "Root SuperAdmin account cannot be deactivated or demoted." });
        }

        string details = $"Updated user '{target.Username}': ";

        if (req.IsActive.HasValue)
        {
            target.IsActive = req.IsActive.Value;
            details += $"IsActive={target.IsActive}; ";

            if (target.IsActive)
            {
                target.FailedLoginAttempts = 0;
                target.IsLockedOut = false;
                target.LockedOutUntil = null;
            }
            else
            {
                // If deactivated, invalidate active sessions
                Sessions.InvalidateAllSessions(target.Id);
            }
        }

        if (req.Role.HasValue)
        {
            target.Role = req.Role.Value;
            details += $"Role={target.Role}; ";
        }

        if (!string.IsNullOrWhiteSpace(req.Department))
        {
            target.Department = req.Department.Trim();
            details += $"Department={target.Department}; ";
        }

        if (!string.IsNullOrWhiteSpace(req.NewPassword))
        {
            target.PasswordHash = PasswordHasher.HashPassword(req.NewPassword.Trim());
            target.FailedLoginAttempts = 0;
            target.IsLockedOut = false;
            target.LockedOutUntil = null;
            details += "Password Reset (Lockout Cleared); ";
        }

        _userRepo.Update(target);
        Audit.Log(adminUser.Id, adminUser.Username, AuditAction.UserEdit, "User", target.Id, target.Username, details, client.IpAddress, client.DeviceName);

        // Re-ensure workspace folders & permissions in case department was updated
        CreateUserWorkspaceFolder(target, adminUser.Id);
        EnsureUserPersonalVault(target);

        return HandleUserList(client);
    }

    public void CreateUserWorkspaceFolder(User user, int adminUserId)
    {
        try
        {
            EnsureUserPersonalVault(user);

            var root = _folderRepo.GetByPath("/Company Documents");
            if (root == null)
            {
                int rid = _folderRepo.Create(new Folder
                {
                    ParentId = null,
                    Name = "Company Documents",
                    FullPath = "/Company Documents",
                    CreatedAt = DateTime.UtcNow,
                    CreatedByUserId = adminUserId,
                    IsSystem = true
                });
                root = _folderRepo.GetById(rid);
            }

            if (root != null)
            {
                // 1. Ensure Department Folder (e.g. /Company Documents/Quality Assurance (QA))
                string dept = string.IsNullOrWhiteSpace(user.Department) ? "Quality Control (QC)" : user.Department.Trim();
                string deptPath = $"/Company Documents/{dept}";
                var deptFolder = _folderRepo.GetByPath(deptPath);
                if (deptFolder == null)
                {
                    int deptId = _folderRepo.Create(new Folder
                    {
                        ParentId = root.Id,
                        Name = dept,
                        FullPath = deptPath,
                        CreatedByUserId = adminUserId,
                        CreatedAt = DateTime.UtcNow,
                        IsSystem = false
                    });
                    deptFolder = _folderRepo.GetById(deptId);

                    string deptDir = Path.Combine(_config.Server.StoragePath, "Company Documents", dept);
                    if (!Directory.Exists(deptDir)) Directory.CreateDirectory(deptDir);
                }

                // 2. Personal Workspace Folder inside Department
                // e.g. /Company Documents/Quality Assurance (QA)/John Doe (johndoe)
                if (deptFolder != null)
                {
                    string userFolderName = $"{user.FullName} ({user.Username})";
                    string userWorkspacePath = $"{deptPath}/{userFolderName}";
                    var userFolder = _folderRepo.GetByPath(userWorkspacePath);
                    if (userFolder == null)
                    {
                        int fid = _folderRepo.Create(new Folder
                        {
                            ParentId = deptFolder.Id,
                            Name = userFolderName,
                            FullPath = userWorkspacePath,
                            CreatedByUserId = adminUserId,
                            CreatedAt = DateTime.UtcNow,
                            IsSystem = false
                        });

                        // Set full access permissions for the user on their own personal workspace
                        Permissions.SetPermission(fid, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Delete | PermissionFlags.Share, adminUserId);

                        string userDir = Path.Combine(_config.Server.StoragePath, "Company Documents", dept, userFolderName);
                        if (!Directory.Exists(userDir)) Directory.CreateDirectory(userDir);
                    }
                    else
                    {
                        Permissions.SetPermission(userFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Delete | PermissionFlags.Share, adminUserId);
                    }

                    // Grant user read & write permissions on their department folder
                    Permissions.SetPermission(deptFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, adminUserId);

                    // 2b. Department Shared Folder: e.g. /Company Documents/Quality Assurance (QA)/Shared Documents
                    string deptSharedPath = $"{deptPath}/Shared Documents";
                    var deptSharedFolder = _folderRepo.GetByPath(deptSharedPath);
                    if (deptSharedFolder == null)
                    {
                        int dsId = _folderRepo.Create(new Folder
                        {
                            ParentId = deptFolder.Id,
                            Name = "Shared Documents",
                            FullPath = deptSharedPath,
                            CreatedByUserId = adminUserId,
                            CreatedAt = DateTime.UtcNow,
                            IsSystem = false
                        });
                        deptSharedFolder = _folderRepo.GetById(dsId);

                        string dsDir = Path.Combine(_config.Server.StoragePath, "Company Documents", dept, "Shared Documents");
                        if (!Directory.Exists(dsDir)) Directory.CreateDirectory(dsDir);
                    }

                    if (deptSharedFolder != null)
                    {
                        // Department members get Read, Write, and Share permissions EXCEPT Delete!
                        Permissions.SetPermission(deptSharedFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, adminUserId);
                    }
                }

                // 3. Central Common Shared Folder (/Company Documents/Common Shared)
                // Everyone has Read, Write, and Share permissions, EXCEPT Delete (no delete for regular users)
                string sharedPath = "/Company Documents/Common Shared";
                var sharedFolder = _folderRepo.GetByPath(sharedPath);
                if (sharedFolder == null)
                {
                    int sId = _folderRepo.Create(new Folder
                    {
                        ParentId = root.Id,
                        Name = "Common Shared",
                        FullPath = sharedPath,
                        CreatedByUserId = adminUserId,
                        CreatedAt = DateTime.UtcNow,
                        IsSystem = false
                    });
                    sharedFolder = _folderRepo.GetById(sId);

                    string sharedDir = Path.Combine(_config.Server.StoragePath, "Company Documents", "Common Shared");
                    if (!Directory.Exists(sharedDir)) Directory.CreateDirectory(sharedDir);
                }

                if (sharedFolder != null)
                {
                    // Full access EXCEPT Delete
                    Permissions.SetPermission(sharedFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, adminUserId);
                }

                // 4. "Shared with Me" personal repository for user-to-user document sharing
                // /Company Documents/Shared with Me/{Username}
                string smRootPath = "/Company Documents/Shared with Me";
                var smRoot = _folderRepo.GetByPath(smRootPath);
                if (smRoot == null)
                {
                    int smId = _folderRepo.Create(new Folder
                    {
                        ParentId = root.Id,
                        Name = "Shared with Me",
                        FullPath = smRootPath,
                        CreatedByUserId = adminUserId,
                        CreatedAt = DateTime.UtcNow,
                        IsSystem = false
                    });
                    smRoot = _folderRepo.GetById(smId);
                    string smDir = Path.Combine(_config.Server.StoragePath, "Company Documents", "Shared with Me");
                    if (!Directory.Exists(smDir)) Directory.CreateDirectory(smDir);
                }

                if (smRoot != null)
                {
                    string userSharedPath = $"{smRootPath}/{user.Username}";
                    var userSharedFolder = _folderRepo.GetByPath(userSharedPath);
                    if (userSharedFolder == null)
                    {
                        int usId = _folderRepo.Create(new Folder
                        {
                            ParentId = smRoot.Id,
                            Name = user.Username,
                            FullPath = userSharedPath,
                            CreatedByUserId = adminUserId,
                            CreatedAt = DateTime.UtcNow,
                            IsSystem = false
                        });
                        userSharedFolder = _folderRepo.GetById(usId);
                        string usDir = Path.Combine(_config.Server.StoragePath, "Company Documents", "Shared with Me", user.Username);
                        if (!Directory.Exists(usDir)) Directory.CreateDirectory(usDir);
                    }

                    if (userSharedFolder != null)
                    {
                        // Target user has Read + Write, strictly NO DELETE permission!
                        Permissions.SetPermission(userSharedFolder.Id, user.Id, null, PermissionFlags.Read | PermissionFlags.Write | PermissionFlags.Share, adminUserId);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to create department workspace folder for user {Username}", user.Username);
        }
    }

    private Packet HandleLogQuery(ClientConnection client, Packet packet)
    {
        if (!EnsureAuthenticated(client, out var user))
            return Packet.Create(MessageType.ERROR, new ErrorResponse { Code = 401, Message = "Unauthorized." });

        var req = packet.GetPayload<LogQueryRequest>();

        // Separate audit logs: Non-admin users can ONLY see their own logs
        int? queryUserId = req.UserId;
        if (user.Role is not (UserRole.SuperAdmin or UserRole.Admin or UserRole.Auditor))
        {
            queryUserId = user.Id;
        }

        var logs = Audit.Query(req.StartDate, req.EndDate, queryUserId, req.Action, req.ResourceType, req.Page, req.PageSize);
        long total = Audit.GetTotalCount(req.StartDate, req.EndDate, queryUserId, req.Action, req.ResourceType);

        var dtos = logs.Select(l => new AuditLogDto
        {
            Id = l.Id,
            UserId = l.UserId,
            Username = l.Username,
            Action = l.Action,
            ResourceType = l.ResourceType,
            ResourceId = l.ResourceId,
            ResourceName = l.ResourceName,
            ResourcePath = l.ResourcePath,
            Details = l.Details,
            IpAddress = l.IpAddress,
            DeviceName = l.DeviceName,
            Timestamp = l.Timestamp
        }).ToList();

        return Packet.Create(MessageType.LOG_DATA, new LogQueryResponse
        {
            Logs = dtos,
            TotalCount = total,
            Page = req.Page,
            PageSize = req.PageSize
        });
    }

    private bool EnsureAuthenticated(ClientConnection client, out User user)
    {
        user = null!;
        if (string.IsNullOrEmpty(client.SessionToken)) return false;

        var session = Sessions.ValidateSession(client.SessionToken);
        if (session == null) return false;

        var u = _userRepo.GetById(session.UserId);
        if (u == null || !u.IsActive) return false;

        user = u;
        return true;
    }

    private static string GetMimeType(string fileName)
    {
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".doc" => "application/msword",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".xls" => "application/vnd.ms-excel",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".txt" => "text/plain",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            _ => "application/octet-stream"
        };
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}

/// <summary>
/// Buffers file chunks uploaded by a client directly to disk streaming buffer until complete.
/// Avoids storing large file chunks in server RAM for 200+ concurrency.
/// </summary>
internal sealed class UploadSessionState : IDisposable
{
    public string TransferId { get; }
    public int FolderId { get; }
    public string FileName { get; }
    public long ExpectedSize { get; }
    public string ExpectedHash { get; }
    public int UserId { get; }
    public int FileId { get; set; }

    private readonly string _tempFilePath;
    private readonly FileStream _fileStream;
    private readonly object _lock = new();

    public UploadSessionState(string transferId, int folderId, string fileName, long expectedSize, string expectedHash, int userId, int fileId = 0)
    {
        TransferId = transferId;
        FolderId = folderId;
        FileName = fileName;
        ExpectedSize = expectedSize;
        ExpectedHash = expectedHash;
        UserId = userId;
        FileId = fileId;

        string tempDir = Path.Combine(Path.GetTempPath(), "PharmaDocShare_Uploads");
        Directory.CreateDirectory(tempDir);
        _tempFilePath = Path.Combine(tempDir, $"{transferId}_{Guid.NewGuid():N}.tmp");
        _fileStream = new FileStream(_tempFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024);
    }

    public void AppendChunk(byte[] chunk)
    {
        lock (_lock)
        {
            _fileStream.Write(chunk, 0, chunk.Length);
        }
    }

    public byte[] GetCombinedBytes()
    {
        lock (_lock)
        {
            _fileStream.Flush();
            _fileStream.Position = 0;
            byte[] bytes = new byte[_fileStream.Length];
            int read = 0;
            while (read < bytes.Length)
            {
                int r = _fileStream.Read(bytes, read, bytes.Length - read);
                if (r <= 0) break;
                read += r;
            }
            return bytes;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _fileStream.Dispose(); } catch { }
            try { if (File.Exists(_tempFilePath)) File.Delete(_tempFilePath); } catch { }
        }
    }
}
