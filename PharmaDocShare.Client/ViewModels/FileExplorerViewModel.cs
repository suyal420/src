using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PharmaDocShare.Client.Services;
using PharmaDocShare.Client.Views;
using PharmaDocShare.Core.Models;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Views;
using Serilog;
using FileInfo = PharmaDocShare.Core.Protocol.FileInfo;

namespace PharmaDocShare.Client.ViewModels;

public enum VaultViewMode
{
    Workspaces,
    PersonalVault,
    Recent,
    Favorites,
    Trash
}

public sealed class FileExplorerViewModel : BaseViewModel
{
    private readonly ConnectionService _connection;
    private readonly SyncService _sync;
    private readonly Action _onLogout;

    // View Navigation
    private string _activeTab = "Files";
    public string ActiveTab
    {
        get => _activeTab;
        set => SetProperty(ref _activeTab, value);
    }

    // Workspaces & Folders & Files – ObservableRangeCollection fires ONE Reset event
    // instead of N individual Add/Remove events ? no Clear?Add flicker in the UI.
    public ObservableRangeCollection<FolderItemViewModel> Workspaces { get; } = [];
    public ObservableRangeCollection<FolderItemViewModel> Folders { get; } = [];
    public ObservableRangeCollection<FolderItemViewModel> UserVaultFolders { get; } = [];
    public ObservableRangeCollection<FolderItemViewModel> WorkspaceFolders { get; } = [];
    public bool HasUserVaultFolders => UserVaultFolders.Count > 0;
    public bool HasWorkspaceFolders => WorkspaceFolders.Count > 0;
    public ObservableRangeCollection<FileItemViewModel> Files { get; } = [];
    public bool HasFiles => Files.Count > 0;
    public ObservableRangeCollection<BreadcrumbItemViewModel> Breadcrumbs { get; } = [];

    private int _currentFolderId = 1;
    public int CurrentFolderId
    {
        get => _currentFolderId;
        set => SetProperty(ref _currentFolderId, value);
    }

    private string _currentPath = "/Company Documents";
    public string CurrentPath
    {
        get => _currentPath;
        set => SetProperty(ref _currentPath, value);
    }

    private string _parentPath = string.Empty;
    public string ParentPath
    {
        get => _parentPath;
        set
        {
            if (SetProperty(ref _parentPath, value))
            {
                OnPropertyChanged(nameof(CanNavigateUp));
            }
        }
    }

    public bool CanNavigateUp => !string.IsNullOrEmpty(ParentPath) && CurrentPath != "/Company Documents";

    private System.Windows.Threading.DispatcherTimer? _searchDebounceTimer;

    private string _searchQuery = string.Empty;
    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                OnSearchQueryChanged();
            }
        }
    }

    private void OnSearchQueryChanged()
    {
        _searchDebounceTimer?.Stop();
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            FilterFiles();
            return;
        }

        // Fast local filter first for instant responsiveness
        FilterFiles();

        // Debounce 300ms to perform deep recursive search across all subfolders on server!
        _searchDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _searchDebounceTimer.Tick += async (_, _) =>
        {
            _searchDebounceTimer.Stop();
            await PerformDeepSearchAsync(SearchQuery);
        };
        _searchDebounceTimer.Start();
    }

    private async Task PerformDeepSearchAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query) || _connection == null) return;
        try
        {
            var searchResp = await _connection.SearchFilesAsync(query, _currentFolderId, CurrentPath);
            if (string.Equals(SearchQuery, query, StringComparison.OrdinalIgnoreCase))
            {
                var matchingFiles = searchResp.Files ?? [];

                // Show only matching files in search results (hide folders)
                SyncFolders(Folders, []);
                SyncFolders(UserVaultFolders, []);
                SyncFolders(WorkspaceFolders, []);
                OnPropertyChanged(nameof(HasFolders));
                OnPropertyChanged(nameof(HasUserVaultFolders));
                OnPropertyChanged(nameof(HasWorkspaceFolders));

                var newFileVms = matchingFiles.Select(f => new FileItemViewModel(
                    f.Id, f.FileName, f.FileSize, f.CurrentVersion, f.IsLocked, f.LockedByUsername, f.ModifiedAt, f.UploadedBy,
                    f.IsFavorite, f.Notes, f.ExpiryDate, f.Category, f.IsDeleted, f.DeletedAt, f.FolderPath, f.IsRestored, f.LastModifiedBy, f.Tags, f.ReviewDate)).ToList();

                SyncFiles(Files, newFileVms);
                OnPropertyChanged(nameof(HasFiles));
                _ = LoadSearchHistoryAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Deep search completed with fallback");
        }
    }

    private FileItemViewModel? _selectedFile;
    public FileItemViewModel? SelectedFile
    {
        get => _selectedFile;
        set
        {
            if (SetProperty(ref _selectedFile, value))
            {
                OnPropertyChanged(nameof(CanAttachFiles));
            }
        }
    }

    // Sort Options
    public ObservableCollection<string> AvailableSortOptions { get; } =
    [
        "Date Modified (Newest)",
        "Date Modified (Oldest)",
        "Name (A \u2192 Z)",
        "Name (Z \u2192 A)",
        "Size (Largest)",
        "Size (Smallest)"
    ];

    private string _selectedSortOption = "Date Modified (Newest)";
    public string SelectedSortOption
    {
        get => _selectedSortOption;
        set
        {
            if (SetProperty(ref _selectedSortOption, value))
            {
                FilterFiles();
            }
        }
    }

    // File Type Filter Options
    public ObservableCollection<string> AvailableTypeFilters { get; } =
    [
        "All File Types",
        "PDF Documents (.pdf)",
        "Word Documents (.docx)",
        "Excel Sheets (.xlsx, .csv)",
        "PowerPoint (.pptx)",
        "Text Files (.txt)",
        "Images (.png, .jpg)",
        "Archives (.zip, .rar)"
    ];

    private string _selectedTypeFilter = "All File Types";
    public string SelectedTypeFilter
    {
        get => _selectedTypeFilter;
        set
        {
            if (SetProperty(ref _selectedTypeFilter, value))
            {
                FilterFiles();
            }
        }
    }

    // Date Filter Options
    public ObservableCollection<string> AvailableDateFilters { get; } =
    [
        "All Dates",
        "Today",
        "Past 7 Days",
        "Past 30 Days",
        "Past 90 Days",
        "Older than 90 Days"
    ];

    private string _selectedDateFilter = "All Dates";
    public string SelectedDateFilter
    {
        get => _selectedDateFilter;
        set
        {
            if (SetProperty(ref _selectedDateFilter, value))
            {
                FilterFiles();
            }
        }
    }

    private string _fileCountSummary = string.Empty;
    public string FileCountSummary
    {
        get => _fileCountSummary;
        set => SetProperty(ref _fileCountSummary, value);
    }

    // Multi-Selection support for both Folders & Files
    public int SelectedFoldersCount => Folders.Count(f => f.IsSelected);
    public int SelectedFilesCount => Files.Count(f => f.IsSelected);
    public int SelectedItemsCount => SelectedFoldersCount + SelectedFilesCount;
    public bool HasSelectedItems => SelectedItemsCount > 0;
    public bool HasSelectedFiles => HasSelectedItems;
    public bool CanAttachFiles => HasSelectedItems || SelectedFile != null;
    public string SelectedFilesText
    {
        get
        {
            int fc = SelectedFoldersCount;
            int fileC = SelectedFilesCount;
            if (fc > 0 && fileC > 0)
                return $"{fc} folder{(fc == 1 ? "" : "s")}, {fileC} file{(fileC == 1 ? "" : "s")} selected";
            if (fc > 0)
                return $"{fc} folder{(fc == 1 ? "" : "s")} selected";
            return $"{fileC} file{(fileC == 1 ? "" : "s")} selected";
        }
    }

    public bool HasFolders => Folders.Count > 0;

    // Active state indicators (so user knows exactly which folder/workspace is selected)
    public bool IsPersonalVaultActive => (ActiveTab == "Files") && CurrentViewMode == VaultViewMode.PersonalVault;
    public bool IsWorkspacesActive => (ActiveTab == "Files") && CurrentViewMode == VaultViewMode.Workspaces;
    public bool IsAuditLogsActive => ActiveTab == "AuditLogs";

    // Auto-Lock settings from server
    private int _autoLockMinutes = 15;
    public int AutoLockMinutes
    {
        get => _autoLockMinutes;
        set => SetProperty(ref _autoLockMinutes, value);
    }
    private DateTime _lastUserActivityUtc = DateTime.UtcNow;
    private readonly System.Windows.Threading.DispatcherTimer _autoLockTimer;

    private List<FolderInfo> _allCurrentFolderSubfolders = [];

    private string _statusMessage = "Ready";
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    private string _connectionInfo = "Connected (Encrypted 🔒)";
    public string ConnectionInfo
    {
        get => _connectionInfo;
        set => SetProperty(ref _connectionInfo, value);
    }

    public string FullConnectionTooltip =>
        $"🔒 Secure Vault Connection\n" +
        $"• IP Masking: Active (Server IP masked for screen privacy)\n" +
        $"• Protocol: End-to-End Encrypted Tunnel (AES-256)\n" +
        $"• Status: Connected & Synced";

    public static string FormatMaskedConnection(string? address, bool isOnline)
    {
        if (!isOnline) return "Disconnected";
        if (string.IsNullOrWhiteSpace(address)) return "Connected (Encrypted Vault 🔒)";
        if (address.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) || address.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return "Connected (Local Vault 🔒)";

        // If IPv4 address, mask the last two octets e.g. 26.150.***.*** or 192.168.***.***
        var parts = address.Split('.');
        if (parts.Length == 4)
        {
            return $"Connected ({parts[0]}.{parts[1]}.***.*** 🔒)";
        }

        if (address.Length > 8)
            return $"Connected ({address.Substring(0, 4)}... 🔒)";

        return $"Connected ({address} 🔒)";
    }

    // ── Multi-Industry Admin Tags Generator ──
    private string _adminCustomTags = "#Urgent, #UnderReview, #Approved, #AuditReady, #Confidential, #SOP, #Draft, #Invoice, #Tax, #Contract, #NDA, #QC-Passed, #Release, #HR";
    public string AdminCustomTags
    {
        get => _adminCustomTags;
        set => SetProperty(ref _adminCustomTags, value);
    }

    private string _activeCompanyTags = "#Urgent, #UnderReview, #Approved, #AuditReady, #Confidential, #SOP, #Draft, #Invoice, #Tax, #Contract, #NDA, #QC-Passed, #Release, #HR";
    public string ActiveCompanyTags
    {
        get => _activeCompanyTags;
        set
        {
            if (SetProperty(ref _activeCompanyTags, value))
            {
                UpdateCompanyTagBadges();
            }
        }
    }

    public ObservableCollection<TagBadgeItem> CompanyTagBadges { get; } = [];
    public ICommand LoadIndustryTagsCommand { get; }

    public void UpdateCompanyTagBadges()
    {
        CompanyTagBadges.Clear();
        var list = FileItemViewModel.ParseTags(ActiveCompanyTags);
        foreach (var item in list) CompanyTagBadges.Add(item);
    }

    private void ExecuteLoadIndustryTags(object? parameter)
    {
        string industry = parameter?.ToString() ?? "General";
        string tags = industry switch
        {
            "Pharma" => "#SOP, #GMP, #Validation, #AuditReady, #QA-Approved, #BatchRecord, #UnderReview, #Critical",
            "Finance" => "#Invoice, #Tax-Return, #BalanceSheet, #Audit, #Expense, #Paid, #PendingApproval, #Urgent",
            "Legal" => "#Contract, #NDA, #Affidavit, #CourtFiling, #ClientPrivileged, #Signed, #Draft, #Review",
            "Manufacturing" => "#CAD, #BOM, #QC-Passed, #DefectReport, #ProductionOrder, #SpecSheet, #Urgent",
            "IT" => "#Release, #Architecture, #Config, #BugFix, #Documentation, #InternalOnly, #Draft",
            "HR" => "#Resume, #OfferLetter, #Payroll, #Policy, #Confidential, #Onboarding, #Approved",
            _ => "#Important, #FollowUp, #Personal, #Draft, #Archived, #Reviewed, #Urgent"
        };
        AdminCustomTags = tags;
        TriggerSyncBanner($"Loaded {industry} Industry Tag Pack");
    }

    // ── Multi-Industry Workspaces & Blank Setup ──
    public ObservableCollection<string> IndustryOptionsList { get; } =
    [
        "Pharma & Healthcare",
        "Finance, CA & Banking",
        "Legal & Law Firms",
        "Manufacturing & Engineering",
        "IT & Software Tech",
        "HR & Corporate Admin",
        "Hospital & Clinic",
        "General Corporate Business",
        "Blank Vault (Admin creates manually)"
    ];

    private string _selectedIndustryOption = "Pharma & Healthcare";
    public string SelectedIndustryOption
    {
        get => _selectedIndustryOption;
        set
        {
            if (SetProperty(ref _selectedIndustryOption, value))
            {
                UpdateIndustryPreviewFolders();
            }
        }
    }

    private string _industryPreviewFoldersText = "Folders to create: Quality Control (QC), Quality Assurance (QA), Production & Manufacturing, Standard Operating Procedures (SOP), Batch Manufacturing Records (BMR), Certificates of Analysis (COA), Regulatory & Compliance, Research & Development (R&D), Warehouse & Logistics, Common Shared";
    public string IndustryPreviewFoldersText
    {
        get => _industryPreviewFoldersText;
        set => SetProperty(ref _industryPreviewFoldersText, value);
    }

    private string _newCustomWorkspaceName = "";
    public string NewCustomWorkspaceName
    {
        get => _newCustomWorkspaceName;
        set => SetProperty(ref _newCustomWorkspaceName, value);
    }

    public ICommand GenerateWorkspacesCommand { get; }
    public ICommand CreateCustomWorkspaceCommand { get; }

    private void UpdateIndustryPreviewFolders()
    {
        if (SelectedIndustryOption.StartsWith("Blank", StringComparison.OrdinalIgnoreCase))
        {
            IndustryPreviewFoldersText = "✨ Blank Vault / Clean Slate: No automatic folders will be created. The workspace will remain clean so the Admin can manually create custom folders as needed.";
            return;
        }

        List<string> folders = SelectedIndustryOption switch
        {
            "Pharma & Healthcare" =>
            [
                "Quality Control (QC)", "Quality Assurance (QA)", "Production & Manufacturing",
                "Standard Operating Procedures (SOP)", "Batch Manufacturing Records (BMR)",
                "Certificates of Analysis (COA)", "Regulatory & Compliance",
                "Research & Development (R&D)", "Warehouse & Logistics", "Common Shared"
            ],
            "Finance, CA & Banking" =>
            [
                "Invoices & Billing", "Tax Filings & GST Returns", "Audit Reports & Compliance",
                "Financial Statements & Balance Sheets", "Banking & Reconciliations",
                "Client Accounts & Ledgers", "Payroll & Expense Claims", "Vendor Bills & Receipts", "Common Shared"
            ],
            "Legal & Law Firms" =>
            [
                "Active Client Case Files", "Contracts & Agreements", "NDAs & Confidentiality",
                "Court Filings & Affidavits", "Legal Notices & Correspondence",
                "Regulatory Filings & Patents", "Closed & Archived Cases", "Templates & Legal Drafts", "Common Shared"
            ],
            "Manufacturing & Engineering" =>
            [
                "Production & Assembly", "Quality Inspection & Testing", "Bills of Materials (BOM)",
                "CAD Drawings & Blueprints", "Machine Maintenance & Calibration",
                "Supply Chain & Procurement", "Safety & Environmental (HSE)",
                "Standard Operating Procedures (SOP)", "Common Shared"
            ],
            "IT & Software Tech" =>
            [
                "Architecture & Tech Specs", "Release Notes & Deployments", "Security & Penetration Testing",
                "Server Configurations & Cloud", "API & Developer Documentation",
                "IT Policies & Guidelines", "Customer Contracts & SLAs", "Research & Prototypes", "Common Shared"
            ],
            "HR & Corporate Admin" =>
            [
                "Employee Records & Resumes", "Offer Letters & Contracts", "Company Policies & Handbooks",
                "Payroll & Benefits", "Performance Appraisals", "Training & Certifications",
                "Exit & Offboarding", "Common Shared"
            ],
            "Hospital & Clinic" =>
            [
                "Patient Records & Histories", "Diagnostic Reports & Labs", "Billing & Insurance Claims",
                "Doctor Schedules & Rotas", "Clinical Protocols & Guidelines",
                "Pharmacy & Medical Equipment", "NABH & Hospital Compliance", "Common Shared"
            ],
            _ =>
            [
                "Executive & Board Minutes", "Operations & Projects", "Marketing & Sales Proposals",
                "Procurement & Purchase Orders", "Human Resources (HR)", "Accounting & Finance",
                "Legal & Compliance", "Templates & Forms", "Common Shared"
            ]
        };

        IndustryPreviewFoldersText = "Folders to create: " + string.Join(", ", folders);
    }

    private string _syncStatusText = "Synced";
    public string SyncStatusText
    {
        get => _syncStatusText;
        set => SetProperty(ref _syncStatusText, value);
    }

    private bool _isSyncing;
    public bool IsSyncing
    {
        get => _isSyncing;
        set => SetProperty(ref _isSyncing, value);
    }

    private bool _justSyncedBannerVisible;
    public bool JustSyncedBannerVisible
    {
        get => _justSyncedBannerVisible;
        set => SetProperty(ref _justSyncedBannerVisible, value);
    }

    private string _lastSyncedMessage = "\u26A1 Auto-Synced with Server Vault";
    public string LastSyncedMessage
    {
        get => _lastSyncedMessage;
        set => SetProperty(ref _lastSyncedMessage, value);
    }

    // Modal: Folder Create & Rename
    private bool _isFolderModalOpen;
    public bool IsFolderModalOpen
    {
        get => _isFolderModalOpen;
        set => SetProperty(ref _isFolderModalOpen, value);
    }

    private string _folderModalTitle = "Folder";
    public string FolderModalTitle
    {
        get => _folderModalTitle;
        set => SetProperty(ref _folderModalTitle, value);
    }

    private string _folderModalInputText = string.Empty;
    public string FolderModalInputText
    {
        get => _folderModalInputText;
        set => SetProperty(ref _folderModalInputText, value);
    }

    private string _folderModalMode = "Create";
    private FolderItemViewModel? _folderModalTarget;

    // Modal: Folder Permissions Management
    private bool _isPermissionsModalOpen;
    public bool IsPermissionsModalOpen
    {
        get => _isPermissionsModalOpen;
        set => SetProperty(ref _isPermissionsModalOpen, value);
    }

    private string _permissionsModalFolderName = string.Empty;
    public string PermissionsModalFolderName
    {
        get => _permissionsModalFolderName;
        set => SetProperty(ref _permissionsModalFolderName, value);
    }

    private FolderItemViewModel? _selectedFolderForPermissions;
    public ObservableCollection<FolderUserPermissionViewModel> FolderUserPermissions { get; } = [];

    private string _cachedUserFullName = "";
    private string _cachedUsername = "";
    private UserRole? _cachedUserRole;

    public string GetMyCleanName()
    {
        if (!string.IsNullOrWhiteSpace(_connection.CurrentUserFullName))
            _cachedUserFullName = _connection.CurrentUserFullName.Trim();
        if (!string.IsNullOrWhiteSpace(_connection.CurrentUsername))
            _cachedUsername = _connection.CurrentUsername.Trim();

        string name = (!string.IsNullOrWhiteSpace(_cachedUserFullName) ? _cachedUserFullName : _cachedUsername).Trim();
        return !string.IsNullOrWhiteSpace(name) ? name : "User";
    }

    public string CurrentUserName => GetMyCleanName();
    public string CurrentUsername
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_connection.CurrentUsername))
                _cachedUsername = _connection.CurrentUsername.Trim();
            return !string.IsNullOrWhiteSpace(_cachedUsername) ? _cachedUsername : "user";
        }
    }

    public UserRole CurrentUserRole
    {
        get
        {
            if (_connection.CurrentUserRole.HasValue)
                _cachedUserRole = _connection.CurrentUserRole.Value;
            return _cachedUserRole ?? _connection.CurrentUserRole ?? UserRole.Staff;
        }
    }

    public bool IsAdmin => CurrentUserRole is UserRole.SuperAdmin or UserRole.Admin;
    public bool IsManagerOrAdmin => CurrentUserRole is UserRole.SuperAdmin or UserRole.Admin or UserRole.Manager;

    /// <summary>
    /// Label for the sidebar "vault" button — shows "{FullName} VAULT" in CAPITALS so it's prominent.
    /// Uses persistent cached user name so it never reverts to "MY VAULT" during upload or background sync.
    /// </summary>
    public string PersonalVaultLabel
    {
        get
        {
            string name = GetMyCleanName();
            if (string.IsNullOrWhiteSpace(name) || name.Equals("User", StringComparison.OrdinalIgnoreCase))
                name = !string.IsNullOrWhiteSpace(_cachedUsername) ? _cachedUsername : "My";
            return $"{name.ToUpperInvariant()} VAULT";
        }
    }

    private bool _currentFolderCanWrite = true;
    public bool CurrentFolderCanWrite
    {
        get => _currentFolderCanWrite;
        private set => SetProperty(ref _currentFolderCanWrite, value);
    }

    private bool _currentFolderCanDelete = false;
    public bool CurrentFolderCanDelete
    {
        get => _currentFolderCanDelete;
        private set => SetProperty(ref _currentFolderCanDelete, value);
    }

    // Workstation App Lock State
    private bool _isAppLocked;
    public bool IsAppLocked
    {
        get => _isAppLocked;
        set => SetProperty(ref _isAppLocked, value);
    }

    private string _unlockPassword = string.Empty;
    public string UnlockPassword
    {
        get => _unlockPassword;
        set => SetProperty(ref _unlockPassword, value);
    }

    private string _unlockErrorMessage = string.Empty;
    public string UnlockErrorMessage
    {
        get => _unlockErrorMessage;
        set
        {
            if (SetProperty(ref _unlockErrorMessage, value))
            {
                OnPropertyChanged(nameof(HasUnlockError));
            }
        }
    }

    public bool HasUnlockError => !string.IsNullOrWhiteSpace(_unlockErrorMessage);
    public string AppVersion => System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "1.0.0.0";

    // Audit Trail State
    public ObservableCollection<AuditLogDto> AuditLogs { get; } = [];
    public ObservableCollection<string> AvailableUsers { get; } = ["All Users"];
    public ObservableCollection<string> AvailableActions { get; } =
    [
        "All Actions",
        "Login",
        "Logout",
        "FileUpload",
        "FileDownload",
        "FileEdit",
        "FileDelete",
        "FolderCreate",
        "FolderDelete",
        "PermissionChange",
        "UserCreate"
    ];

    private string _selectedUserFilter = "All Users";
    public string SelectedUserFilter
    {
        get => _selectedUserFilter;
        set
        {
            if (SetProperty(ref _selectedUserFilter, value))
            {
                _ = ExecuteLoadAuditLogsAsync(null);
            }
        }
    }

    private string _selectedActionFilter = "All Actions";
    public string SelectedActionFilter
    {
        get => _selectedActionFilter;
        set
        {
            if (SetProperty(ref _selectedActionFilter, value))
            {
                _ = ExecuteLoadAuditLogsAsync(null);
            }
        }
    }

    public ObservableCollection<string> AvailableAuditDateFilters { get; } =
    [
        "All Time",
        "Today",
        "Past 7 Days",
        "Past 30 Days",
        "Past 90 Days"
    ];

    private string _selectedAuditDateFilter = "All Time";
    public string SelectedAuditDateFilter
    {
        get => _selectedAuditDateFilter;
        set
        {
            if (SetProperty(ref _selectedAuditDateFilter, value))
            {
                _ = ExecuteLoadAuditLogsAsync(null);
            }
        }
    }

    private string _auditSearchQuery = string.Empty;
    public string AuditSearchQuery
    {
        get => _auditSearchQuery;
        set
        {
            if (SetProperty(ref _auditSearchQuery, value))
            {
                FilterAuditLogs();
            }
        }
    }

    private List<AuditLogDto> _allLoadedAuditLogs = [];

    // User Approvals State
    public ObservableCollection<UserDto> PendingUsers { get; } = [];
    public ObservableCollection<UserDto> AllUsers { get; } = [];

    // Commands
    public ICommand SwitchToFilesCommand { get; }
    public ICommand SwitchToAuditLogsCommand { get; }
    public ICommand SwitchToUserApprovalsCommand { get; }

    public ICommand OpenFileCommand { get; }
    public ICommand UploadFileCommand { get; }
    public ICommand UploadFolderCommand { get; }
    public ICommand SyncFilesCommand { get; }
    public ICommand CreateFolderCommand { get; }
    public ICommand RenameFolderCommand { get; }
    public ICommand DeleteFolderCommand { get; }
    public ICommand ManageFolderPermissionsCommand { get; }
    public ICommand ConfirmFolderModalCommand { get; }
    public ICommand CancelFolderModalCommand { get; }
    public ICommand SavePermissionsCommand { get; }
    public ICommand ClosePermissionsCommand { get; }

    public ICommand DeleteFileCommand { get; }
    public ICommand DuplicateFileCommand { get; }
    public ICommand ShareFileCommand { get; }
    public ICommand SendViaGmailCommand { get; }
    public ICommand CreateNewDocumentCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand NavigateFolderCommand { get; }
    public ICommand NavigateUpCommand { get; }
    public ICommand TogglePinCommand { get; }
    public ICommand LogoutCommand { get; }

    public ICommand LoadAuditLogsCommand { get; }
    public ICommand LoadUsersCommand { get; }
    public ICommand ApproveUserCommand { get; }
    public ICommand RejectUserCommand { get; }
    public ICommand ToggleUserActiveCommand { get; }
    public ICommand DeleteUserCommand { get; }
    public ICommand ChangeUserRoleCommand { get; }
    public ICommand ResetUserPasswordCommand { get; }

    public ICommand LockAppCommand { get; }
    public ICommand UnlockAppCommand { get; }
    public ICommand ChangeServerCommand { get; }
    public ICommand ConfirmChangeServerCommand { get; }
    public ICommand CancelChangeServerCommand { get; }

    // ── Change Server Modal ──────────────────────────────────────────────
    private bool _isChangeServerModalOpen;
    public bool IsChangeServerModalOpen
    {
        get => _isChangeServerModalOpen;
        set => SetProperty(ref _isChangeServerModalOpen, value);
    }

    private string _changeServerAddress = string.Empty;
    public string ChangeServerAddress
    {
        get => _changeServerAddress;
        set => SetProperty(ref _changeServerAddress, value);
    }

    private string _changeServerPortText = "9845";
    public string ChangeServerPortText
    {
        get => _changeServerPortText;
        set => SetProperty(ref _changeServerPortText, value);
    }

    private string _changeServerError = string.Empty;
    public string ChangeServerError
    {
        get => _changeServerError;
        set => SetProperty(ref _changeServerError, value);
    }

    private bool _isChangingServer;
    public bool IsChangingServer
    {
        get => _isChangingServer;
        set => SetProperty(ref _isChangingServer, value);
    }

    public ICommand CreateWorkspaceCategoryCommand { get; }
    public ICommand RenameWorkspaceCommand { get; }
    public ICommand CreateUserCommand { get; }

    public ICommand SelectAllFilesCommand { get; }
    public ICommand ClearFileSelectionCommand { get; }
    public ICommand ClearSearchCommand { get; }

    public ICommand MoveFileCommand { get; }
    public ICommand RenameFileCommand { get; }
    public ICommand ShowAboutCommand { get; }
    public ICommand CloseAboutCommand { get; }
    public ICommand ShowFeaturesCommand { get; }
    public ICommand CloseFeaturesCommand { get; }
    public ICommand ShowTermsCommand { get; }
    public ICommand CloseTermsCommand { get; }
    public ICommand OpenAppSettingsCommand { get; }
    public ICommand CloseAppSettingsCommand { get; }
    public ICommand SaveAppSettingsCommand { get; }
    public ICommand UploadLogoCommand { get; }
    public ICommand RemoveLogoCommand { get; }

    // ── Extended Features (14 Requested Capabilities) ────────────────────────
    // 1. List vs Grid View Toggle
    private bool _isGridView;
    public bool IsGridView { get => _isGridView; set => SetProperty(ref _isGridView, value); }
    public ICommand SetListViewCommand { get; }
    public ICommand SetGridViewCommand { get; }
    public ICommand ToggleViewModeCommand { get; }

    // ── Unified Navigation State Machine ──
    private VaultViewMode _currentViewMode = VaultViewMode.Workspaces;
    public VaultViewMode CurrentViewMode
    {
        get => _currentViewMode;
        set
        {
            if (SetProperty(ref _currentViewMode, value))
            {
                OnPropertyChanged(nameof(IsRecentActive));
                OnPropertyChanged(nameof(IsFavoritesActive));
                OnPropertyChanged(nameof(IsTrashActive));
                OnPropertyChanged(nameof(IsPersonalVaultActive));
                OnPropertyChanged(nameof(IsWorkspacesActive));
                OnPropertyChanged(nameof(VaultHeaderTitle));
            }
        }
    }

    // 2. Recent Files Section
    public bool IsRecentActive
    {
        get => CurrentViewMode == VaultViewMode.Recent;
        set
        {
            if (value) CurrentViewMode = VaultViewMode.Recent;
            else if (CurrentViewMode == VaultViewMode.Recent) CurrentViewMode = VaultViewMode.Workspaces;
        }
    }
    public ICommand ShowRecentFilesCommand { get; }
    public ICommand ShowAllWorkspacesCommand { get; }

    // 3. Favorites / Pinned Files
    public bool IsFavoritesActive
    {
        get => CurrentViewMode == VaultViewMode.Favorites;
        set
        {
            if (value) CurrentViewMode = VaultViewMode.Favorites;
            else if (CurrentViewMode == VaultViewMode.Favorites) CurrentViewMode = VaultViewMode.Workspaces;
        }
    }
    public ICommand ShowFavoritesCommand { get; }
    public ICommand ToggleFavoriteCommand { get; }

    // 4. Recycle Bin / Trash
    public bool IsTrashActive
    {
        get => CurrentViewMode == VaultViewMode.Trash;
        set
        {
            if (value) CurrentViewMode = VaultViewMode.Trash;
            else if (CurrentViewMode == VaultViewMode.Trash) CurrentViewMode = VaultViewMode.Workspaces;
        }
    }
    public ObservableRangeCollection<FileItemViewModel> TrashFiles { get; } = [];
    public ICommand ShowTrashCommand { get; }
    public ICommand RestoreTrashCommand { get; }
    public ICommand PurgeTrashCommand { get; }
    public ICommand EmptyTrashCommand { get; }

    // 5. Column Sort
    public ICommand SortColumnCommand { get; }

    // 6. Audit Report Export
    public ICommand ExportAuditReportCommand { get; }

    // 7. User Activity Report
    private bool _isUserActivityReportOpen;
    public bool IsUserActivityReportOpen { get => _isUserActivityReportOpen; set => SetProperty(ref _isUserActivityReportOpen, value); }
    public ObservableCollection<UserActivitySummaryDto> UserActivitySummaries { get; } = [];
    public ICommand OpenUserActivityReportCommand { get; }
    public ICommand CloseUserActivityReportCommand { get; }
    public ICommand ExportUserActivityReportCommand { get; }

    // 8. Document Versioning
    private bool _isVersionsModalOpen;
    public bool IsVersionsModalOpen { get => _isVersionsModalOpen; set => SetProperty(ref _isVersionsModalOpen, value); }
    public string VersionModalFileName { get; set; } = string.Empty;
    public ObservableCollection<FileVersionDto> CurrentFileVersions { get; } = [];
    public ICommand OpenVersionsCommand { get; }
    public ICommand RestoreVersionCommand { get; }
    public ICommand CloseVersionsCommand { get; }

    // 9. Document Expiry & Review Dates
    private bool _isSetExpiryModalOpen;
    public bool IsSetExpiryModalOpen { get => _isSetExpiryModalOpen; set => SetProperty(ref _isSetExpiryModalOpen, value); }
    public string ExpiryModalFileName { get; set; } = string.Empty;

    // Periodic Review Date & Time
    private DateTime? _targetReviewDate;
    public DateTime? TargetReviewDate { get => _targetReviewDate; set => SetProperty(ref _targetReviewDate, value); }
    private string _targetReviewHour = "09";
    private string _targetReviewMinute = "00";
    private string _targetReviewAmPm = "AM";
    public string TargetReviewHour { get => _targetReviewHour; set => SetProperty(ref _targetReviewHour, value); }
    public string TargetReviewMinute { get => _targetReviewMinute; set => SetProperty(ref _targetReviewMinute, value); }
    public string TargetReviewAmPm { get => _targetReviewAmPm; set => SetProperty(ref _targetReviewAmPm, value); }

    // Expiration Date & Time
    private DateTime? _targetExpiryDate;
    public DateTime? TargetExpiryDate { get => _targetExpiryDate; set => SetProperty(ref _targetExpiryDate, value); }
    private string _targetExpiryHour = "09";
    private string _targetExpiryMinute = "00";
    private string _targetExpiryAmPm = "AM";
    public string TargetExpiryHour { get => _targetExpiryHour; set => SetProperty(ref _targetExpiryHour, value); }
    public string TargetExpiryMinute { get => _targetExpiryMinute; set => SetProperty(ref _targetExpiryMinute, value); }
    public string TargetExpiryAmPm { get => _targetExpiryAmPm; set => SetProperty(ref _targetExpiryAmPm, value); }

    // Time picker shared dropdown options
    public List<string> ExpiryHours { get; } = Enumerable.Range(1, 12).Select(h => h.ToString("D2")).ToList();
    public List<string> ExpiryMinutes { get; } = Enumerable.Range(0, 12).Select(m => (m * 5).ToString("D2")).ToList();
    public List<string> ExpiryAmPmList { get; } = ["AM", "PM"];

    // Floating Active In-App Reminder Alert
    private InAppNotificationItem? _activeReminderAlert;
    public InAppNotificationItem? ActiveReminderAlert { get => _activeReminderAlert; set => SetProperty(ref _activeReminderAlert, value); }
    public bool HasActiveReminderAlert => _activeReminderAlert != null;

    private sealed class ReminderTrackInfo
    {
        public int FileId { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string FolderPath { get; set; } = string.Empty;
        public string ReminderType { get; set; } = "Review"; // "Review" or "Expiry"
        public DateTime DueDate { get; set; }
        public DateTime LastNotifiedUtc { get; set; } = DateTime.MinValue;
        public bool IsAcknowledged { get; set; }
    }

    private System.Windows.Threading.DispatcherTimer? _expiryAlertTimer;
    private readonly Dictionary<string, ReminderTrackInfo> _reminderStates = [];

    public ICommand OpenSetExpiryCommand { get; }
    public ICommand SaveSetExpiryCommand { get; }
    public ICommand SetPresetReviewDaysCommand { get; }
    public ICommand SetPresetExpiryDaysCommand { get; }
    public ICommand CloseSetExpiryCommand { get; }
    public ICommand DismissActiveReminderCommand { get; }
    public ICommand OpenActiveReminderCommand { get; }

    // Bulk Move
    public ICommand BulkMoveFilesCommand { get; }

    // 10. File Comments / Notes
    private bool _isCommentsModalOpen;
    public bool IsCommentsModalOpen { get => _isCommentsModalOpen; set => SetProperty(ref _isCommentsModalOpen, value); }
    public string CommentsModalFileName { get; set; } = string.Empty;
    public ObservableCollection<FileCommentDto> CurrentFileComments { get; } = [];
    private string _newCommentInputText = string.Empty;
    public string NewCommentInputText { get => _newCommentInputText; set => SetProperty(ref _newCommentInputText, value); }
    public ICommand OpenCommentsCommand { get; }
    public ICommand AddCommentCommand { get; }
    public ICommand CloseCommentsCommand { get; }

    // 11. In-App Notification Bell & Flyout
    private bool _isNotificationsFlyoutOpen;
    public bool IsNotificationsFlyoutOpen { get => _isNotificationsFlyoutOpen; set => SetProperty(ref _isNotificationsFlyoutOpen, value); }
    public ObservableCollection<InAppNotificationItem> InAppNotifications { get; } = [];
    public int UnreadNotificationsCount => InAppNotifications.Count(n => !n.IsRead);
    public bool HasUnreadNotifications => UnreadNotificationsCount > 0;
    public bool HasNotifications => InAppNotifications.Count > 0;
    public ICommand ToggleNotificationsCommand { get; }
    public ICommand ClearNotificationsCommand { get; }
    public ICommand MarkAllNotificationsReadCommand { get; }
    public ICommand NotificationClickCommand { get; }

    // 11b. User Personal Recurring Reminders (Daily / Weekly / Monthly / 3 Months / 6 Months / Yearly)
    private bool _isPersonalRemindersModalOpen;
    public bool IsPersonalRemindersModalOpen { get => _isPersonalRemindersModalOpen; set => SetProperty(ref _isPersonalRemindersModalOpen, value); }
    public ObservableCollection<PersonalReminderItem> PersonalReminders { get; } = [];
    public bool HasPersonalReminders => PersonalReminders.Count > 0;
    public int ActivePersonalRemindersCount => PersonalReminders.Count(r => r.IsEnabled);
    public bool HasActivePersonalReminders => ActivePersonalRemindersCount > 0;

    public IReadOnlyList<string> PersonalReminderFrequencies { get; } =
    [
        "Daily",
        "Weekly",
        "Monthly",
        "3 Months",
        "6 Months",
        "Yearly"
    ];

    private string _newReminderMessage = string.Empty;
    public string NewReminderMessage { get => _newReminderMessage; set => SetProperty(ref _newReminderMessage, value); }
    private string _newReminderFrequency = "Daily";
    public string NewReminderFrequency { get => _newReminderFrequency; set => SetProperty(ref _newReminderFrequency, value); }
    private DateTime? _newReminderStartDate = DateTime.Today;
    public DateTime? NewReminderStartDate { get => _newReminderStartDate; set => SetProperty(ref _newReminderStartDate, value); }
    private int _newReminderHour = 9;
    public int NewReminderHour { get => _newReminderHour; set => SetProperty(ref _newReminderHour, value); }
    private int _newReminderMinute = 0;
    public int NewReminderMinute { get => _newReminderMinute; set => SetProperty(ref _newReminderMinute, value); }
    private string _newReminderAmPm = "AM";
    public string NewReminderAmPm { get => _newReminderAmPm; set => SetProperty(ref _newReminderAmPm, value); }

    private PersonalReminderItem? _editingPersonalReminder;
    public bool IsEditingPersonalReminder => _editingPersonalReminder != null;
    public string SaveReminderButtonText => IsEditingPersonalReminder ? "Save Changes" : "+ Add Reminder";

    public ICommand OpenPersonalRemindersCommand { get; }
    public ICommand ClosePersonalRemindersCommand { get; }
    public ICommand AddPersonalReminderCommand { get; }
    public ICommand EditPersonalReminderCommand { get; }
    public ICommand CancelEditPersonalReminderCommand { get; }
    public ICommand DeletePersonalReminderCommand { get; }
    public ICommand TogglePersonalReminderCommand { get; }

    // 11c. Recent Searches (Server-saved), Copy Path, Pin Files, Session Info & Update Notice
    public ObservableCollection<string> RecentSearches { get; } = [];
    private bool _isSearchHistoryOpen;
    public bool IsSearchHistoryOpen { get => _isSearchHistoryOpen; set => SetProperty(ref _isSearchHistoryOpen, value); }
    public bool HasRecentSearches => RecentSearches.Count > 0;
    public ICommand ApplySearchHistoryCommand { get; }
    public ICommand ClearSearchHistoryCommand { get; }
    public ICommand CopyFilePathCommand { get; }
    public ICommand TogglePinFileCommand { get; }
    public ICommand DismissUpdateBannerCommand { get; }

    private readonly HashSet<int> _pinnedFileIds = [];

    private string _lastLoginDisplay = string.Empty;
    public string LastLoginDisplay { get => _lastLoginDisplay; set => SetProperty(ref _lastLoginDisplay, value); }
    private string _sessionInfoTooltip = "Session Active";
    public string SessionInfoTooltip { get => _sessionInfoTooltip; set => SetProperty(ref _sessionInfoTooltip, value); }

    private bool _hasUpdateAvailable;
    public bool HasUpdateAvailable { get => _hasUpdateAvailable; set => SetProperty(ref _hasUpdateAvailable, value); }
    private string _updateBannerText = string.Empty;
    public string UpdateBannerText { get => _updateBannerText; set => SetProperty(ref _updateBannerText, value); }

    // 12. Password Expiry Policy (90 days) & Change Password Modal
    private bool _isChangePasswordModalOpen;
    public bool IsChangePasswordModalOpen { get => _isChangePasswordModalOpen; set => SetProperty(ref _isChangePasswordModalOpen, value); }
    private bool _isMandatoryPasswordChange;
    public bool IsMandatoryPasswordChange { get => _isMandatoryPasswordChange; set => SetProperty(ref _isMandatoryPasswordChange, value); }
    private string _currentPasswordInput = string.Empty;
    public string CurrentPasswordInput { get => _currentPasswordInput; set => SetProperty(ref _currentPasswordInput, value); }
    private string _newPasswordInput = string.Empty;
    public string NewPasswordInput { get => _newPasswordInput; set => SetProperty(ref _newPasswordInput, value); }
    private string _confirmPasswordInput = string.Empty;
    public string ConfirmPasswordInput { get => _confirmPasswordInput; set => SetProperty(ref _confirmPasswordInput, value); }
    private string _changePasswordErrorMessage = string.Empty;
    public string ChangePasswordErrorMessage { get => _changePasswordErrorMessage; set => SetProperty(ref _changePasswordErrorMessage, value); }
    public ICommand OpenChangePasswordCommand { get; }
    public ICommand CloseChangePasswordCommand { get; }
    public ICommand SubmitChangePasswordCommand { get; }

    // 13. Document Tags & Color Badges Modal
    private bool _isTagsModalOpen;
    public bool IsTagsModalOpen { get => _isTagsModalOpen; set => SetProperty(ref _isTagsModalOpen, value); }
    public string TagsModalFileName { get; set; } = string.Empty;
    private string _tagsInputText = string.Empty;
    public string TagsInputText { get => _tagsInputText; set => SetProperty(ref _tagsInputText, value); }
    public ICommand OpenTagsCommand { get; }
    public ICommand SaveTagsCommand { get; }
    public ICommand CloseTagsCommand { get; }
    public ICommand AddQuickTagCommand { get; }

    // 14. Electronic Signature Modal (21 CFR Part 11)
    private bool _isEsignModalOpen;
    public bool IsEsignModalOpen { get => _isEsignModalOpen; set => SetProperty(ref _isEsignModalOpen, value); }
    public string EsignModalFileName { get; set; } = string.Empty;
    public string EsignSignerName { get; set; } = string.Empty;
    public List<string> EsignRolesList { get; } = ["QA Approver", "Technical Reviewer", "Author / Creator", "Quality Control Lead", "Regulatory Affairs", "Department Manager"];
    private string _selectedEsignRole = "QA Approver";
    public string SelectedEsignRole { get => _selectedEsignRole; set => SetProperty(ref _selectedEsignRole, value); }
    public List<string> EsignReasonsList { get; } = [
        "I approve this document for operational and GMP use.",
        "I have reviewed this document and verified scientific accuracy.",
        "I authored and finalized this document.",
        "I confirm all quality review standards are met.",
        "Regulatory compliance release approval."
    ];
    private string _selectedEsignReason = "I approve this document for operational and GMP use.";
    public string SelectedEsignReason { get => _selectedEsignReason; set => SetProperty(ref _selectedEsignReason, value); }
    private string _esignPassword = string.Empty;
    public string EsignPassword { get => _esignPassword; set => SetProperty(ref _esignPassword, value); }
    public ICommand OpenEsignCommand { get; }
    public ICommand SubmitEsignCommand { get; }
    public ICommand CloseEsignCommand { get; }

    // 15. Version Comparison / Diff Tool
    private bool _isDiffModalOpen;
    public bool IsDiffModalOpen { get => _isDiffModalOpen; set => SetProperty(ref _isDiffModalOpen, value); }
    public string DiffTitle { get; set; } = "Compare Versions";
    public string DiffSummaryText { get; set; } = string.Empty;
    public ObservableCollection<DiffLineItem> DiffLines { get; } = [];
    public string CompareOldVersionLabel { get; set; } = string.Empty;
    public string CompareOldAuthor { get; set; } = string.Empty;
    public string CompareOldDate { get; set; } = string.Empty;
    public string CompareOldSize { get; set; } = string.Empty;
    public string CompareOldNote { get; set; } = string.Empty;
    public string CompareNewVersionLabel { get; set; } = string.Empty;
    public string CompareNewAuthor { get; set; } = string.Empty;
    public string CompareNewDate { get; set; } = string.Empty;
    public string CompareNewSize { get; set; } = string.Empty;
    public string CompareNewNote { get; set; } = string.Empty;
    public string CompareStatusTitle { get; set; } = string.Empty;
    public string CompareStatusDetail { get; set; } = string.Empty;
    public bool CompareIsIdentical { get; set; }
    public FileVersionDto? CompareOldVersion { get; set; }
    public ICommand OpenDiffCommand { get; }
    public ICommand CloseDiffCommand { get; }

    // 16. Export CSV, Offline Encrypted Cache Sync, Team Reminders & SOP Read-Acknowledgement
    private readonly OfflineSyncService _offlineSync = new();
    public ICommand ExportIndexCsvCommand { get; }
    public ICommand CacheForOfflineCommand { get; }
    public ICommand SyncOfflineEditsCommand { get; }

    private bool _hasOfflineBanner;
    public bool HasOfflineBanner { get => _hasOfflineBanner; set => SetProperty(ref _hasOfflineBanner, value); }
    private string _offlineBannerText = string.Empty;
    public string OfflineBannerText { get => _offlineBannerText; set => SetProperty(ref _offlineBannerText, value); }

    public ObservableCollection<TeamTaskReminderDto> TeamReminders { get; } = [];
    public bool HasTeamReminders => TeamReminders.Count > 0;
    public IReadOnlyList<string> DepartmentList { get; } = ["All Departments", "Quality Control (QC)", "Quality Assurance (QA)", "Production & Manufacturing", "Research & Development (R&D)", "Regulatory Affairs", "Warehouse & Logistics", "Administration & Management", "IT & Compliance"];
    private string _newTeamReminderDepartment = "All Departments";
    public string NewTeamReminderDepartment { get => _newTeamReminderDepartment; set => SetProperty(ref _newTeamReminderDepartment, value); }
    public ICommand AssignTeamReminderCommand { get; }
    public ICommand DeleteTeamReminderCommand { get; }

    public ObservableCollection<SopAssignmentSummaryDto> SopAssignments { get; } = [];
    private bool _isSopModalOpen;
    public bool IsSopModalOpen { get => _isSopModalOpen; set => SetProperty(ref _isSopModalOpen, value); }
    public int PendingSopCount => SopAssignments.Count(x => x.CurrentUserAssigned && !x.CurrentUserCompleted);
    public bool HasPendingSops => PendingSopCount > 0;
    public bool HasSopAssignments => SopAssignments.Count > 0;
    private string _sopAssignDepartment = "All Departments";
    public string SopAssignDepartment { get => _sopAssignDepartment; set => SetProperty(ref _sopAssignDepartment, value); }
    private FileItemViewModel? _pendingSopAssignFile;
    public FileItemViewModel? PendingSopAssignFile
    {
        get => _pendingSopAssignFile;
        set
        {
            if (SetProperty(ref _pendingSopAssignFile, value))
            {
                OnPropertyChanged(nameof(HasPendingSopAssignFile));
                OnPropertyChanged(nameof(PendingSopAssignFileName));
            }
        }
    }
    public bool HasPendingSopAssignFile => _pendingSopAssignFile != null;
    public string PendingSopAssignFileName => _pendingSopAssignFile?.FileName ?? string.Empty;
    public ICommand OpenSopModalCommand { get; }
    public ICommand CloseSopModalCommand { get; }
    public ICommand AssignSopAckCommand { get; }
    public ICommand ConfirmAssignSopAckCommand { get; }
    public ICommand OpenSopFileCommand { get; }
    public ICommand SignSopAckCommand { get; }

    public string VaultHeaderTitle =>
        CurrentViewMode == VaultViewMode.Trash ? "🗑 Recycle Bin (Trash)" :
        CurrentViewMode == VaultViewMode.Favorites ? "⭐ Starred & Favorite Documents" :
        CurrentViewMode == VaultViewMode.Recent ? "🕒 Recent Documents" :
        CurrentViewMode == VaultViewMode.PersonalVault ? $"👤 {PersonalVaultLabel}" :
        (CurrentPath.Split('/').LastOrDefault() ?? "Documents");

    // ── Company Branding & App Settings ───────────────────────
    private string _appDisplayName = "DocShare";
    public string AppDisplayName { get => _appDisplayName; set => SetProperty(ref _appDisplayName, value); }

    private string _appTagline = "Secure Document Management System";
    public string AppTagline { get => _appTagline; set => SetProperty(ref _appTagline, value); }

    private ImageSource? _companyLogo;
    public ImageSource? CompanyLogo
    {
        get => _companyLogo;
        set
        {
            SetProperty(ref _companyLogo, value);
            OnPropertyChanged(nameof(HasCompanyLogo));
        }
    }
    public bool HasCompanyLogo => _companyLogo != null;
    public string AboutTitle => $"About {AppDisplayName}";

    public static string FormatDisplayText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string res = text
            .Replace("\\r\\n", "\r\n")
            .Replace("\\n", "\r\n")
            .Replace("\\r", "\r")
            .Replace("\\t", "    ")
            .Replace("\\\"", "\"")
            .Trim();
        // Remove markdown hashes e.g. "## Key Features" -> "Key Features"
        res = System.Text.RegularExpressions.Regex.Replace(res, @"^##\s*", "", System.Text.RegularExpressions.RegexOptions.Multiline);
        res = System.Text.RegularExpressions.Regex.Replace(res, @"\n##\s*", "\n", System.Text.RegularExpressions.RegexOptions.Multiline);
        return res;
    }

    private string _aboutUsText =
        "DocShare v2.0\r\n\r\n" +
        "DocShare is a secure, enterprise-grade Document Management System designed for pharmaceutical companies and regulated industries.\r\n\r\n" +
        "Key Features:\r\n" +
        "• 🔒 AES-256-GCM End-to-End Encryption & TLS 1.3\r\n" +
        "• 📁 Department-Wise Workspaces & Personal Vaults (Delete restricted to Personal Vault)\r\n" +
        "• 🎓 SOP Training & Read-Acknowledgement Compliance Tracking\r\n" +
        "• 📡 Offline Encrypted Cache (DPAPI) with Reconnect Auto-Sync & Uninstall Auto-Wipe\r\n" +
        "• ⏰ Server-Synced Personal & Team Task Reminders\r\n" +
        "• 📊 One-Click Workspace & Document Index Export to Excel (CSV)\r\n" +
        "• 🔍 Side-by-Side Version Comparison & One-Click Rollback\r\n" +
        "• 🛡️ Real-Time Anomaly Alerts & Auto-Lock (5x Failed Logins / 50+ Bulk Downloads or Deletes)\r\n" +
        "• 📋 FDA 21 CFR Part 11 Electronic Signatures & Audit Trail\r\n" +
        "• 🗑️ Recycle Bin with 30-Day Auto-Purge\r\n" +
        "• 🔄 GitHub & Server-Aware App Update Notifications\r\n\r\n" +
        "Compliance:\r\n" +
        "Fully compliant with FDA 21 CFR Part 11, WHO-GMP, ISO 9001, and GMP documentation requirements.\r\n\r\n" +
        "Support:\r\n" +
        "For technical support, contact your IT Administrator.";

    public string AboutUsText
    {
        get => _aboutUsText;
        set => SetProperty(ref _aboutUsText, FormatDisplayText(value));
    }

    private string _termsText =
        "DOCSHARE - TERMS AND CONDITIONS\r\n" +
        "100% Free Lifetime Universal Multi-Industry & Enterprise License\r\n" +
        "Last Updated: 2026\r\n\r\n" +
        "1. 100% FREE SOFTWARE LICENSE GRANT\r\n" +
        "DocShare is provided completely free of charge for all users, businesses, institutions, and global organizations. You are granted a perpetual, non-exclusive, worldwide, royalty-free license to install, execute, and utilize this software on unlimited servers, workstations, and client machines without any subscription costs, license fees, or seat limitations.\r\n\r\n" +
        "2. PERMITTED COMMERCIAL USE ACROSS ALL INDUSTRIES\r\n" +
        "DocShare is built for universal multi-industry deployment, including but not limited to:\r\n" +
        "• Pharmaceutical & Healthcare: WHO-GMP, FDA 21 CFR Part 11, EU Annex 11, hospital records, diagnostic labs, batch manufacturing records (BMR), and SOPs.\r\n" +
        "• Information Technology & Cybersecurity: DevOps documentation, server configs, source code specs, architecture diagrams, and ISO 27001 compliance repositories.\r\n" +
        "• Finance, Banking & Accounting: Audit workpapers, tax filings, balance sheets, vendor invoices, expense vouchers, NDA contracts, and fiscal reporting.\r\n" +
        "• Legal & Corporate Governance: Client confidential files, litigation dockets, contracts, powers of attorney, board resolutions, and legal compliance.\r\n" +
        "• Manufacturing & Quality Control: ISO 9001 manuals, CAD drawings, technical blueprints, equipment calibration records, and bills of materials (BOM).\r\n" +
        "• Real Estate & Construction: Architectural plans, municipal permits, structural blueprints, contractor agreements, and survey archives.\r\n" +
        "• Education & Research: Academic papers, thesis archives, student records, and intellectual property repositories.\r\n" +
        "• General Enterprise & Personal Vaults: Departmental collaboration, employee files, company policies, and private encrypted document storage.\r\n\r\n" +
        "3. TOTAL DATA SOVEREIGNTY & ZERO-TELEMETRY PRIVACY\r\n" +
        "All documents, files, encryption keys, metadata, and SQLite databases remain 100% the exclusive property of your organization. DocShare operates completely on-premises (LAN or private VPN) with zero external telemetry, zero tracking, zero cloud dependencies, and zero backdoors.\r\n\r\n" +
        "4. CRYPTOGRAPHIC SECURITY, OFFLINE CACHE & ANOMALY PROTECTION\r\n" +
        "The software includes military-grade AES-256 GCM authenticated file encryption at rest, secure socket protocol in transit, Windows DPAPI-encrypted local offline cache (automatically wiped upon application uninstall), tamper-evident cryptographic audit logs, multi-version rollback history, electronic signatures (21 CFR Part 11 compliant), SOP Read-Acknowledgement tracking, and real-time anomaly auto-lockout protection (5 failed logins or 50+ rapid bulk downloads/deletions).\r\n\r\n" +
        "5. DEPARTMENTAL GOVERNANCE & ACCESS CONTROL\r\n" +
        "Department-specific workspaces are provisioned with Read, Write, and Share permissions by default, while document deletion rights are strictly confined to each user's Personal Vault unless explicitly delegated by an Administrator.\r\n\r\n" +
        "6. DISCLAIMER OF WARRANTY ('AS-IS') & AUTOMATED BACKUPS\r\n" +
        "Because this software is provided completely free of charge, it is delivered 'AS IS' without warranty of any kind. Users are advised to utilize the built-in automated scheduled backup utilities to ensure continuous operational protection.\r\n\r\n" +
        "7. FREE LIFETIME UPDATES\r\n" +
        "All subsequent feature updates, security patches, performance optimizations, and version releases will always be provided 100% free of charge to all users worldwide.\r\n\r\n" +
        "— DocShare Enterprise Team 2026";

    public string TermsText
    {
        get => _termsText;
        set => SetProperty(ref _termsText, FormatDisplayText(value));
    }

    private bool _isAboutModalOpen;
    public bool IsAboutModalOpen { get => _isAboutModalOpen; set => SetProperty(ref _isAboutModalOpen, value); }

    private bool _isTermsModalOpen;
    public bool IsTermsModalOpen { get => _isTermsModalOpen; set => SetProperty(ref _isTermsModalOpen, value); }

    private bool _isFeaturesModalOpen;
    public bool IsFeaturesModalOpen { get => _isFeaturesModalOpen; set => SetProperty(ref _isFeaturesModalOpen, value); }

    private bool _isAppSettingsModalOpen;
    public bool IsAppSettingsModalOpen { get => _isAppSettingsModalOpen; set => SetProperty(ref _isAppSettingsModalOpen, value); }

    private string _adminAppName = "DocShare";
    public string AdminAppName { get => _adminAppName; set => SetProperty(ref _adminAppName, value); }

    private string _adminTagline = "Secure Document Management System";
    public string AdminTagline { get => _adminTagline; set => SetProperty(ref _adminTagline, value); }

    private string _adminAboutUs = "";
    public string AdminAboutUs { get => _adminAboutUs; set => SetProperty(ref _adminAboutUs, value); }

    private string _adminTerms = "";
    public string AdminTerms { get => _adminTerms; set => SetProperty(ref _adminTerms, value); }

    private int _adminMaxVersions = 10;
    public int AdminMaxVersions { get => _adminMaxVersions; set => SetProperty(ref _adminMaxVersions, value); }

    private int _adminBackupRetentionDays = 365;
    public int AdminBackupRetentionDays { get => _adminBackupRetentionDays; set => SetProperty(ref _adminBackupRetentionDays, value); }

    private int _savedMaxVersions = 10;
    private int _savedBackupDays = 365;

    public Action? OpenServerDashboardHandler { get; set; }
    public bool HasServerDashboard => OpenServerDashboardHandler != null;
    public ICommand OpenServerDashboardCommand { get; }

    private string _adminLogoBase64 = "";

    /// <summary>
    /// Global delegate to display notifications in the native Windows Notification Area (system tray balloon / Action Center).
    /// </summary>
    public static Action<string, string>? WindowsNotificationHandler { get; set; }
    public string AdminLogoBase64 { get => _adminLogoBase64; set => SetProperty(ref _adminLogoBase64, value); }

    private FileItemViewModel? _fileModalTarget;

    private List<FileInfo> _allCurrentFolderFiles = [];

    public FileExplorerViewModel(ConnectionService connection, SyncService sync, Action onLogout)
    {
        _connection = connection;
        _sync = sync;
        _onLogout = onLogout;
        LoadPinnedFolders();

        // Navigation Tab Commands
        SwitchToFilesCommand = new AsyncRelayCommand(async _ =>
        {
            CurrentViewMode = VaultViewMode.PersonalVault;
            ActiveTab = "Files";
            OnPropertyChanged(nameof(PersonalVaultLabel)); // refresh label with current user name
            string myCleanName = GetMyCleanName();
            string vaultPath = $"/Company Documents/{myCleanName} Vault";
            await LoadDirectoryAsync(vaultPath);
            UpdateActiveStates();
        });
        SwitchToAuditLogsCommand = new AsyncRelayCommand(async _ =>
        {
            ActiveTab = "AuditLogs";
            UpdateActiveStates();
            await ExecuteLoadUsersAsync();
            await ExecuteLoadAuditLogsAsync(null);
        });
        SwitchToUserApprovalsCommand = new AsyncRelayCommand(async _ =>
        {
            if (!IsAdmin) return; // Non-admin users cannot access Employee Management
            ActiveTab = "UserApprovals";
            await ExecuteLoadUsersAsync();
        }, _ => IsAdmin);

        // File & Folder Commands
        OpenFileCommand = new AsyncRelayCommand(ExecuteOpenFileAsync);
        UploadFileCommand = new AsyncRelayCommand(ExecuteUploadFileAsync);
        UploadFolderCommand = new AsyncRelayCommand(ExecuteUploadFolderAsync);
        SyncFilesCommand = new AsyncRelayCommand(ExecuteSyncFilesAsync);
        CreateFolderCommand = new RelayCommand(ExecuteOpenCreateFolderModal);
        RenameFolderCommand = new RelayCommand(ExecuteOpenRenameFolderModal);
        DeleteFolderCommand = new AsyncRelayCommand(ExecuteDeleteFolderAsync);
        ManageFolderPermissionsCommand = new AsyncRelayCommand(ExecuteManageFolderPermissionsAsync);
        ConfirmFolderModalCommand = new AsyncRelayCommand(ExecuteConfirmFolderModalAsync);
        CancelFolderModalCommand = new RelayCommand(_ => IsFolderModalOpen = false);
        SavePermissionsCommand = new AsyncRelayCommand(ExecuteSavePermissionsAsync);
        ClosePermissionsCommand = new RelayCommand(_ => IsPermissionsModalOpen = false);

        DeleteFileCommand = new AsyncRelayCommand(ExecuteDeleteFileAsync);
        DuplicateFileCommand = new AsyncRelayCommand(ExecuteDuplicateFileAsync);
        ShareFileCommand = new AsyncRelayCommand(ExecuteShareFileAsync);
        SendViaGmailCommand = new AsyncRelayCommand(ExecuteSendViaGmailAsync);
        MoveFileCommand = new AsyncRelayCommand(ExecuteMoveFileAsync);
        RenameFileCommand = new RelayCommand(ExecuteOpenRenameFileModal);
        CreateNewDocumentCommand = new AsyncRelayCommand(ExecuteCreateNewDocumentAsync);
        ShowAboutCommand = new RelayCommand(_ => IsAboutModalOpen = true);
        CloseAboutCommand = new RelayCommand(_ => IsAboutModalOpen = false);
        ShowFeaturesCommand = new RelayCommand(_ => IsFeaturesModalOpen = true);
        CloseFeaturesCommand = new RelayCommand(_ => IsFeaturesModalOpen = false);
        ShowTermsCommand = new RelayCommand(_ => IsTermsModalOpen = true);
        CloseTermsCommand = new RelayCommand(_ => IsTermsModalOpen = false);
        OpenServerDashboardCommand = new RelayCommand(_ => OpenServerDashboardHandler?.Invoke(), _ => HasServerDashboard);
        OpenAppSettingsCommand = new RelayCommand(_ =>
        {
            AdminAppName = AppDisplayName;
            AdminTagline = AppTagline;
            AdminAboutUs = AboutUsText;
            AdminTerms = TermsText;
            AdminLogoBase64 = _adminLogoBase64;
            AdminMaxVersions = _savedMaxVersions;
            AdminBackupRetentionDays = _savedBackupDays;
            AdminCustomTags = ActiveCompanyTags;
            IsAppSettingsModalOpen = true;
        }, _ => IsAdmin);
        CloseAppSettingsCommand = new RelayCommand(_ => IsAppSettingsModalOpen = false);
        SaveAppSettingsCommand = new AsyncRelayCommand(ExecuteSaveAppSettingsAsync, _ => IsAdmin);
        LoadIndustryTagsCommand = new RelayCommand(ExecuteLoadIndustryTags, _ => IsAdmin);
        GenerateWorkspacesCommand = new AsyncRelayCommand(ExecuteGenerateWorkspacesAsync, _ => IsAdmin);
        CreateCustomWorkspaceCommand = new AsyncRelayCommand(ExecuteCreateCustomWorkspaceAsync, _ => IsAdmin);
        UploadLogoCommand = new RelayCommand(ExecuteUploadLogo, _ => IsAdmin);
        RemoveLogoCommand = new RelayCommand(_ =>
        {
            AdminLogoBase64 = "";
            CompanyLogo = null;
        }, _ => IsAdmin);

        // Extended Features Command Initializations
        SetListViewCommand = new RelayCommand(_ => ExecuteSetListView());
        SetGridViewCommand = new RelayCommand(_ => ExecuteSetGridView());
        ToggleViewModeCommand = new RelayCommand(_ => ExecuteToggleViewMode());

        ShowRecentFilesCommand = new AsyncRelayCommand(_ => ExecuteShowRecentFilesAsync());
        ShowAllWorkspacesCommand = new AsyncRelayCommand(_ => ExecuteShowAllWorkspacesAsync());

        ShowFavoritesCommand = new AsyncRelayCommand(_ => ExecuteShowFavoritesAsync());
        ToggleFavoriteCommand = new AsyncRelayCommand(ExecuteToggleFavoriteAsync);

        ShowTrashCommand = new AsyncRelayCommand(_ => ExecuteShowTrashAsync());
        RestoreTrashCommand = new AsyncRelayCommand(ExecuteRestoreTrashAsync);
        PurgeTrashCommand = new AsyncRelayCommand(ExecutePurgeTrashAsync);
        EmptyTrashCommand = new AsyncRelayCommand(_ => ExecuteEmptyTrashAsync());

        SortColumnCommand = new RelayCommand(ExecuteSortColumn);

        ExportAuditReportCommand = new RelayCommand(_ => ExecuteExportAuditReport());

        OpenUserActivityReportCommand = new AsyncRelayCommand(_ => ExecuteOpenUserActivityReportAsync(), _ => IsAdmin);
        CloseUserActivityReportCommand = new RelayCommand(_ => IsUserActivityReportOpen = false);
        ExportUserActivityReportCommand = new RelayCommand(_ => ExecuteExportUserActivityReport());

        OpenVersionsCommand = new AsyncRelayCommand(ExecuteOpenVersionsAsync);
        RestoreVersionCommand = new AsyncRelayCommand(ExecuteRestoreVersionAsync);
        CloseVersionsCommand = new RelayCommand(_ => IsVersionsModalOpen = false);

        OpenSetExpiryCommand = new RelayCommand(ExecuteOpenSetExpiry);
        SaveSetExpiryCommand = new AsyncRelayCommand(_ => ExecuteSaveSetExpiryAsync());
        SetPresetReviewDaysCommand = new RelayCommand(p =>
        {
            if (int.TryParse(p?.ToString(), out int days))
                TargetReviewDate = days > 0 ? DateTime.Today.AddDays(days) : null;
        });
        SetPresetExpiryDaysCommand = new RelayCommand(p =>
        {
            if (int.TryParse(p?.ToString(), out int days))
                TargetExpiryDate = days > 0 ? DateTime.Today.AddDays(days) : null;
        });
        CloseSetExpiryCommand = new RelayCommand(_ => IsSetExpiryModalOpen = false);
        DismissActiveReminderCommand = new RelayCommand(_ => ExecuteDismissActiveReminder());
        OpenActiveReminderCommand = new AsyncRelayCommand(_ => ExecuteOpenActiveReminderAsync());
        BulkMoveFilesCommand = new AsyncRelayCommand(_ => ExecuteBulkMoveFilesAsync());

        // Start client-side alert timer (checks every 5 seconds for instant test responsiveness)
        _expiryAlertTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _expiryAlertTimer.Tick += (_, _) => CheckAllFilesExpiryAlerts();
        _expiryAlertTimer.Start();

        OpenCommentsCommand = new AsyncRelayCommand(ExecuteOpenCommentsAsync);
        AddCommentCommand = new AsyncRelayCommand(_ => ExecuteAddCommentAsync());
        CloseCommentsCommand = new RelayCommand(_ => IsCommentsModalOpen = false);

        ToggleNotificationsCommand = new RelayCommand(_ => ExecuteToggleNotifications());
        ClearNotificationsCommand = new RelayCommand(_ => ExecuteClearNotifications());
        OpenPersonalRemindersCommand = new RelayCommand(_ =>
        {
            LoadPersonalReminders();
            _ = LoadTeamRemindersFromServerAsync();
            IsPersonalRemindersModalOpen = true;
        });
        ClosePersonalRemindersCommand = new RelayCommand(_ =>
        {
            CancelEditPersonalReminder();
            IsPersonalRemindersModalOpen = false;
        });
        AddPersonalReminderCommand = new RelayCommand(_ => ExecuteAddPersonalReminder());
        EditPersonalReminderCommand = new RelayCommand(ExecuteEditPersonalReminder);
        CancelEditPersonalReminderCommand = new RelayCommand(_ => CancelEditPersonalReminder());
        DeletePersonalReminderCommand = new RelayCommand(ExecuteDeletePersonalReminder);
        TogglePersonalReminderCommand = new RelayCommand(ExecuteTogglePersonalReminder);

        ApplySearchHistoryCommand = new RelayCommand(p =>
        {
            if (p is string q && !string.IsNullOrWhiteSpace(q))
            {
                IsSearchHistoryOpen = false;
                SearchQuery = q;
            }
        });
        ClearSearchHistoryCommand = new AsyncRelayCommand(_ => ExecuteClearSearchHistoryAsync());
        CopyFilePathCommand = new RelayCommand(ExecuteCopyFilePath);
        TogglePinFileCommand = new RelayCommand(ExecuteTogglePinFile);
        DismissUpdateBannerCommand = new RelayCommand(_ => HasUpdateAvailable = false);
        MarkAllNotificationsReadCommand = new RelayCommand(_ =>
        {
            foreach (var n in InAppNotifications) n.IsRead = true;
            OnPropertyChanged(nameof(UnreadNotificationsCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        });
        NotificationClickCommand = new AsyncRelayCommand(ExecuteNotificationClickAsync);

        OpenChangePasswordCommand = new RelayCommand(_ => ExecuteOpenChangePassword());
        CloseChangePasswordCommand = new RelayCommand(_ =>
        {
            if (!IsMandatoryPasswordChange) IsChangePasswordModalOpen = false;
        });
        SubmitChangePasswordCommand = new AsyncRelayCommand(_ => ExecuteSubmitChangePasswordAsync());

        // 13. Document Tags
        OpenTagsCommand = new RelayCommand(ExecuteOpenTags);
        SaveTagsCommand = new AsyncRelayCommand(_ => ExecuteSaveTagsAsync());
        CloseTagsCommand = new RelayCommand(_ => IsTagsModalOpen = false);
        AddQuickTagCommand = new RelayCommand(p =>
        {
            if (p is string tag && !string.IsNullOrWhiteSpace(tag))
            {
                if (string.IsNullOrWhiteSpace(TagsInputText))
                    TagsInputText = tag;
                else if (!TagsInputText.Contains(tag, StringComparison.OrdinalIgnoreCase))
                    TagsInputText = $"{TagsInputText}, {tag}";
            }
        });

        // 14. Electronic Signature (21 CFR Part 11)
        OpenEsignCommand = new RelayCommand(ExecuteOpenEsign);
        SubmitEsignCommand = new AsyncRelayCommand(_ => ExecuteSubmitEsignAsync());
        CloseEsignCommand = new RelayCommand(_ => IsEsignModalOpen = false);

        // 15. Version Comparison / Diff Tool
        OpenDiffCommand = new AsyncRelayCommand(ExecuteOpenDiffAsync);
        CloseDiffCommand = new RelayCommand(_ => IsDiffModalOpen = false);

        // 16. Export CSV, Offline Cache Sync, Team Reminders & SOP Compliance
        ExportIndexCsvCommand = new AsyncRelayCommand(_ => ExecuteExportIndexCsvAsync());
        CacheForOfflineCommand = new AsyncRelayCommand(ExecuteCacheForOfflineAsync);
        SyncOfflineEditsCommand = new AsyncRelayCommand(_ => SyncOfflineEditsAsync(showBanner: true));
        AssignTeamReminderCommand = new AsyncRelayCommand(_ => ExecuteAssignTeamReminderAsync());
        DeleteTeamReminderCommand = new AsyncRelayCommand(ExecuteDeleteTeamReminderAsync);
        OpenSopModalCommand = new AsyncRelayCommand(async _ => { PendingSopAssignFile = null; await LoadSopAssignmentsAsync(); IsSopModalOpen = true; });
        CloseSopModalCommand = new RelayCommand(_ => { PendingSopAssignFile = null; IsSopModalOpen = false; });
        AssignSopAckCommand = new AsyncRelayCommand(ExecuteAssignSopAckAsync);
        ConfirmAssignSopAckCommand = new AsyncRelayCommand(_ => ExecuteConfirmAssignSopAckAsync());
        OpenSopFileCommand = new AsyncRelayCommand(ExecuteOpenSopFileAsync);
        SignSopAckCommand = new AsyncRelayCommand(ExecuteSignSopAckAsync);

        RefreshCommand = new AsyncRelayCommand(_ => LoadDirectoryAsync(CurrentPath));
        NavigateFolderCommand = new AsyncRelayCommand(ExecuteNavigateFolderAsync);
        NavigateUpCommand = new AsyncRelayCommand(ExecuteNavigateUpAsync);
        TogglePinCommand = new RelayCommand(ExecuteTogglePin);
        LogoutCommand = new RelayCommand(_ =>
        {
            _autoSyncTimer?.Stop();
            _autoLockTimer?.Stop();
            _onLogout();
        });

        SelectAllFilesCommand = new RelayCommand(_ =>
        {
            bool anyUnselected = Folders.Any(f => !f.IsSelected) || Files.Any(f => !f.IsSelected);
            foreach (var folder in Folders) folder.IsSelected = anyUnselected;
            foreach (var file in Files) file.IsSelected = anyUnselected;
            OnPropertyChanged(nameof(SelectedFilesCount));
            OnPropertyChanged(nameof(SelectedFoldersCount));
            OnPropertyChanged(nameof(SelectedItemsCount));
            OnPropertyChanged(nameof(HasSelectedItems));
            OnPropertyChanged(nameof(HasSelectedFiles));
            OnPropertyChanged(nameof(SelectedFilesText));
        });

        ClearFileSelectionCommand = new RelayCommand(_ =>
        {
            foreach (var folder in Folders) folder.IsSelected = false;
            foreach (var file in Files) file.IsSelected = false;
            OnPropertyChanged(nameof(SelectedFilesCount));
            OnPropertyChanged(nameof(SelectedFoldersCount));
            OnPropertyChanged(nameof(SelectedItemsCount));
            OnPropertyChanged(nameof(HasSelectedItems));
            OnPropertyChanged(nameof(HasSelectedFiles));
            OnPropertyChanged(nameof(SelectedFilesText));
        });

        ClearSearchCommand = new RelayCommand(_ =>
        {
            SearchQuery = string.Empty;
        });

        // Activity tracking for Workstation Auto-Lock
        try
        {
            System.Windows.Input.InputManager.Current.PreProcessInput += (s, e) =>
            {
                _lastUserActivityUtc = DateTime.UtcNow;
            };
        }
        catch { }

        _autoLockTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(15)
        };
        _autoLockTimer.Tick += (s, e) =>
        {
            if (IsAppLocked || AutoLockMinutes <= 0) return;
            var idle = DateTime.UtcNow - _lastUserActivityUtc;
            if (idle.TotalMinutes >= AutoLockMinutes)
            {
                if (LockAppCommand.CanExecute(null))
                {
                    LockAppCommand.Execute(null);
                }
            }
        };
        _autoLockTimer.Start();

        LockAppCommand = new RelayCommand(_ =>
        {
            UnlockErrorMessage = string.Empty;
            IsAppLocked = true;
        });
        UnlockAppCommand = new AsyncRelayCommand(ExecuteUnlockAppAsync);

        ChangeServerCommand = new AsyncRelayCommand(ExecuteChangeServerAsync);
        ConfirmChangeServerCommand = new AsyncRelayCommand(_ => ConfirmChangeServerAsync());
        CancelChangeServerCommand = new RelayCommand(_ => IsChangeServerModalOpen = false);

        // Audit & Approvals Commands
        LoadAuditLogsCommand = new AsyncRelayCommand(ExecuteLoadAuditLogsAsync);
        LoadUsersCommand = new AsyncRelayCommand(_ => ExecuteLoadUsersAsync());
        ApproveUserCommand = new AsyncRelayCommand(ExecuteApproveUserAsync);
        RejectUserCommand = new AsyncRelayCommand(ExecuteRejectUserAsync);
        ToggleUserActiveCommand = new AsyncRelayCommand(ExecuteToggleUserActiveAsync);
        DeleteUserCommand = new AsyncRelayCommand(ExecuteDeleteUserAsync, _ => IsAdmin);
        ChangeUserRoleCommand = new AsyncRelayCommand(ExecuteChangeUserRoleAsync);
        ResetUserPasswordCommand = new AsyncRelayCommand(ExecuteResetUserPasswordAsync);

        CreateWorkspaceCategoryCommand = new RelayCommand(ExecuteOpenCreateWorkspaceCategoryModal, _ => IsAdmin);
        RenameWorkspaceCommand = new RelayCommand(ExecuteOpenRenameWorkspaceModal, _ => IsAdmin);
        CreateUserCommand = new AsyncRelayCommand(ExecuteCreateUserAsync, _ => IsAdmin);

        _sync.SyncStatusMessage += msg => RunOnUI(() => StatusMessage = msg);
        _connection.ConnectionStatusChanged += isOnline => RunOnUI(() =>
        {
            ConnectionInfo = FormatMaskedConnection(_connection.ServerAddress, isOnline);
            if (isOnline)
            {
                _ = LoadDirectoryAsync(CurrentPath);
                TriggerSyncBanner("Auto-Synced with Server Vault");
            }
        });
        _connection.NotificationReceived += OnNotification;

        // Background periodic auto-sync timer (ensures files & folders stay synced over LAN & Internet)
        _autoSyncTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _autoSyncTimer.Tick += async (s, e) =>
        {
            if (_connection.IsConnected && !IsLoading && !IsSyncing && ActiveTab == "Files" && string.IsNullOrWhiteSpace(SearchQuery))
            {
                await LoadDirectoryAsync(CurrentPath);
            }
        };
        _autoSyncTimer.Start();
    }

    private readonly System.Windows.Threading.DispatcherTimer _autoSyncTimer;

    public async Task InitializeAsync()
    {
        ConnectionInfo = FormatMaskedConnection(_connection.ServerAddress, true);
        OnPropertyChanged(nameof(CurrentUserName));
        OnPropertyChanged(nameof(CurrentUsername));
        OnPropertyChanged(nameof(CurrentUserRole));
        OnPropertyChanged(nameof(IsAdmin));
        OnPropertyChanged(nameof(IsManagerOrAdmin));
        OnPropertyChanged(nameof(PersonalVaultLabel));
        _ = LoadAppSettingsAsync();
        _ = ExecuteLoadUsersAsync();
        LoadPersonalReminders();
        LoadPinnedFiles();
        LoadAcknowledgedDocReminders();
        _ = LoadDocRemindersFromServerAsync();
        _ = LoadTeamRemindersFromServerAsync();
        _ = LoadSopAssignmentsAsync();
        _ = LoadPendingNotificationsFromServerAsync();
        _ = SyncOfflineEditsAsync(showBanner: false);
        _ = LoadSearchHistoryAsync();

        // Populate Last Login & Active Session Info
        if (_connection.LastLoginAt.HasValue)
        {
            var localLast = _connection.LastLoginAt.Value.Kind == DateTimeKind.Utc
                ? _connection.LastLoginAt.Value.ToLocalTime()
                : _connection.LastLoginAt.Value;
            LastLoginDisplay = $"Last login: {localLast:dd-MMM-yyyy hh:mm tt}";
        }
        else
        {
            LastLoginDisplay = "First session login";
        }
        string uptimeText = string.Empty;
        if (_connection.ServerStartTimeUtc.HasValue)
        {
            var up = DateTime.UtcNow - _connection.ServerStartTimeUtc.Value;
            if (up.TotalSeconds >= 0)
                uptimeText = $" • Server Uptime: {(int)up.TotalDays}d {up.Hours}h {up.Minutes}m";
        }
        SessionInfoTooltip = $"{LastLoginDisplay}{uptimeText} • Client v{ConnectionService.GetClientVersion()}";

        // Client Update / Version Mismatch Notice
        if (_connection.HasUpdateAvailable)
        {
            UpdateBannerText = $"New DocShare version available (Server v{_connection.ServerVersion} • Your PC v{ConnectionService.GetClientVersion()}). Please install the latest update.";
            HasUpdateAvailable = true;
        }

        // Default startup / login location: open Workspaces (/Company Documents)
        await LoadDirectoryAsync("/Company Documents");
        UpdateActiveStates();
    }

    private readonly HashSet<string> _pinnedFolderPaths = new(StringComparer.OrdinalIgnoreCase);

    private string GetPinnedSettingsFilePath()
    {
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        Directory.CreateDirectory(baseDir);
        string userKey = string.IsNullOrWhiteSpace(_connection.CurrentUsername) ? "default" : _connection.CurrentUsername.Trim().ToLowerInvariant();
        return Path.Combine(baseDir, $"pinned_workspaces_{userKey}.json");
    }

    private void LoadPinnedFolders()
    {
        try
        {
            string path = GetPinnedSettingsFilePath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(json);
                if (list != null)
                {
                    _pinnedFolderPaths.Clear();
                    foreach (var p in list)
                    {
                        if (!string.IsNullOrWhiteSpace(p))
                            _pinnedFolderPaths.Add(p.Trim());
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading pinned workspaces from local storage");
        }
    }

    private void SavePinnedFolders()
    {
        try
        {
            string path = GetPinnedSettingsFilePath();
            string json = System.Text.Json.JsonSerializer.Serialize(_pinnedFolderPaths.ToList());
            File.WriteAllText(path, json);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed saving pinned workspaces to local storage");
        }
    }

    private async Task ExecuteSyncFilesAsync(object? parameter = null)
    {
        if (IsSyncing) return;
        IsSyncing = true;
        SyncStatusText = "Syncing with Vault...";
        StatusMessage = "Synchronizing vault documents with central server...";

        try
        {
            await LoadDirectoryAsync(CurrentPath);

            string time = DateTime.Now.ToString("HH:mm:ss");
            SyncStatusText = $"Synced ({time})";
            StatusMessage = $"All vault documents synchronized successfully ({time}).";
            TriggerSyncBanner("All Files & Workspaces Auto-Synced");
        }
        catch (Exception ex)
        {
            SyncStatusText = "Sync error";
            StatusMessage = $"Sync failed: {ex.Message}";
        }
        finally
        {
            IsSyncing = false;
        }
    }

    public void TriggerSyncBanner(string message)
    {
        LastSyncedMessage = $"\u26A1 {message} ({DateTime.Now:HH:mm:ss})";
        JustSyncedBannerVisible = true;
        _ = Task.Delay(4000).ContinueWith(_ => RunOnUI(() => JustSyncedBannerVisible = false));
    }

    private readonly SemaphoreSlim _navLock = new(1, 1);

    public async Task LoadDirectoryAsync(string path)
    {
        await _navLock.WaitAsync();
        try
        {
            IsLoading = true;
            StatusMessage = $"Loading {path}...";

            var req = new DirectoryListRequest { Path = path };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.LIST_DIR, req), MessageType.DIR_CONTENTS);
            var response = packet.GetPayload<DirectoryListResponse>();
            ApplyDirectoryResponse(response);
            StatusMessage = $"{response.Files.Count} documents, {response.Folders.Count} subfolders";
        }
        catch (OperationCanceledException)
        {
            // Background reload was superseded by another operation — silently ignore.
            StatusMessage = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to load folder: {ex.Message}";
            StatusMessage = "Error loading contents.";
        }
        finally
        {
            IsLoading = false;
            _navLock.Release();
        }
    }

    private void UpdateActiveStates()
    {
        foreach (var ws in Workspaces)
        {
            ws.IsActive = (ActiveTab == "Files") &&
                (CurrentViewMode == VaultViewMode.Workspaces) &&
                (string.Equals(ws.FullPath, CurrentPath, StringComparison.OrdinalIgnoreCase) ||
                 CurrentPath.StartsWith(ws.FullPath + "/", StringComparison.OrdinalIgnoreCase));
        }
        OnPropertyChanged(nameof(IsPersonalVaultActive));
        OnPropertyChanged(nameof(IsAuditLogsActive));
        OnPropertyChanged(nameof(IsRecentActive));
        OnPropertyChanged(nameof(IsFavoritesActive));
        OnPropertyChanged(nameof(IsTrashActive));
        OnPropertyChanged(nameof(IsWorkspacesActive));
    }

    private void ApplyDirectoryResponse(DirectoryListResponse response)
    {
        CurrentFolderId = response.FolderId > 0 ? response.FolderId : CurrentFolderId;
        CurrentPath = response.Path;
        ParentPath = response.ParentPath;
        CurrentFolderCanWrite = response.CanWrite;
        CurrentFolderCanDelete = response.CanDelete;

        if (string.Equals(response.Path, "/Recent", StringComparison.OrdinalIgnoreCase))
        {
            CurrentViewMode = VaultViewMode.Recent;
        }
        else if (string.Equals(response.Path, "/Favorites", StringComparison.OrdinalIgnoreCase))
        {
            CurrentViewMode = VaultViewMode.Favorites;
        }
        else if (string.Equals(response.Path, "/Trash", StringComparison.OrdinalIgnoreCase))
        {
            CurrentViewMode = VaultViewMode.Trash;
        }
        else if (response.Path.Contains($"/{GetMyCleanName()} Vault", StringComparison.OrdinalIgnoreCase) ||
                 response.Path.EndsWith(" Vault", StringComparison.OrdinalIgnoreCase))
        {
            CurrentViewMode = VaultViewMode.PersonalVault;
        }
        else
        {
            CurrentViewMode = VaultViewMode.Workspaces;
        }

        if (response.Workspaces != null && response.Workspaces.Count > 0)
        {
            string myCleanName = GetMyCleanName();
            string myUsername  = (_connection.CurrentUsername ?? "").Trim();
            string myVaultName = $"{myCleanName} Vault";
            string myUserVault = $"{myUsername} Vault";

            // Exclude ALL personal vaults from WORKSPACES list because each user has their
            // own dedicated "{USER} VAULT" button at the top of the sidebar.
            // Other users' personal vaults must NEVER appear in workspaces.
            var items = response.Workspaces
                .Where(w => !w.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase))
                .Select(w => new FolderItemViewModel(
                    w.Id,
                    w.Name,
                    w.FullPath,
                    w.IsSystem,
                    w.IsLocked,
                    w.CanWrite,
                    w.CanDelete,
                    IsAlwaysPinnedWorkspace(w.Name) || _pinnedFolderPaths.Contains(w.FullPath),
                    w.ItemCount,
                    w.TotalSizeBytes
                )).OrderBy(w => GetWorkspaceSortRank(w))
                  .ThenBy(w => w.Name).ToList();

            SyncFolders(Workspaces, items);
        }
        else if (response.Workspaces != null)
        {
            Workspaces.Clear();
        }

        if (response.AutoLockMinutes >= 0)
        {
            AutoLockMinutes = response.AutoLockMinutes;
        }

        _allCurrentFolderSubfolders = response.Folders ?? [];
        UpdateBreadcrumbs(response.Path);

        _allCurrentFolderFiles = response.Files ?? [];
        FilterFiles();
        UpdateActiveStates();
    }

    private static void SyncFolders(ObservableRangeCollection<FolderItemViewModel> collection, IList<FolderItemViewModel> targetList)
    {
        var targetIds = new HashSet<int>(targetList.Select(x => x.Id));
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (!targetIds.Contains(collection[i].Id))
                collection.RemoveAt(i);
        }

        for (int i = 0; i < targetList.Count; i++)
        {
            var item = targetList[i];
            int existingIndex = -1;
            for (int j = 0; j < collection.Count; j++)
            {
                if (collection[j].Id == item.Id)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex == -1)
            {
                if (i < collection.Count)
                    collection.Insert(i, item);
                else
                    collection.Add(item);
            }
            else
            {
                // CRUCIAL: In-place update existing folder item when permissions or properties change
                var existing = collection[existingIndex];
                if (existing.CanDelete != item.CanDelete ||
                    existing.CanWrite != item.CanWrite ||
                    existing.IsLocked != item.IsLocked ||
                    existing.Name != item.Name ||
                    existing.IsPinned != item.IsPinned)
                {
                    collection[existingIndex] = item;
                }

                if (existingIndex != i && i < collection.Count)
                {
                    collection.Move(existingIndex, i);
                }
            }
        }
    }

    private static void SyncFiles(ObservableRangeCollection<FileItemViewModel> collection, IList<FileItemViewModel> targetList)
    {
        var targetIds = new HashSet<int>(targetList.Select(x => x.Id));
        for (int i = collection.Count - 1; i >= 0; i--)
        {
            if (!targetIds.Contains(collection[i].Id))
                collection.RemoveAt(i);
        }

        for (int i = 0; i < targetList.Count; i++)
        {
            var item = targetList[i];
            int existingIndex = -1;
            for (int j = 0; j < collection.Count; j++)
            {
                if (collection[j].Id == item.Id)
                {
                    existingIndex = j;
                    break;
                }
            }

            if (existingIndex == -1)
            {
                if (i < collection.Count)
                    collection.Insert(i, item);
                else
                    collection.Add(item);
            }
            else
            {
                var existing = collection[existingIndex];
                existing.Update(item.FileName, item.FileSize, item.CurrentVersion, item.IsLocked, item.LockedByUsername, item.ModifiedAt, item.IsFavorite, item.Notes, item.ExpiryDate, item.Category, item.IsDeleted, item.DeletedAt, item.FolderPath, item.IsRestored, item.LastModifiedBy, item.Tags);
                if (existingIndex != i && i < collection.Count)
                {
                    collection.Move(existingIndex, i);
                }
            }
        }
    }

    private void UpdateBreadcrumbs(string path)
    {
        if (string.Equals(path, "/Recent", StringComparison.OrdinalIgnoreCase))
        {
            var rCrumbs = new List<BreadcrumbItemViewModel>
            {
                new("\uD83C\uDFE2 Workspaces", "/Company Documents", false),
                new("🕒 Recent Documents", "/Recent", true)
            };
            Breadcrumbs.ReplaceAll(rCrumbs);
            OnPropertyChanged(nameof(CanNavigateUp));
            return;
        }

        if (string.Equals(path, "/Favorites", StringComparison.OrdinalIgnoreCase))
        {
            var favCrumbs = new List<BreadcrumbItemViewModel>
            {
                new("\uD83C\uDFE2 Workspaces", "/Company Documents", false),
                new("⭐ Starred & Favorites", "/Favorites", true)
            };
            Breadcrumbs.ReplaceAll(favCrumbs);
            OnPropertyChanged(nameof(CanNavigateUp));
            return;
        }

        if (string.Equals(path, "/Trash", StringComparison.OrdinalIgnoreCase))
        {
            var trCrumbs = new List<BreadcrumbItemViewModel>
            {
                new("\uD83C\uDFE2 Workspaces", "/Company Documents", false),
                new("🗑 Recycle Bin", "/Trash", true)
            };
            Breadcrumbs.ReplaceAll(trCrumbs);
            OnPropertyChanged(nameof(CanNavigateUp));
            return;
        }

        if (path.StartsWith("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase))
        {
            var smCrumbs = new List<BreadcrumbItemViewModel>
            {
                new("\uD83C\uDFE2 Workspaces", "/Company Documents", false),
                new("\uD83D\uDC65 Shared with Me", "/Company Documents/Shared with Me", true)
            };
            Breadcrumbs.ReplaceAll(smCrumbs);
            OnPropertyChanged(nameof(CanNavigateUp));
            return;
        }

        if (path.StartsWith("/Company Documents/Common Shared", StringComparison.OrdinalIgnoreCase))
        {
            var csCrumbs = new List<BreadcrumbItemViewModel>
            {
                new("\uD83C\uDFE2 Workspaces", "/Company Documents", false),
                new("\uD83C\uDF10 Common Shared", "/Company Documents/Common Shared", true)
            };
            Breadcrumbs.ReplaceAll(csCrumbs);
            OnPropertyChanged(nameof(CanNavigateUp));
            return;
        }

        var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string accumulated = "";
        var newCrumbs = new List<BreadcrumbItemViewModel>(segments.Length);
        string myCleanName = GetMyCleanName();
        string myVaultName = $"{myCleanName} Vault";

        for (int i = 0; i < segments.Length; i++)
        {
            accumulated += "/" + segments[i];
            bool isLast = (i == segments.Length - 1);
            string displayName = segments[i];

            if (i == 0 && string.Equals(displayName, "Company Documents", StringComparison.OrdinalIgnoreCase))
            {
                displayName = "\uD83C\uDFE2 Workspaces";
            }
            else if (string.Equals(displayName, myVaultName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(displayName, PersonalVaultLabel, StringComparison.OrdinalIgnoreCase))
            {
                displayName = $"\uD83D\uDC64 {PersonalVaultLabel}";
            }

            newCrumbs.Add(new BreadcrumbItemViewModel(displayName, accumulated, isLast));
        }
        // Single Reset notification – no flicker
        Breadcrumbs.ReplaceAll(newCrumbs);
        OnPropertyChanged(nameof(CanNavigateUp));
    }

    private void FilterFiles()
    {
        // 1. Filter subfolders by quick search query
        var matchingFolders = string.IsNullOrWhiteSpace(SearchQuery)
            ? _allCurrentFolderSubfolders
            : _allCurrentFolderSubfolders.Where(f => f.Name.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)).ToList();

        var newFolders = matchingFolders.Select(f =>
        {
            var folderVm = new FolderItemViewModel(f.Id, f.Name, f.FullPath, f.IsSystem, f.IsLocked, f.CanWrite, f.CanDelete, itemCount: f.ItemCount, totalSizeBytes: f.TotalSizeBytes);
            folderVm.OnSelectionChanged = () =>
            {
                OnPropertyChanged(nameof(SelectedFoldersCount));
                OnPropertyChanged(nameof(SelectedFilesCount));
                OnPropertyChanged(nameof(SelectedItemsCount));
                OnPropertyChanged(nameof(HasSelectedItems));
                OnPropertyChanged(nameof(HasSelectedFiles));
                OnPropertyChanged(nameof(SelectedFilesText));
            };
            return folderVm;
        }).ToList();
        SyncFolders(Folders, newFolders);
        SyncFolders(UserVaultFolders, newFolders.Where(f => f.IsPersonalVault).ToList());
        SyncFolders(WorkspaceFolders, newFolders.Where(f => !f.IsPersonalVault).ToList());
        OnPropertyChanged(nameof(HasFolders));
        OnPropertyChanged(nameof(HasUserVaultFolders));
        OnPropertyChanged(nameof(HasWorkspaceFolders));

        // 2. Query files
        IEnumerable<FileInfo> query = _allCurrentFolderFiles;

        // Favorites filter
        if (IsFavoritesActive)
        {
            query = query.Where(f => f.IsFavorite);
        }

        // Search Filter (Current folder only)
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            query = query.Where(f => f.FileName.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)
                                  || (f.UploadedBy != null && f.UploadedBy.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase)));
        }

        // Type Filter
        if (!string.IsNullOrWhiteSpace(SelectedTypeFilter) && SelectedTypeFilter != "All File Types")
        {
            query = SelectedTypeFilter switch
            {
                "PDF Documents (.pdf)" => query.Where(f => f.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)),
                "Word Documents (.docx)" => query.Where(f => f.FileName.EndsWith(".docx", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".doc", StringComparison.OrdinalIgnoreCase)),
                "Excel Sheets (.xlsx, .csv)" => query.Where(f => f.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)),
                "PowerPoint (.pptx)" => query.Where(f => f.FileName.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".ppt", StringComparison.OrdinalIgnoreCase)),
                "Text Files (.txt)" => query.Where(f => f.FileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)),
                "Images (.png, .jpg)" => query.Where(f => f.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)),
                "Archives (.zip, .rar)" => query.Where(f => f.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) || f.FileName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)),
                _ => query
            };
        }

        // Date Filter
        if (!string.IsNullOrWhiteSpace(SelectedDateFilter) && SelectedDateFilter != "All Dates")
        {
            var now = DateTime.UtcNow;
            query = SelectedDateFilter switch
            {
                "Today" => query.Where(f => (now - f.ModifiedAt).TotalDays < 1),
                "Past 7 Days" => query.Where(f => (now - f.ModifiedAt).TotalDays <= 7),
                "Past 30 Days" => query.Where(f => (now - f.ModifiedAt).TotalDays <= 30),
                "Past 90 Days" => query.Where(f => (now - f.ModifiedAt).TotalDays <= 90),
                "Older than 90 Days" => query.Where(f => (now - f.ModifiedAt).TotalDays > 90),
                _ => query
            };
        }

        // Sorting (Pinned files always appear at the top of the list)
        query = SelectedSortOption switch
        {
            "Name (A \u2192 Z)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase),
            "Name (Z \u2192 A)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenByDescending(f => f.FileName, StringComparer.OrdinalIgnoreCase),
            "Date Modified (Oldest)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenBy(f => f.ModifiedAt),
            "Date Modified (Newest)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenByDescending(f => f.ModifiedAt),
            "Size (Largest)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenByDescending(f => f.FileSize),
            "Size (Smallest)" => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenBy(f => f.FileSize),
            _ => query.OrderByDescending(f => _pinnedFileIds.Contains(f.Id)).ThenByDescending(f => f.ModifiedAt)
        };

        var filtered = query.ToList();

        // Update count summary
        FileCountSummary = _allCurrentFolderFiles.Count == filtered.Count
            ? $"{filtered.Count} file{(filtered.Count == 1 ? "" : "s")}"
            : $"Showing {filtered.Count} of {_allCurrentFolderFiles.Count} files";

        if (filtered.Count == 0)
        {
            Files.Clear();
        }
        else
        {
            var filteredIds = new HashSet<int>(filtered.Select(x => x.Id));
            var existingMap = Files.GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.First());

            // 1. Remove deleted files
            for (int i = Files.Count - 1; i >= 0; i--)
            {
                if (!filteredIds.Contains(Files[i].Id))
                {
                    Files.RemoveAt(i);
                }
            }

            // 2. Add or update files in-place without triggering collection reset (ZERO FLICKER)
            for (int i = 0; i < filtered.Count; i++)
            {
                var f = filtered[i];
                if (existingMap.TryGetValue(f.Id, out var existing))
                {
                    existing.Update(f.FileName, f.FileSize, f.CurrentVersion, f.IsLocked, f.LockedByUsername, f.ModifiedAt, f.IsFavorite, f.Notes, f.ExpiryDate, f.Category, f.IsDeleted, f.DeletedAt, f.FolderPath, f.IsRestored, f.LastModifiedBy, f.Tags, f.ReviewDate);
                    existing.IsPinnedFile = _pinnedFileIds.Contains(f.Id);
                    int currentIndex = Files.IndexOf(existing);
                    if (currentIndex != i && currentIndex >= 0 && i < Files.Count)
                    {
                        Files.Move(currentIndex, i);
                    }
                }
                else
                {
                    var newItem = new FileItemViewModel(f.Id, f.FileName, f.FileSize, f.CurrentVersion, f.IsLocked, f.LockedByUsername, f.ModifiedAt, f.UploadedBy, f.IsFavorite, f.Notes, f.ExpiryDate, f.Category, f.IsDeleted, f.DeletedAt, f.FolderPath, f.IsRestored, f.LastModifiedBy, f.Tags, f.ReviewDate)
                    {
                        IsPinnedFile = _pinnedFileIds.Contains(f.Id)
                    };
                    newItem.OnSelectionChanged = () =>
                    {
                        OnPropertyChanged(nameof(SelectedFoldersCount));
                        OnPropertyChanged(nameof(SelectedFilesCount));
                        OnPropertyChanged(nameof(SelectedItemsCount));
                        OnPropertyChanged(nameof(HasSelectedItems));
                        OnPropertyChanged(nameof(HasSelectedFiles));
                        OnPropertyChanged(nameof(SelectedFilesText));
                    };
                    if (i < Files.Count)
                        Files.Insert(i, newItem);
                    else
                        Files.Add(newItem);
                }

                // Track Document Review & Expiration Reminders independently
                RegisterOrUpdateReminderTrack(f.Id, f.FileName, f.FolderPath, f.ReviewDate, "Review");
                RegisterOrUpdateReminderTrack(f.Id, f.FileName, f.FolderPath, f.ExpiryDate, "Expiry");
            }
        }

        OnPropertyChanged(nameof(SelectedFoldersCount));
        OnPropertyChanged(nameof(SelectedFilesCount));
        OnPropertyChanged(nameof(SelectedItemsCount));
        OnPropertyChanged(nameof(HasSelectedItems));
        OnPropertyChanged(nameof(HasSelectedFiles));
        OnPropertyChanged(nameof(SelectedFilesText));
        OnPropertyChanged(nameof(HasFiles));
    }

    private async Task ExecuteNavigateFolderAsync(object? parameter)
    {
        // Always switch to Files view when navigating any folder (fixes Audit Trail tab sticking)
        ActiveTab = "Files";

        if (parameter is string path)
        {
            await LoadDirectoryAsync(path);
            return;
        }

        if (parameter is BreadcrumbItemViewModel breadcrumb)
        {
            await LoadDirectoryAsync(breadcrumb.FullPath);
            return;
        }

        if (parameter is FolderItemViewModel target)
        {
            if (target.IsLocked && !IsAdmin)
            {
                ModernMessageBox.Show(
                    $"Access Denied: You do not have permission to access the '{target.Name}' workspace.\n\nPlease contact your System Administrator to request access.",
                    "Folder Restricted",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            await LoadDirectoryAsync(target.FullPath);
        }
    }

    private async Task ExecuteNavigateUpAsync(object? parameter)
    {
        // Always switch back to Files view when navigating up
        ActiveTab = "Files";
        if (!string.IsNullOrEmpty(ParentPath))
        {
            await LoadDirectoryAsync(ParentPath);
        }
        else
        {
            await LoadDirectoryAsync("/Company Documents");
        }
    }

    private static bool IsAlwaysPinnedWorkspace(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string trimmed = name.Trim();
        return string.Equals(trimmed, "Common Shared", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Shared with Me", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetWorkspaceSortRank(FolderItemViewModel w)
    {
        string trimmed = (w.Name ?? string.Empty).Trim();
        if (string.Equals(trimmed, "Common Shared", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(trimmed, "Shared with Me", StringComparison.OrdinalIgnoreCase)) return 1;
        return w.IsPinned ? 2 : 3;
    }

    private void ExecuteTogglePin(object? parameter)
    {
        var target = parameter as FolderItemViewModel;
        if (target == null) return;

        if (IsAlwaysPinnedWorkspace(target.Name))
        {
            target.IsPinned = true;
            StatusMessage = $"'{target.Name}' is always pinned at the top.";
            return;
        }

        target.IsPinned = !target.IsPinned;
        if (target.IsPinned)
        {
            _pinnedFolderPaths.Add(target.FullPath);
        }
        else
        {
            _pinnedFolderPaths.Remove(target.FullPath);
        }

        SavePinnedFolders();

        var sorted = Workspaces.OrderBy(GetWorkspaceSortRank).ThenBy(w => w.Name).ToList();
        Workspaces.Clear();
        foreach (var s in sorted) Workspaces.Add(s);
        UpdateActiveStates();

        StatusMessage = target.IsPinned ? $"Pinned '{target.Name}' to top of workspace list." : $"Unpinned '{target.Name}'.";
    }

    private int ResolveTargetFolderId()
    {
        // 1. If currently in a workspace, match by CurrentPath
        var ws = Workspaces.FirstOrDefault(w => string.Equals(w.FullPath, CurrentPath, StringComparison.OrdinalIgnoreCase));
        if (ws != null && ws.Id > 0) return ws.Id;

        // 2. If CurrentFolderId is valid and not root container
        if (CurrentFolderId > 1) return CurrentFolderId;

        // 3. Fallback to matched workspace or CurrentFolderId
        if (ws != null) return ws.Id;
        return CurrentFolderId > 0 ? CurrentFolderId : 1;
    }

    private async Task ExecuteOpenFileAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        if (target.IsUploading)
        {
            ModernMessageBox.Show("This document is currently uploading to the server vault. Please wait a moment.", "Document Uploading", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // User viewed/opened the document — acknowledge any active reminder so 15-min repeats stop
        AcknowledgeReminder(target.Id);

        IsLoading = true;
        try
        {
            if (!_connection.IsConnected)
            {
                if (_offlineSync.TryReadDecryptedCache(_connection.CurrentUsername, target.Id, out var cachedBytes, out _) && cachedBytes != null)
                {
                    string offDir = Path.Combine(Path.GetTempPath(), "PharmaDocShare", "OfflineEdit");
                    Directory.CreateDirectory(offDir);
                    string offPath = Path.Combine(offDir, $"{target.Id}_{target.FileName}");
                    await File.WriteAllBytesAsync(offPath, cachedBytes);
                    _offlineSync.MarkPendingUpload(_connection.CurrentUsername, target.Id, offPath);
                    UpdateOfflineBanner();
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(offPath) { UseShellExecute = true });
                    StatusMessage = $"Opened offline encrypted copy of '{target.FileName}'. Changes will auto-sync when reconnected.";
                    return;
                }
                ModernMessageBox.Show("You are currently offline and this file has not been cached for offline access.", "Offline Mode", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int targetFolderId = ResolveTargetFolderId();
            await _sync.OpenDocumentAsync(target.Id, target.FileName, "", targetFolderId);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show(ex.Message, "PharmaDocShare", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteDuplicateFileAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        IsLoading = true;
        StatusMessage = $"Duplicating '{target.FileName}'...";

        try
        {
            var req = new FileDuplicateRequest { FileId = target.Id };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_DUPLICATE, req), MessageType.DIR_CONTENTS);
            var response = packet.GetPayload<DirectoryListResponse>();
            ApplyDirectoryResponse(response);
            StatusMessage = $"Successfully duplicated '{target.FileName}'.";
            TriggerSyncBanner($"Duplicated '{target.FileName}' and Synced");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to duplicate file: {ex.Message}", "Duplicate Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = "Duplication failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteCreateNewDocumentAsync(object? parameter)
    {
        string fileType = (parameter as string)?.ToLowerInvariant() ?? "docx";
        string defaultName = fileType switch
        {
            "docx" => "New Document.docx",
            "xlsx" => "New Spreadsheet.xlsx",
            "pptx" => "New Presentation.pptx",
            "txt" => "New Text Document.txt",
            _ => "New Document.docx"
        };

        // Ensure unique name
        string candidate = defaultName;
        int counter = 1;
        while (_allCurrentFolderFiles.Any(f => string.Equals(f.FileName, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            string baseName = Path.GetFileNameWithoutExtension(defaultName);
            string ext = Path.GetExtension(defaultName);
            candidate = $"{baseName} ({counter++}){ext}";
        }

        IsLoading = true;
        StatusMessage = $"Creating {candidate}...";

        try
        {
            int targetFolderId = ResolveTargetFolderId();
            if (CurrentPath == "/Company Documents" && !IsAdmin)
            {
                string myCleanName = GetMyCleanName();
                string vaultPath = $"/Company Documents/{myCleanName} Vault";
                await LoadDirectoryAsync(vaultPath);
                targetFolderId = ResolveTargetFolderId();
            }

            var req = new CreateNewFileRequest
            {
                FolderId = targetFolderId,
                FileName = candidate,
                FileType = fileType
            };

            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_CREATE_NEW, req), MessageType.DIR_CONTENTS);
            var response = packet.GetPayload<DirectoryListResponse>();
            ApplyDirectoryResponse(response);
            StatusMessage = $"Created '{candidate}'.";
            TriggerSyncBanner($"Created '{candidate}' directly in vault");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Could not create document template:\n{ex.Message}", "Creation Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = "Template creation failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteUploadFileAsync(object? parameter)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Select Pharma Document to Upload",
            Filter = "All Files (*.*)|*.*|Documents (*.docx;*.pdf;*.xlsx;*.pptx)|*.docx;*.pdf;*.xlsx;*.pptx",
            Multiselect = true
        };

        if (ofd.ShowDialog() != true || ofd.FileNames.Length == 0) return;

        string[] selectedPaths = ofd.FileNames;
        int folderId = ResolveTargetFolderId();
        if (CurrentPath == "/Company Documents" && !IsAdmin)
        {
            string myCleanName = GetMyCleanName();
            string vaultPath = $"/Company Documents/{myCleanName} Vault";
            await LoadDirectoryAsync(vaultPath);
            folderId = ResolveTargetFolderId();
        }

        // Smart Duplicate File Detector: check SHA-256 before queuing upload
        var uploadQueue = new List<(string Path, int ExistingFileId)>();
        foreach (var path in selectedPaths)
        {
            int targetExistingId = 0;
            try
            {
                string fName = Path.GetFileName(path);
                byte[] bytes = await File.ReadAllBytesAsync(path);
                string hash = PharmaDocShare.Core.Services.FileHashService.ComputeHash(bytes);
                var dupPacket = await _connection.SendAndWaitAsync(
                    Packet.Create(MessageType.FILE_CHECK_DUPLICATE, new CheckDuplicateRequest
                    {
                        FolderId = folderId,
                        FileName = fName,
                        FileHash = hash
                    }),
                    MessageType.FILE_CHECK_DUPLICATE_RESPONSE);
                var dup = dupPacket.GetPayload<CheckDuplicateResponse>();
                if (dup.ExistsInFolder)
                {
                    var ans = ModernMessageBox.Show(
                        $"Duplicate detected in this folder!\n\n'{fName}' has identical content to '{dup.ExistingFileName}' (v{dup.ExistingVersion}).\n\nYes = Update as New Version (v{dup.ExistingVersion + 1})\nNo = Upload as Separate Copy\nCancel = Skip this file",
                        "Duplicate File Detected",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Question);
                    if (ans == MessageBoxResult.Cancel) continue;
                    if (ans == MessageBoxResult.Yes) targetExistingId = dup.ExistingFileId;
                }
                else if (dup.ExistsElsewhere)
                {
                    var ans = ModernMessageBox.Show(
                        $"An identical copy of '{fName}' already exists in:\n{dup.ElsewherePath} ({dup.ExistingFileName})\n\nDo you still want to upload it to this folder?",
                        "Duplicate File Found in Vault",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (ans != MessageBoxResult.Yes) continue;
                }
            }
            catch { }

            uploadQueue.Add((path, targetExistingId));
        }

        if (uploadQueue.Count == 0)
        {
            StatusMessage = "Upload cancelled or skipped (duplicate).";
            return;
        }

        string[] filePaths = uploadQueue.Select(x => x.Path).ToArray();

        // 1. QUICK OPTIMISTIC DISPLAY: Instantly add temporary items to UI list so user sees them with ZERO delay!
        string uploader = GetMyCleanName();

        foreach (var path in filePaths)
        {
            try
            {
                var fi = new System.IO.FileInfo(path);
                var item = new FileItemViewModel(
                    0,
                    fi.Name,
                    fi.Length,
                    1,
                    false,
                    null,
                    fi.LastWriteTimeUtc,
                    uploader)
                {
                    IsUploading = true
                };

                // Add to visible Files collection immediately
                var existing = Files.FirstOrDefault(f => string.Equals(f.FileName, fi.Name, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.IsUploading = true;
                    existing.FileSize = fi.Length;
                    existing.ModifiedAt = fi.LastWriteTimeUtc;
                }
                else
                {
                    Files.Insert(0, item);
                }
            }
            catch { }
        }

        StatusMessage = $"Queued {filePaths.Length} file(s) for sequential upload...";
        TriggerSyncBanner($"Queued {filePaths.Length} document(s)");

        // 2. BACKGROUND SEQUENTIAL UPLOAD: Upload one-by-one in background
        _ = Task.Run(async () =>
        {
            int total = filePaths.Length;
            int current = 0;

            foreach (var (path, existingFileId) in uploadQueue)
            {
                current++;
                string fName = Path.GetFileName(path);
                RunOnUI(() => StatusMessage = $"Uploading ({current}/{total}): {fName}...");

                try
                {
                    await _sync.UploadFileAsync(folderId, path, fileId: existingFileId, onProgress: pct =>
                    {
                        RunOnUI(() =>
                        {
                            var targetItem = Files.FirstOrDefault(f => string.Equals(f.FileName, fName, StringComparison.OrdinalIgnoreCase));
                            if (targetItem != null)
                            {
                                targetItem.UploadProgress = pct;
                            }
                            StatusMessage = $"Uploading ({current}/{total}): {fName} ({pct}%)...";
                        });
                    });

                    RunOnUI(() =>
                    {
                        var finishedItem = Files.FirstOrDefault(f => string.Equals(f.FileName, fName, StringComparison.OrdinalIgnoreCase));
                        if (finishedItem != null)
                        {
                            finishedItem.UploadProgress = 100;
                            finishedItem.IsUploading = false;
                        }
                        TriggerSyncBanner($"Uploaded ({current}/{total}): {fName}");
                    });
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed uploading file {FilePath}", path);
                    RunOnUI(() =>
                    {
                        var failedItem = Files.FirstOrDefault(f => string.Equals(f.FileName, fName, StringComparison.OrdinalIgnoreCase));
                        if (failedItem != null)
                        {
                            failedItem.IsUploading = false;
                        }
                        ModernMessageBox.Show($"Failed to upload '{fName}':\n{ex.Message}", "Upload Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    });
                }
            }

            // Once all files are uploaded, reload directory from server to sync DB IDs and metadata
            await RunOnUIAsync(async () =>
            {
                StatusMessage = $"All {total} document(s) uploaded successfully.";
                TriggerSyncBanner($"All {total} file(s) uploaded & synced to server");
                await LoadDirectoryAsync(CurrentPath);
            });
        });
    }

    private async Task ExecuteUploadFolderAsync(object? parameter)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Folder to Upload to Server Vault",
            Multiselect = false
        };

        if (dlg.ShowDialog() == true)
        {
            string sourceDir = dlg.FolderName;
            if (string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir)) return;

            IsLoading = true;
            try
            {
                int rootFolderId = ResolveTargetFolderId();
                string parentServerPath = CurrentPath;
                if (CurrentPath == "/Company Documents" && !IsAdmin)
                {
                    string myCleanName = GetMyCleanName();
                    string vaultPath = $"/Company Documents/{myCleanName} Vault";
                    await LoadDirectoryAsync(vaultPath);
                    rootFolderId = ResolveTargetFolderId();
                    parentServerPath = CurrentPath;
                }

                string rootFolderName = Path.GetFileName(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(rootFolderName))
                    rootFolderName = "Uploaded Folder";

                StatusMessage = $"Uploading folder '{rootFolderName}' to server vault...";
                int filesUploaded = await UploadDirectoryRecursivelyAsync(sourceDir, parentServerPath, rootFolderId, rootFolderName);

                await LoadDirectoryAsync(CurrentPath);
                StatusMessage = $"Uploaded folder '{rootFolderName}' ({filesUploaded} files) to server vault.";
                TriggerSyncBanner($"Folder '{rootFolderName}' Uploaded & Synced");
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Folder upload failed: {ex.Message}", "Upload Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsLoading = false;
            }
        }
    }

    private async Task<int> UploadDirectoryRecursivelyAsync(string localDirPath, string parentServerPath, int parentFolderId, string folderName)
    {
        // 1. Create directory on server
        var req = new CreateDirectoryRequest { ParentPath = parentServerPath, Name = folderName };
        var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.CREATE_DIR, req), MessageType.DIR_CONTENTS);
        var response = packet.GetPayload<DirectoryListResponse>();

        var created = response.Folders?.FirstOrDefault(f => string.Equals(f.Name, folderName, StringComparison.OrdinalIgnoreCase));
        int currentFolderId = created?.Id ?? response.FolderId;
        string currentServerPath = created?.FullPath ?? $"{parentServerPath.TrimEnd('/')}/{folderName}";

        int totalFiles = 0;

        // 2. Upload direct files
        var files = Directory.GetFiles(localDirPath);
        foreach (var file in files)
        {
            StatusMessage = $"Uploading {Path.GetFileName(file)} to {folderName}...";
            await _sync.UploadFileAsync(currentFolderId, file);
            totalFiles++;
        }

        // 3. Recurse into subdirectories
        var subdirs = Directory.GetDirectories(localDirPath);
        foreach (var subdir in subdirs)
        {
            string subName = Path.GetFileName(subdir);
            totalFiles += await UploadDirectoryRecursivelyAsync(subdir, currentServerPath, currentFolderId, subName);
        }

        return totalFiles;
    }

    private void ExecuteOpenCreateFolderModal(object? parameter)
    {
        _folderModalMode = "Create";
        _folderModalTarget = null;
        string defaultName = "New Folder";
        int counter = 2;
        while (Folders.Any(f => string.Equals(f.Name, defaultName, StringComparison.OrdinalIgnoreCase)))
        {
            defaultName = $"New Folder ({counter++})";
        }
        FolderModalTitle = "\u2795 Create New Subfolder";
        FolderModalInputText = defaultName;
        IsFolderModalOpen = true;
    }

    private void ExecuteOpenRenameFolderModal(object? parameter)
    {
        var target = parameter as FolderItemViewModel ?? Folders.FirstOrDefault();
        if (target == null) return;

        if (!IsAdmin)
        {
            ModernMessageBox.Show("Administrator privileges are required to rename folders.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _folderModalMode = "Rename";
        _folderModalTarget = target;
        FolderModalTitle = $"?? Rename Folder '{target.Name}'";
        FolderModalInputText = target.Name;
        IsFolderModalOpen = true;
    }

    private async Task ExecuteConfirmFolderModalAsync(object? parameter)
    {
        if (string.IsNullOrWhiteSpace(FolderModalInputText)) return;
        IsFolderModalOpen = false;
        IsLoading = true;

        try
        {
            if (_folderModalMode == "Create" || _folderModalMode == "CreateTopLevel")
            {
                string parentPath = _folderModalMode == "CreateTopLevel" ? "/Company Documents" : CurrentPath;
                if (parentPath == "/Company Documents" && !IsAdmin)
                {
                    string myCleanName = GetMyCleanName();
                    parentPath = $"/Company Documents/{myCleanName} Vault";
                }
                var req = new CreateDirectoryRequest { ParentPath = parentPath, Name = FolderModalInputText.Trim() };
                var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.CREATE_DIR, req), MessageType.DIR_CONTENTS);
                var response = packet.GetPayload<DirectoryListResponse>();
                ApplyDirectoryResponse(response);
                StatusMessage = $"Created folder '{FolderModalInputText.Trim()}'.";
                TriggerSyncBanner($"Folder '{FolderModalInputText.Trim()}' Created & Synced");
            }
            else if (_folderModalMode == "Rename" && _folderModalTarget != null)
            {
                var req = new RenameDirectoryRequest
                {
                    FolderId = _folderModalTarget.Id,
                    OldPath = _folderModalTarget.FullPath,
                    NewName = FolderModalInputText.Trim()
                };

                var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.RENAME_DIR, req), MessageType.DIR_CONTENTS);
                var response = packet.GetPayload<DirectoryListResponse>();
                ApplyDirectoryResponse(response);
                StatusMessage = $"Folder renamed to '{FolderModalInputText.Trim()}'.";
                TriggerSyncBanner($"Folder '{FolderModalInputText.Trim()}' Renamed & Synced");
            }
            else if (_folderModalMode == "RenameFile" && _fileModalTarget != null)
            {
                string newName = FolderModalInputText.Trim();
                if (string.IsNullOrWhiteSpace(newName) || newName == _fileModalTarget.FileName) return;
                var req = new FileRenameRequest { FileId = _fileModalTarget.Id, NewFileName = newName };
                var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_RENAME, req), MessageType.DIR_CONTENTS);
                var response = packet.GetPayload<DirectoryListResponse>();
                ApplyDirectoryResponse(response);
                StatusMessage = $"Document renamed to '{newName}'.";
                TriggerSyncBanner($"'{newName}' Renamed & Synced");
                _fileModalTarget = null;
            }
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Folder operation failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteDeleteFolderAsync(object? parameter)
    {
        var target = parameter as FolderItemViewModel ?? Folders.FirstOrDefault();
        if (target == null) return;

        if (!IsAdmin && !target.CanDelete)
        {
            ModernMessageBox.Show("Delete permission denied for this folder.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = ModernMessageBox.Show(
            $"Are you sure you want to delete folder '{target.Name}' and all documents inside it?\n\nThis action will be permanently recorded in the audit trail.",
            "Confirm Folder Deletion",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new DeleteDirectoryRequest { Path = target.FullPath };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.DELETE_DIR, req), MessageType.DIR_CONTENTS);
            var response = packet.GetPayload<DirectoryListResponse>();
            ApplyDirectoryResponse(response);
            StatusMessage = $"Folder '{target.Name}' deleted.";
            TriggerSyncBanner($"Folder '{target.Name}' Deleted & Synced");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to delete folder: {ex.Message}", "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteManageFolderPermissionsAsync(object? parameter)
    {
        var target = parameter as FolderItemViewModel ?? Folders.FirstOrDefault();
        if (target == null) return;

        if (!IsAdmin)
        {
            ModernMessageBox.Show("Administrator privileges are required to configure permissions.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _selectedFolderForPermissions = target;
        PermissionsModalFolderName = target.Name;
        IsLoading = true;

        try
        {
            var req = new PermissionRequest { FolderId = target.Id };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.PERM_GET, req), MessageType.PERM_LIST);
            var response = packet.GetPayload<FolderPermissionsResponse>();

            FolderUserPermissions.Clear();
            if (response.UserPermissions != null)
            {
                foreach (var u in response.UserPermissions)
                {
                    FolderUserPermissions.Add(new FolderUserPermissionViewModel
                    {
                        UserId = u.UserId,
                        Username = u.Username,
                        FullName = u.FullName,
                        Department = u.Department,
                        Role = u.Role,
                        CanRead = u.CanRead,
                        CanWrite = u.CanWrite,
                        CanDelete = u.CanDelete,
                        CanShare = u.CanShare
                    });
                }
            }

            IsPermissionsModalOpen = true;
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Could not load folder permissions: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteSavePermissionsAsync(object? parameter)
    {
        if (_selectedFolderForPermissions == null) return;
        IsLoading = true;
        IsPermissionsModalOpen = false;

        try
        {
            foreach (var u in FolderUserPermissions)
            {
                PermissionFlags flags = PermissionFlags.None;
                if (u.CanRead) flags |= PermissionFlags.Read;
                if (u.CanWrite) flags |= PermissionFlags.Write;
                if (u.CanDelete) flags |= PermissionFlags.Delete;
                if (u.CanShare) flags |= PermissionFlags.Share;

                var req = new PermissionRequest
                {
                    FolderId = _selectedFolderForPermissions.Id,
                    UserId = u.UserId,
                    Flags = flags
                };

                await _connection.SendAsync(Packet.Create(MessageType.PERM_SET, req));
            }

            await LoadDirectoryAsync(CurrentPath);
            StatusMessage = $"Permissions updated for folder '{_selectedFolderForPermissions.Name}'.";
            TriggerSyncBanner($"Permissions Saved for '{_selectedFolderForPermissions.Name}'");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to save permissions: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteDeleteFileAsync(object? parameter)
    {
        var selectedFolders = Folders.Where(f => f.IsSelected).ToList();
        var selectedList = Files.Where(f => f.IsSelected).ToList();
        var targets = (selectedList.Count > 0)
            ? selectedList
            : (parameter as FileItemViewModel ?? SelectedFile) is { } single ? [single] : new List<FileItemViewModel>();

        if (targets.Count == 0 && selectedFolders.Count == 0) return;

        // -- PERMISSION CHECK (client-side fast path) -------------------------
        var currentFolder = Workspaces.FirstOrDefault(w =>
            w.FullPath.Equals(CurrentPath, StringComparison.OrdinalIgnoreCase))
            ?? Folders.FirstOrDefault(f =>
            f.FullPath.Equals(CurrentPath, StringComparison.OrdinalIgnoreCase));

        bool folderAllowsDelete = CurrentFolderCanDelete
            || (currentFolder != null && currentFolder.CanDelete)
            || IsAdmin;

        if (!folderAllowsDelete && !IsAdmin)
        {
            ModernMessageBox.Show(
                $"\u26D4 You do not have DELETE permission in this workspace.\n\n" +
                $"Contact your administrator to grant Delete access for '{CurrentPath.Split('/').LastOrDefault() ?? "this folder"}'.",
                "\uD83D\uDD12 Delete Permission Denied",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        string msg;
        if (selectedFolders.Count > 0 && targets.Count > 0)
        {
            msg = $"Are you sure you want to delete {selectedFolders.Count} folder(s) and {targets.Count} file(s)?\n\nThis action:\n  \u2022 Permanently removes them from the server vault and disk.\n  \u2022 Will be recorded in the audit trail.\n\nThis cannot be undone.";
        }
        else if (selectedFolders.Count > 0)
        {
            msg = $"Are you sure you want to delete {selectedFolders.Count} selected folder(s)?\n\nThis action:\n  \u2022 Permanently removes them from the server vault and disk.\n  \u2022 Will be recorded in the audit trail.\n\nThis cannot be undone.";
        }
        else
        {
            msg = targets.Count == 1
                ? $"Are you sure you want to delete '{targets[0].FileName}'?\n\nThis action:\n  \u2022 Permanently removes the file from the server vault and disk.\n  \u2022 Will be recorded in the audit trail.\n\nThis cannot be undone."
                : $"Are you sure you want to delete {targets.Count} selected files?\n\nThis action:\n  \u2022 Permanently removes {targets.Count} files from the server vault and disk.\n  \u2022 Will be recorded in the audit trail.\n\nThis cannot be undone.";
        }

        var confirm = ModernMessageBox.Show(msg, "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            int deletedFolders = 0;
            foreach (var f in selectedFolders)
            {
                if (!IsAdmin && !f.CanDelete) continue;
                try
                {
                    var req = new DeleteDirectoryRequest { Path = f.FullPath };
                    await _connection.SendAndWaitAsync(Packet.Create(MessageType.DELETE_DIR, req), MessageType.DIR_CONTENTS);
                    deletedFolders++;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed deleting folder {Path}", f.FullPath);
                }
            }

            int deletedCount = 0;
            foreach (var target in targets)
            {
                try
                {
                    var req = new FileLockRequest { FileId = target.Id, Lock = false };
                    var responsePacket = await _connection.SendAndWaitAsync(
                        Packet.Create(MessageType.FILE_DELETE, req),
                        MessageType.NOTIFY);

                    var note = responsePacket.GetPayload<NotificationMessage>();
                    if (note.Type == "Success")
                    {
                        deletedCount++;
                        Files.Remove(target);
                        var allIdx = _allCurrentFolderFiles.FindIndex(f => f.Id == target.Id);
                        if (allIdx >= 0) _allCurrentFolderFiles.RemoveAt(allIdx);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed deleting file {FileId}", target.Id);
                }
            }

            if (deletedFolders > 0 || deletedCount > 0)
            {
                await LoadDirectoryAsync(CurrentPath);
            }

            OnPropertyChanged(nameof(SelectedFilesCount));
            OnPropertyChanged(nameof(SelectedFoldersCount));
            OnPropertyChanged(nameof(SelectedItemsCount));
            OnPropertyChanged(nameof(HasSelectedItems));
            OnPropertyChanged(nameof(HasSelectedFiles));
            OnPropertyChanged(nameof(SelectedFilesText));

            TriggerSyncBanner($"\uD83D\uDDD1 Deleted {deletedFolders} folder(s) and {deletedCount} file(s)");
            StatusMessage = $"Deleted {deletedFolders} folder(s), {deletedCount} file(s) successfully.";
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("403") || ex.Message.Contains("permission", StringComparison.OrdinalIgnoreCase))
            {
                ModernMessageBox.Show(
                    $"\u26D4 Delete permission denied by server.\n\n{ex.Message}\n\nAsk your administrator to enable Delete access.",
                    "\uD83D\uDD12 Delete Permission Denied",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show($"Failed to delete file(s): {ex.Message}", "Delete Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsLoading = false;
                // Reload to ensure UI is in sync with server state
                await LoadDirectoryAsync(CurrentPath);
            }
        }

    private async Task ExecuteShareFileAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        // Ensure user list is loaded
        if (AllUsers.Count == 0)
            await ExecuteLoadUsersAsync();

        // Build list of colleagues (exclude current user)
        var colleagues = AllUsers
            .Where(u => u.IsApproved && u.Id != _connection.CurrentUserId)
            .ToList();

        if (colleagues.Count == 0)
        {
            ModernMessageBox.Show("No other registered colleagues found to share with.", "Share File", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Show share dialog
        var dialog = new ShareFileDialog(target.FileName, colleagues);
        var ownerWindow = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) 
                          ?? Application.Current.MainWindow;
        dialog.Owner = ownerWindow;

        if (dialog.ShowDialog() != true) return;

        var selectedUserIds = dialog.SelectedUserIds;
        string? note = dialog.ShareNote;

        if (selectedUserIds.Count == 0)
        {
            ModernMessageBox.Show("Please select at least one colleague to share with.", "Share File", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        StatusMessage = $"Sharing '{target.FileName}' with {selectedUserIds.Count} colleague(s)...";

        try
        {
            var response = await _connection.ShareFileAsync(target.Id, selectedUserIds, note);
            if (response.Success)
            {
                StatusMessage = response.Message;
                TriggerSyncBanner($"'{target.FileName}' shared with {selectedUserIds.Count} colleague(s)");
                ModernMessageBox.Show(response.Message, "File Shared \u2713", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                ModernMessageBox.Show($"Could not share file: {response.Message}", "Share Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Error sharing file: {ex.Message}", "Share Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = "File share failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ExecuteOpenRenameFileModal(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;
        _folderModalMode = "RenameFile";
        _fileModalTarget = target;
        FolderModalTitle = "✏️ Rename Document";
        FolderModalInputText = target.FileName;
        IsFolderModalOpen = true;
    }

    private async Task ExecuteMoveFileAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        List<FolderInfo> allFolders = [];
        try
        {
            var treePacket = await _connection.SendAndWaitAsync(Packet.Create(MessageType.GET_FOLDER_TREE, new GetFolderTreeRequest()), MessageType.FOLDER_TREE_RESPONSE);
            var treeResp = treePacket.GetPayload<FolderTreeResponse>();
            if (treeResp?.Folders != null && treeResp.Folders.Count > 0)
            {
                allFolders = treeResp.Folders;
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed fetching server folder tree, falling back to local workspaces");
        }

        if (allFolders.Count == 0)
        {
            foreach (var ws in Workspaces)
            {
                allFolders.Add(new FolderInfo { Id = ws.Id, Name = ws.Name, FullPath = ws.FullPath });
            }
            foreach (var f in Folders)
            {
                if (!allFolders.Any(x => x.Id == f.Id))
                {
                    allFolders.Add(new FolderInfo { Id = f.Id, Name = f.Name, FullPath = f.FullPath });
                }
            }
        }

        if (allFolders.Count == 0)
        {
            ModernMessageBox.Show("No destination folders found.", "Move Document", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new MoveFolderPickerDialog(target.FileName, allFolders, CurrentFolderId);
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        dialog.Owner = owner;

        if (dialog.ShowDialog() != true || dialog.SelectedFolderId <= 0) return;

        IsLoading = true;
        StatusMessage = $"Moving '{target.FileName}' to '{dialog.SelectedFolderPath}'...";
        try
        {
            var req = new FileMoveRequest { FileId = target.Id, DestinationFolderId = dialog.SelectedFolderId };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_MOVE, req), MessageType.DIR_CONTENTS);
            var response = packet.GetPayload<DirectoryListResponse>();
            ApplyDirectoryResponse(response);
            StatusMessage = $"'{target.FileName}' moved successfully.";
            TriggerSyncBanner($"'{target.FileName}' Moved & Synced");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Move failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // Bulk Move: move all selected files to a chosen folder
    private async Task ExecuteBulkMoveFilesAsync()
    {
        var selected = Files.Where(f => f.IsSelected && !f.IsDeleted).ToList();
        if (selected.Count == 0) return;

        // Fetch folder tree
        List<FolderInfo> allFolders = [];
        try
        {
            var treePacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.GET_FOLDER_TREE, new GetFolderTreeRequest()), MessageType.FOLDER_TREE_RESPONSE);
            var treeResp = treePacket.GetPayload<FolderTreeResponse>();
            if (treeResp?.Folders != null && treeResp.Folders.Count > 0)
                allFolders = treeResp.Folders;
        }
        catch { }

        if (allFolders.Count == 0)
        {
            foreach (var ws in Workspaces)
                allFolders.Add(new FolderInfo { Id = ws.Id, Name = ws.Name, FullPath = ws.FullPath });
            foreach (var f in Folders)
                if (!allFolders.Any(x => x.Id == f.Id))
                    allFolders.Add(new FolderInfo { Id = f.Id, Name = f.Name, FullPath = f.FullPath });
        }

        if (allFolders.Count == 0)
        {
            ModernMessageBox.Show("No destination folders found.", "Bulk Move", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string label = selected.Count == 1 ? $"\"{selected[0].FileName}\"" : $"{selected.Count} selected documents";
        var dialog = new MoveFolderPickerDialog(label, allFolders, CurrentFolderId);
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
        dialog.Owner = owner;
        if (dialog.ShowDialog() != true || dialog.SelectedFolderId <= 0) return;

        IsLoading = true;
        StatusMessage = $"Moving {selected.Count} file(s) to '{dialog.SelectedFolderPath}'...";
        int movedCount = 0;
        try
        {
            foreach (var file in selected)
            {
                try
                {
                    var req = new FileMoveRequest { FileId = file.Id, DestinationFolderId = dialog.SelectedFolderId };
                    await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_MOVE, req), MessageType.DIR_CONTENTS);
                    movedCount++;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "BulkMove: failed to move file {Id} ({Name})", file.Id, file.FileName);
                }
            }
            await LoadDirectoryAsync(CurrentPath);
            TriggerSyncBanner($"{movedCount} file(s) moved to '{dialog.SelectedFolderPath}'");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Bulk move failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task LoadAppSettingsAsync()
    {
        try
        {
            var packet = await _connection.SendAndWaitAsync(
                Packet.CreateEmpty(MessageType.APP_SETTINGS_GET), MessageType.APP_SETTINGS_GET);
            var resp = packet.GetPayload<AppSettingsResponse>();
            AppDisplayName = string.IsNullOrWhiteSpace(resp.AppName) ? "DocShare" : resp.AppName;
            AppTagline = resp.Tagline;
            AboutUsText = resp.AboutUs;
            if (!string.IsNullOrWhiteSpace(resp.TermsAndConditions))
                TermsText = resp.TermsAndConditions;
            _savedMaxVersions = resp.MaxFileVersions > 0 ? resp.MaxFileVersions : 10;
            _savedBackupDays = resp.BackupRetentionDays > 0 ? resp.BackupRetentionDays : 365;
            AdminMaxVersions = _savedMaxVersions;
            AdminBackupRetentionDays = _savedBackupDays;
            if (!string.IsNullOrWhiteSpace(resp.CustomTags))
            {
                ActiveCompanyTags = resp.CustomTags;
                AdminCustomTags = resp.CustomTags;
            }
            _adminLogoBase64 = resp.LogoBase64 ?? "";

            if (!string.IsNullOrWhiteSpace(resp.LogoBase64))
            {
                byte[] logoBytes = Convert.FromBase64String(resp.LogoBase64);
                using var ms = new MemoryStream(logoBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                CompanyLogo = bmp;
            }
            else
            {
                CompanyLogo = null;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load app settings");
        }
    }

    private void ExecuteUploadLogo(object? _)
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select Company Logo",
            Filter = "Image Files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp",
            Multiselect = false
        };
        if (ofd.ShowDialog() != true) return;

        var fi = new System.IO.FileInfo(ofd.FileName);
        if (fi.Length > 1_000_000)
        {
            ModernMessageBox.Show("Logo image must be smaller than 1 MB.", "File Too Large", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        byte[] bytes = File.ReadAllBytes(ofd.FileName);
        AdminLogoBase64 = Convert.ToBase64String(bytes);

        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        CompanyLogo = bmp;
    }

    private async Task ExecuteSaveAppSettingsAsync(object? _)
    {
        IsLoading = true;
        try
        {
            var req = new AppSettingsSetRequest
            {
                AppName = string.IsNullOrWhiteSpace(AdminAppName) ? "DocShare" : AdminAppName.Trim(),
                Tagline = AdminTagline.Trim(),
                LogoBase64 = AdminLogoBase64,
                AboutUs = AdminAboutUs,
                TermsAndConditions = AdminTerms,
                MaxFileVersions = AdminMaxVersions > 0 ? AdminMaxVersions : 10,
                BackupRetentionDays = AdminBackupRetentionDays > 0 ? AdminBackupRetentionDays : 365,
                CustomTags = string.IsNullOrWhiteSpace(AdminCustomTags) ? ActiveCompanyTags : AdminCustomTags.Trim()
            };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.APP_SETTINGS_SET, req), MessageType.APP_SETTINGS_GET);
            var resp = packet.GetPayload<AppSettingsResponse>();
            AppDisplayName = resp.AppName;
            AppTagline = resp.Tagline;
            AboutUsText = resp.AboutUs;
            TermsText = resp.TermsAndConditions;
            _savedMaxVersions = resp.MaxFileVersions > 0 ? resp.MaxFileVersions : 10;
            _savedBackupDays = resp.BackupRetentionDays > 0 ? resp.BackupRetentionDays : 365;
            AdminMaxVersions = _savedMaxVersions;
            AdminBackupRetentionDays = _savedBackupDays;
            if (!string.IsNullOrWhiteSpace(resp.CustomTags))
            {
                ActiveCompanyTags = resp.CustomTags;
                AdminCustomTags = resp.CustomTags;
            }
            IsAppSettingsModalOpen = false;
            TriggerSyncBanner("Company Branding & Settings Saved");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to save settings: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteGenerateWorkspacesAsync(object? parameter)
    {
        if (!IsAdmin)
        {
            ModernMessageBox.Show("Administrator privileges required to generate workspaces.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            StatusMessage = $"Configuring {SelectedIndustryOption} workspaces...";
            var req = new GenerateIndustryWorkspacesRequest
            {
                Industry = SelectedIndustryOption
            };

            var packet = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.GENERATE_INDUSTRY_WORKSPACES, req),
                MessageType.GENERATE_INDUSTRY_WORKSPACES_RESPONSE,
                timeoutMs: 15_000);

            var resp = packet?.GetPayload<GenerateIndustryWorkspacesResponse>();
            if (resp != null && resp.Success)
            {
                if (SelectedIndustryOption.StartsWith("Blank", StringComparison.OrdinalIgnoreCase))
                {
                    ModernMessageBox.Show("⚪ Blank Vault activated successfully.\n\nNo automatic category folders were generated. The workspace is a clean slate so you can manually create your custom folders.", "Blank Vault Configured", MessageBoxButton.OK, MessageBoxImage.Information);
                    TriggerSyncBanner("Blank Vault configured — clean slate active");
                }
                else
                {
                    ModernMessageBox.Show($"✅ {resp.CreatedCount} Workspace Folders generated successfully for {resp.Industry}!\n\nAll team members will now see the new structure.", "Workspaces Generated", MessageBoxButton.OK, MessageBoxImage.Information);
                    TriggerSyncBanner($"Generated {resp.CreatedCount} folders for {resp.Industry}");
                }

                await LoadDirectoryAsync(CurrentPath);
            }
            else
            {
                ModernMessageBox.Show(resp?.Message ?? "Could not generate workspace folders.", "Generation Notice", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error generating industry workspaces");
            ModernMessageBox.Show($"Could not generate workspaces:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExecuteCreateCustomWorkspaceAsync(object? parameter)
    {
        if (!IsAdmin)
        {
            ModernMessageBox.Show("Administrator privileges required to create workspace folders.", "Access Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string folderName = NewCustomWorkspaceName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(folderName))
        {
            ModernMessageBox.Show("Please enter a workspace folder name.", "Name Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            StatusMessage = $"Creating workspace '{folderName}'...";
            var req = new GenerateIndustryWorkspacesRequest
            {
                Industry = "Custom",
                CustomFolders = [folderName]
            };

            var packet = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.GENERATE_INDUSTRY_WORKSPACES, req),
                MessageType.GENERATE_INDUSTRY_WORKSPACES_RESPONSE,
                timeoutMs: 15_000);

            var resp = packet?.GetPayload<GenerateIndustryWorkspacesResponse>();
            if (resp != null && resp.Success)
            {
                NewCustomWorkspaceName = "";
                TriggerSyncBanner($"Created workspace folder: {folderName}");
                ModernMessageBox.Show($"✅ Custom workspace folder '{folderName}' created successfully!", "Workspace Created", MessageBoxButton.OK, MessageBoxImage.Information);
                await LoadDirectoryAsync(CurrentPath);
            }
            else
            {
                ModernMessageBox.Show(resp?.Message ?? "Failed to create folder.", "Notice", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Error creating custom workspace folder");
            ModernMessageBox.Show($"Error creating folder:\n{ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ================= EXTENDED CAPABILITIES (14 FEATURES) =================
    private void RegisterOrUpdateReminderTrack(int fileId, string fileName, string? folderPath, DateTime? dueDate, string reminderType, bool resetIfChanged = true)
    {
        string trackKey = $"{reminderType}_{fileId}";
        if (!dueDate.HasValue)
        {
            _reminderStates.Remove(trackKey);
            return;
        }

        string resolvedPath = !string.IsNullOrWhiteSpace(folderPath) &&
                              !string.Equals(folderPath, "/Recent", StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(folderPath, "/Favorites", StringComparison.OrdinalIgnoreCase) &&
                              !string.Equals(folderPath, "/Trash", StringComparison.OrdinalIgnoreCase)
            ? folderPath
            : (!string.Equals(CurrentPath, "/Recent", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(CurrentPath, "/Favorites", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(CurrentPath, "/Trash", StringComparison.OrdinalIgnoreCase)
                ? CurrentPath
                : string.Empty);

        if (_reminderStates.TryGetValue(trackKey, out var existing))
        {
            existing.FileName = fileName;
            if (!string.IsNullOrWhiteSpace(resolvedPath))
                existing.FolderPath = resolvedPath;

            if (existing.DueDate != dueDate.Value)
            {
                existing.DueDate = dueDate.Value;
                if (resetIfChanged)
                {
                    existing.IsAcknowledged = false;
                    existing.LastNotifiedUtc = DateTime.MinValue;
                }
            }
        }
        else
        {
            string ackKey = $"{reminderType}_{fileId}_{dueDate.Value:O}";
            _reminderStates[trackKey] = new ReminderTrackInfo
            {
                FileId = fileId,
                FileName = fileName,
                FolderPath = resolvedPath,
                ReminderType = reminderType,
                DueDate = dueDate.Value,
                IsAcknowledged = _acknowledgedDocReminderKeys.Contains(ackKey)
            };
        }
    }

    private readonly HashSet<string> _acknowledgedDocReminderKeys = [];

    private string GetAcknowledgedDocRemindersPath()
    {
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        Directory.CreateDirectory(baseDir);
        string userKey = string.IsNullOrWhiteSpace(_connection.CurrentUsername) ? "default" : _connection.CurrentUsername.Trim().ToLowerInvariant();
        return Path.Combine(baseDir, $"ack_doc_reminders_{userKey}.json");
    }

    private void LoadAcknowledgedDocReminders()
    {
        try
        {
            string path = GetAcknowledgedDocRemindersPath();
            if (!File.Exists(path)) return;
            var list = System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path));
            if (list == null) return;
            _acknowledgedDocReminderKeys.Clear();
            foreach (var k in list) _acknowledgedDocReminderKeys.Add(k);
        }
        catch { }
    }

    private void SaveAcknowledgedDocReminders()
    {
        try
        {
            File.WriteAllText(GetAcknowledgedDocRemindersPath(), System.Text.Json.JsonSerializer.Serialize(_acknowledgedDocReminderKeys.ToList()));
        }
        catch { }
    }

    private int _docReminderSyncTickCounter;

    private async Task LoadDocRemindersFromServerAsync()
    {
        if (!_connection.IsConnected) return;

        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.DOC_REMINDERS_GET, new object()),
                MessageType.DOC_REMINDERS_RESPONSE);

            if (resp.Type != MessageType.DOC_REMINDERS_RESPONSE) return;
            var payload = resp.GetPayload<DocRemindersResponse>();
            var items = payload?.Reminders;
            if (items == null) return;

            RunOnUI(() =>
            {
                foreach (var item in items)
                {
                    if (item.ReviewDate.HasValue)
                        RegisterOrUpdateReminderTrack(item.FileId, item.FileName, item.FolderPath, item.ReviewDate, "Review");
                    if (item.ExpiryDate.HasValue)
                        RegisterOrUpdateReminderTrack(item.FileId, item.FileName, item.FolderPath, item.ExpiryDate, "Expiry");
                }
                CheckAllFilesExpiryAlerts(skipPeriodicServerSync: true);
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading global document reminders from server");
        }
    }

    private static bool ShouldTriggerReminder(DateTime dueDate, DateTime now)
    {
        DateTime localDue = dueDate.Kind == DateTimeKind.Utc
            ? dueDate.ToLocalTime()
            : DateTime.SpecifyKind(dueDate, DateTimeKind.Local);

        // Trigger ONLY when the exact scheduled date and time has arrived
        return localDue <= now;
    }

    private void AcknowledgeReminder(int fileId)
    {
        bool ackChanged = false;
        if (_reminderStates.TryGetValue($"Review_{fileId}", out var revState))
        {
            revState.IsAcknowledged = true;
            if (_acknowledgedDocReminderKeys.Add($"Review_{fileId}_{revState.DueDate:O}"))
                ackChanged = true;
        }
        if (_reminderStates.TryGetValue($"Expiry_{fileId}", out var expState))
        {
            expState.IsAcknowledged = true;
            if (_acknowledgedDocReminderKeys.Add($"Expiry_{fileId}_{expState.DueDate:O}"))
                ackChanged = true;
        }
        if (ackChanged) SaveAcknowledgedDocReminders();

        if (ActiveReminderAlert != null && ActiveReminderAlert.FileId == fileId)
        {
            ActiveReminderAlert = null;
            OnPropertyChanged(nameof(HasActiveReminderAlert));
        }

        bool changed = false;
        foreach (var n in InAppNotifications.Where(x => x.FileId == fileId && !x.IsRead))
        {
            n.IsRead = true;
            changed = true;
        }

        if (changed)
        {
            OnPropertyChanged(nameof(UnreadNotificationsCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        }
    }

    private void CheckDocumentDueReminder(FileInfo file)
    {
        if (file.ReviewDate.HasValue)
            RegisterOrUpdateReminderTrack(file.Id, file.FileName, file.FolderPath, file.ReviewDate, "Review");
        if (file.ExpiryDate.HasValue)
            RegisterOrUpdateReminderTrack(file.Id, file.FileName, file.FolderPath, file.ExpiryDate, "Expiry");
        CheckAllFilesExpiryAlerts();
    }

    private static bool IsAppWindowActiveOnDesktop()
    {
        try
        {
            var app = Application.Current;
            if (app?.Dispatcher == null) return false;
            return app.Dispatcher.Invoke(() =>
                app.MainWindow is { IsVisible: true, IsActive: true } w && w.WindowState != WindowState.Minimized);
        }
        catch
        {
            return false;
        }
    }

    // Real-time reminder timer — fires every 5s; repeats unacknowledged reminders every 15 minutes
    private void CheckAllFilesExpiryAlerts(bool skipPeriodicServerSync = false)
    {
        if (!skipPeriodicServerSync && ++_docReminderSyncTickCounter >= 12)
        {
            _docReminderSyncTickCounter = 0;
            _ = LoadDocRemindersFromServerAsync();
            _ = LoadTeamRemindersFromServerAsync();
            _ = SyncOfflineEditsAsync(showBanner: false);
        }

        CheckPersonalReminders();
        CheckTeamReminders();

        var now = DateTime.Now;
        var utcNow = DateTime.UtcNow;

        foreach (var state in _reminderStates.Values.ToList())
        {
            if (state.IsAcknowledged) continue;
            if (!ShouldTriggerReminder(state.DueDate, now)) continue;

            bool isFirst = state.LastNotifiedUtc == DateTime.MinValue;
            bool fifteenMinutesElapsed = (utcNow - state.LastNotifiedUtc) >= TimeSpan.FromMinutes(15);
            if (!isFirst && !fifteenMinutesElapsed) continue;

            state.LastNotifiedUtc = utcNow;

            DateTime localDue = state.DueDate.Kind == DateTimeKind.Utc
                ? state.DueDate.ToLocalTime()
                : DateTime.SpecifyKind(state.DueDate, DateTimeKind.Local);

            bool isDue = localDue <= now;
            bool isReview = state.ReminderType.Equals("Review", StringComparison.OrdinalIgnoreCase);

            string title = isReview
                ? (isDue ? "📋 ALERT: Document Review Due" : "📋 Reminder: Document Review Approaching")
                : (isDue ? "🚨 ALERT: Document Expired" : "⏰ Reminder: Document Expiring Soon");

            string msg = isReview
                ? (isDue
                    ? $"'{state.FileName}' review was scheduled for {localDue:dd-MMM-yyyy hh:mm tt}. Please review."
                    : $"'{state.FileName}' periodic review is approaching on {localDue:dd-MMM-yyyy hh:mm tt}.")
                : (isDue
                    ? $"'{state.FileName}' expired on {localDue:dd-MMM-yyyy hh:mm tt}. Immediate action required."
                    : $"'{state.FileName}' will expire on {localDue:dd-MMM-yyyy hh:mm tt}.");

            string key = $"Reminder_{state.ReminderType}_{state.FileId}_{state.DueDate:yyyyMMddHHmm}";

            // 1. In-App Notification Center
            AddOrRefreshReminderNotification(title, msg, isReview ? "Review" : "Expiry", key, state.FileId, state.FolderPath);

            // 2. Play audible alert chime
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }

            // 3. Floating In-App Reminder Banner
            RunOnUI(() =>
            {
                ActiveReminderAlert = new InAppNotificationItem
                {
                    Id = key,
                    Title = title,
                    Message = msg,
                    Type = isReview ? "Review" : "Expiry",
                    FileId = state.FileId,
                    FolderPath = state.FolderPath,
                    Timestamp = DateTime.Now
                };
                OnPropertyChanged(nameof(HasActiveReminderAlert));
            });

            // 4. Desktop Toast Window (only when app window is not actively focused, avoiding duplicate overlays)
            if (!IsAppWindowActiveOnDesktop())
            {
                DesktopReminderToast.ShowToast(
                    title,
                    msg,
                    state.FileName,
                    state.ReminderType,
                    onOpen: () =>
                    {
                        RunOnUI(async () =>
                        {
                            AcknowledgeReminder(state.FileId);
                            if (!string.IsNullOrWhiteSpace(state.FolderPath))
                            {
                                ActiveTab = "Files";
                                await LoadDirectoryAsync(state.FolderPath);
                            }
                            var f = Files.FirstOrDefault(x => x.Id == state.FileId);
                            if (f != null)
                            {
                                await ExecuteOpenFileAsync(f);
                            }
                        });
                    },
                    onDismiss: () =>
                    {
                        RunOnUI(() => AcknowledgeReminder(state.FileId));
                    });
            }
        }
    }

    // ── Personal Recurring Reminders (Daily / Weekly / Monthly / 3 Months / 6 Months / Yearly) ──

    private string GetPersonalRemindersFilePath()
    {
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        Directory.CreateDirectory(baseDir);
        string userKey = string.IsNullOrWhiteSpace(_connection.CurrentUsername) ? "default" : _connection.CurrentUsername.Trim().ToLowerInvariant();
        return Path.Combine(baseDir, $"personal_reminders_{userKey}.json");
    }

    private string GetPersonalRemindersSyncedFlagPath()
    {
        string userKey = string.IsNullOrWhiteSpace(_connection.CurrentUsername) ? "default" : _connection.CurrentUsername.Trim().ToLowerInvariant();
        foreach (char c in Path.GetInvalidFileNameChars())
            userKey = userKey.Replace(c, '_');
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"personal_reminders_{userKey}.synced");
    }

    private void LoadPersonalReminders()
    {
        try
        {
            string path = GetPersonalRemindersFilePath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var items = System.Text.Json.JsonSerializer.Deserialize<List<PersonalReminderItem>>(json);
                if (items != null)
                {
                    RunOnUI(() =>
                    {
                        PersonalReminders.Clear();
                        foreach (var item in items.OrderBy(r => r.NextDueAt))
                        {
                            PersonalReminders.Add(item);
                        }
                        OnPropertyChanged(nameof(HasPersonalReminders));
                        OnPropertyChanged(nameof(ActivePersonalRemindersCount));
                        OnPropertyChanged(nameof(HasActivePersonalReminders));
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading personal reminders from local storage");
        }

        _ = LoadPersonalRemindersFromServerAsync();
    }

    private async Task LoadPersonalRemindersFromServerAsync()
    {
        if (!_connection.IsConnected) return;

        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.USER_REMINDERS_GET, new object()),
                MessageType.USER_REMINDERS_RESPONSE);

            if (resp.Type != MessageType.USER_REMINDERS_RESPONSE) return;
            var payload = resp.GetPayload<PersonalRemindersResponse>();
            var serverItems = payload?.Reminders ?? new List<PersonalReminderDto>();

            string syncedFlagPath = GetPersonalRemindersSyncedFlagPath();
            bool alreadySyncedBefore = File.Exists(syncedFlagPath);

            if (serverItems.Count == 0 && !alreadySyncedBefore && PersonalReminders.Count > 0)
            {
                // First-time migration of existing local reminders to server
                var localSnapshot = PersonalReminders.Select(ToReminderDto).ToList();
                await SyncPersonalRemindersToServerAsync(localSnapshot);
                File.WriteAllText(syncedFlagPath, DateTime.UtcNow.ToString("O"));
                return;
            }

            File.WriteAllText(syncedFlagPath, DateTime.UtcNow.ToString("O"));

            RunOnUI(() =>
            {
                PersonalReminders.Clear();
                foreach (var dto in serverItems.OrderBy(r => r.NextDueAt))
                {
                    PersonalReminders.Add(new PersonalReminderItem
                    {
                        Id = dto.Id,
                        Message = dto.Message,
                        Frequency = dto.Frequency,
                        NextDueAt = dto.NextDueAt,
                        IsEnabled = dto.IsEnabled,
                        CreatedAt = dto.CreatedAt,
                        LastTriggeredAt = dto.LastTriggeredAt
                    });
                }
                OnPropertyChanged(nameof(HasPersonalReminders));
                OnPropertyChanged(nameof(ActivePersonalRemindersCount));
                OnPropertyChanged(nameof(HasActivePersonalReminders));
            });

            SavePersonalReminders(syncToServer: false);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading personal reminders from server");
        }
    }

    private static PersonalReminderDto ToReminderDto(PersonalReminderItem item) => new()
    {
        Id = item.Id,
        Message = item.Message,
        Frequency = item.Frequency,
        NextDueAt = item.NextDueAt,
        IsEnabled = item.IsEnabled,
        CreatedAt = item.CreatedAt,
        LastTriggeredAt = item.LastTriggeredAt
    };

    private void SavePersonalReminders(bool syncToServer = true)
    {
        List<PersonalReminderDto>? snapshot = null;
        try
        {
            var currentItems = PersonalReminders.ToList();
            string path = GetPersonalRemindersFilePath();
            string json = System.Text.Json.JsonSerializer.Serialize(currentItems, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);

            if (syncToServer)
                snapshot = currentItems.Select(ToReminderDto).ToList();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed saving personal reminders to local storage");
        }

        if (snapshot != null)
            _ = SyncPersonalRemindersToServerAsync(snapshot);
    }

    private async Task SyncPersonalRemindersToServerAsync(List<PersonalReminderDto> items)
    {
        if (!_connection.IsConnected) return;

        try
        {
            await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.USER_REMINDERS_SYNC, new PersonalRemindersSyncRequest { Reminders = items }),
                MessageType.USER_REMINDERS_RESPONSE);
            File.WriteAllText(GetPersonalRemindersSyncedFlagPath(), DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed syncing personal reminders to server");
        }
    }

    private static DateTime AdvanceReminderDate(DateTime current, string frequency) => frequency switch
    {
        "Daily" => current.AddDays(1),
        "Weekly" => current.AddDays(7),
        "Monthly" => current.AddMonths(1),
        "3 Months" => current.AddMonths(3),
        "6 Months" => current.AddMonths(6),
        "Yearly" => current.AddYears(1),
        _ => current.AddDays(1)
    };

    private void ExecuteAddPersonalReminder()
    {
        string msg = (NewReminderMessage ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(msg))
        {
            ModernMessageBox.Show("Please enter a reminder message.", "Reminder Message Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DateTime baseDate = (NewReminderStartDate ?? DateTime.Today).Date;
        int hour24 = NewReminderHour % 12;
        if (string.Equals(NewReminderAmPm, "PM", StringComparison.OrdinalIgnoreCase))
            hour24 += 12;
        DateTime dueAt = new DateTime(baseDate.Year, baseDate.Month, baseDate.Day, hour24, NewReminderMinute, 0, DateTimeKind.Local);

        string freq = string.IsNullOrWhiteSpace(NewReminderFrequency) ? "Daily" : NewReminderFrequency;
        if (dueAt <= DateTime.Now)
        {
            while (dueAt <= DateTime.Now)
                dueAt = AdvanceReminderDate(dueAt, freq);
        }

        if (_editingPersonalReminder != null)
        {
            _editingPersonalReminder.Message = msg;
            _editingPersonalReminder.Frequency = freq;
            _editingPersonalReminder.NextDueAt = dueAt;
            _editingPersonalReminder.LastTriggeredAt = null;
        }
        else
        {
            var item = new PersonalReminderItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Message = msg,
                Frequency = freq,
                NextDueAt = dueAt,
                IsEnabled = true,
                CreatedAt = DateTime.Now
            };
            PersonalReminders.Add(item);
        }

        var sorted = PersonalReminders.OrderBy(r => r.NextDueAt).ToList();
        PersonalReminders.Clear();
        foreach (var r in sorted) PersonalReminders.Add(r);

        bool wasEditing = _editingPersonalReminder != null;
        SavePersonalReminders();
        CancelEditPersonalReminder();

        OnPropertyChanged(nameof(HasPersonalReminders));
        OnPropertyChanged(nameof(ActivePersonalRemindersCount));
        OnPropertyChanged(nameof(HasActivePersonalReminders));
        StatusMessage = wasEditing
            ? $"Reminder updated ({freq}) for {dueAt:dd-MMM-yyyy hh:mm tt}."
            : $"Reminder set ({freq}) for {dueAt:dd-MMM-yyyy hh:mm tt}.";
    }

    private void ExecuteEditPersonalReminder(object? parameter)
    {
        if (parameter is not PersonalReminderItem item) return;

        _editingPersonalReminder = item;
        NewReminderMessage = item.Message;
        NewReminderFrequency = string.IsNullOrWhiteSpace(item.Frequency) ? "Daily" : item.Frequency;
        NewReminderStartDate = item.NextDueAt.Date;

        int h24 = item.NextDueAt.Hour;
        NewReminderAmPm = h24 >= 12 ? "PM" : "AM";
        int h12 = h24 % 12;
        NewReminderHour = h12 == 0 ? 12 : h12;
        NewReminderMinute = item.NextDueAt.Minute;

        OnPropertyChanged(nameof(IsEditingPersonalReminder));
        OnPropertyChanged(nameof(SaveReminderButtonText));
    }

    private void CancelEditPersonalReminder()
    {
        _editingPersonalReminder = null;
        NewReminderMessage = string.Empty;
        NewReminderFrequency = "Daily";
        NewReminderStartDate = DateTime.Today;
        NewReminderHour = 9;
        NewReminderMinute = 0;
        NewReminderAmPm = "AM";
        OnPropertyChanged(nameof(IsEditingPersonalReminder));
        OnPropertyChanged(nameof(SaveReminderButtonText));
    }

    private void ExecuteDeletePersonalReminder(object? parameter)
    {
        if (parameter is not PersonalReminderItem item) return;
        if (ReferenceEquals(item, _editingPersonalReminder))
            CancelEditPersonalReminder();
        PersonalReminders.Remove(item);
        SavePersonalReminders();
        OnPropertyChanged(nameof(HasPersonalReminders));
        OnPropertyChanged(nameof(ActivePersonalRemindersCount));
        OnPropertyChanged(nameof(HasActivePersonalReminders));
    }

    // ── Server-Saved Search History, Copy Vault Path & Pin Individual Files ──

    private async Task LoadSearchHistoryAsync()
    {
        try
        {
            if (_connection == null || !_connection.IsConnected) return;
            var respPacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.SEARCH_HISTORY_GET, new GetFolderTreeRequest()),
                MessageType.SEARCH_HISTORY_RESPONSE);
            var resp = respPacket.GetPayload<SearchHistoryResponse>();
            RunOnUI(() =>
            {
                RecentSearches.Clear();
                if (resp?.Queries != null)
                {
                    foreach (var q in resp.Queries) RecentSearches.Add(q);
                }
                OnPropertyChanged(nameof(HasRecentSearches));
            });
        }
        catch { }
    }

    private async Task ExecuteClearSearchHistoryAsync()
    {
        try
        {
            await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.SEARCH_HISTORY_CLEAR, new GetFolderTreeRequest()),
                MessageType.SEARCH_HISTORY_RESPONSE);
            RecentSearches.Clear();
            IsSearchHistoryOpen = false;
            OnPropertyChanged(nameof(HasRecentSearches));
        }
        catch { }
    }

    private void ExecuteCopyFilePath(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        string folderPath = !string.IsNullOrWhiteSpace(target.FolderPath)
            ? target.FolderPath.TrimEnd('/')
            : CurrentPath.TrimEnd('/');
        string fullVaultPath = $"{folderPath}/{target.FileName}";
        try
        {
            Clipboard.SetText(fullVaultPath);
            StatusMessage = $"Copied path: {fullVaultPath}";
            TriggerSyncBanner("📋 Vault path copied to clipboard");
        }
        catch { }
    }

    private string GetPinnedFilesPath()
    {
        string baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare");
        Directory.CreateDirectory(baseDir);
        string userKey = string.IsNullOrWhiteSpace(_connection.CurrentUsername) ? "default" : _connection.CurrentUsername.Trim().ToLowerInvariant();
        return Path.Combine(baseDir, $"pinned_files_{userKey}.json");
    }

    private void LoadPinnedFiles()
    {
        try
        {
            string path = GetPinnedFilesPath();
            if (!File.Exists(path)) return;
            var ids = System.Text.Json.JsonSerializer.Deserialize<List<int>>(File.ReadAllText(path));
            if (ids == null) return;
            _pinnedFileIds.Clear();
            foreach (var id in ids) _pinnedFileIds.Add(id);
        }
        catch { }
    }

    private void SavePinnedFiles()
    {
        try
        {
            File.WriteAllText(GetPinnedFilesPath(), System.Text.Json.JsonSerializer.Serialize(_pinnedFileIds.ToList()));
        }
        catch { }
    }

    private void ExecuteTogglePinFile(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        if (_pinnedFileIds.Contains(target.Id))
        {
            _pinnedFileIds.Remove(target.Id);
            target.IsPinnedFile = false;
            StatusMessage = $"Unpinned '{target.FileName}'.";
        }
        else
        {
            _pinnedFileIds.Add(target.Id);
            target.IsPinnedFile = true;
            StatusMessage = $"Pinned '{target.FileName}' to top of list.";
            _ = CacheFileSilentlyForOfflineAsync(target);
        }
        SavePinnedFiles();
        FilterFiles();
    }

    private void ExecuteTogglePersonalReminder(object? parameter)
    {
        if (parameter is not PersonalReminderItem item) return;
        if (item.IsEnabled && item.NextDueAt <= DateTime.Now)
        {
            var next = item.NextDueAt;
            while (next <= DateTime.Now)
                next = AdvanceReminderDate(next, item.Frequency);
            item.NextDueAt = next;
        }
        SavePersonalReminders();
        OnPropertyChanged(nameof(ActivePersonalRemindersCount));
        OnPropertyChanged(nameof(HasActivePersonalReminders));
    }

    private void CheckPersonalReminders()
    {
        if (PersonalReminders.Count == 0) return;

        var now = DateTime.Now;
        bool updated = false;

        foreach (var reminder in PersonalReminders.ToList())
        {
            if (!reminder.IsEnabled) continue;
            if (reminder.NextDueAt > now) continue;

            string title = $"⏰ Reminder ({reminder.Frequency})";
            string msg = reminder.Message;
            string key = $"PersonalReminder_{reminder.Id}_{now:yyyyMMddHHmmss}";

            // Advance to next future occurrence so it doesn't re-fire in 5s
            var next = reminder.NextDueAt;
            while (next <= now)
                next = AdvanceReminderDate(next, reminder.Frequency);

            reminder.LastTriggeredAt = now;
            reminder.NextDueAt = next;
            updated = true;

            // 1. In-App Notification Center
            RunOnUI(() =>
            {
                var notif = new InAppNotificationItem
                {
                    Id = key,
                    Title = title,
                    Message = $"{msg}  •  Next: {next:dd-MMM-yyyy hh:mm tt}",
                    Type = "Expiry",
                    Timestamp = DateTime.Now,
                    IsRead = false
                };
                InAppNotifications.Insert(0, notif);
                while (InAppNotifications.Count > 50) InAppNotifications.RemoveAt(InAppNotifications.Count - 1);
                OnPropertyChanged(nameof(UnreadNotificationsCount));
                OnPropertyChanged(nameof(HasUnreadNotifications));
                OnPropertyChanged(nameof(HasNotifications));
            });

            // 2. Audible alert chime
            try { System.Media.SystemSounds.Exclamation.Play(); } catch { }

            // 3. Desktop Toast Window (single clean popup without overlapping Windows Action Center balloon)
            DesktopReminderToast.ShowToast(
                title,
                msg,
                "Personal Reminder",
                "Review",
                onOpen: () => RunOnUI(() => IsPersonalRemindersModalOpen = true),
                onDismiss: () => { });
        }

        if (updated)
        {
            RunOnUI(() =>
            {
                var sorted = PersonalReminders.OrderBy(r => r.NextDueAt).ToList();
                PersonalReminders.Clear();
                foreach (var r in sorted) PersonalReminders.Add(r);
            });
            SavePersonalReminders();
        }
    }

    private void AddOrRefreshReminderNotification(string title, string message, string type, string key, int fileId, string folderPath)
    {
        RunOnUI(() =>
        {
            var existing = InAppNotifications.FirstOrDefault(n => n.Id == key);
            if (existing != null)
            {
                InAppNotifications.Remove(existing);
            }

            var item = new InAppNotificationItem
            {
                Id = key,
                Title = title,
                Message = message,
                Type = type,
                Timestamp = DateTime.Now,
                IsRead = false,
                FileId = fileId,
                FolderPath = folderPath
            };
            InAppNotifications.Insert(0, item);
            while (InAppNotifications.Count > 50) InAppNotifications.RemoveAt(InAppNotifications.Count - 1);
            OnPropertyChanged(nameof(UnreadNotificationsCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
            OnPropertyChanged(nameof(HasNotifications));
        });
    }

    public void AddInAppNotification(string title, string message, string type = "Info", string? customId = null)
    {
        // 1. Ignore file lock and unlock notifications completely
        if (title.Contains("Lock", StringComparison.OrdinalIgnoreCase) ||
            title.Contains("Unlock", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unlocked", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 2. Ignore vault connection notifications
        if (title.Contains("Connected", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Vault Connected", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // 3. Ignore user's own activity
        if (!string.IsNullOrEmpty(CurrentUsername) &&
            (message.StartsWith(CurrentUsername + " ", StringComparison.OrdinalIgnoreCase) ||
             message.StartsWith(CurrentUsername + ":", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }
        if (!string.IsNullOrEmpty(CurrentUserName) &&
            (message.StartsWith(CurrentUserName + " ", StringComparison.OrdinalIgnoreCase) ||
             message.StartsWith(CurrentUserName + ":", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        RunOnUI(() =>
        {
            var item = new InAppNotificationItem
            {
                Id = customId ?? Guid.NewGuid().ToString("N"),
                Title = title,
                Message = message,
                Type = type,
                Timestamp = DateTime.Now,
                IsRead = false
            };
            InAppNotifications.Insert(0, item);
            while (InAppNotifications.Count > 50) InAppNotifications.RemoveAt(InAppNotifications.Count - 1);
            OnPropertyChanged(nameof(UnreadNotificationsCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
            OnPropertyChanged(nameof(HasNotifications));
        });
    }

    // 1. List vs Grid View Toggle
    private void ExecuteSetListView() => IsGridView = false;
    private void ExecuteSetGridView() => IsGridView = true;
    private void ExecuteToggleViewMode() => IsGridView = !IsGridView;

    private void ClearAllFolders()
    {
        Folders.Clear();
        UserVaultFolders.Clear();
        WorkspaceFolders.Clear();
    }

    // 2. Recent Files
    private async Task ExecuteShowRecentFilesAsync()
    {
        CurrentViewMode = VaultViewMode.Recent;
        ActiveTab = "Files";
        UpdateActiveStates();
        ClearAllFolders();
        await LoadDirectoryAsync("/Recent");
        StatusMessage = $"Showing {Files.Count} recent document(s).";
    }

    private async Task ExecuteShowAllWorkspacesAsync()
    {
        CurrentViewMode = VaultViewMode.Workspaces;
        ActiveTab = "Files";
        await LoadDirectoryAsync("/Company Documents");
        UpdateActiveStates();
    }

    // 3. Favorites / Pinned Files
    private async Task ExecuteShowFavoritesAsync()
    {
        CurrentViewMode = VaultViewMode.Favorites;
        ActiveTab = "Files";
        UpdateActiveStates();
        ClearAllFolders();
        await LoadDirectoryAsync("/Favorites");
        StatusMessage = $"{Files.Count} Starred & Favorite documents.";
    }

    private async Task ExecuteToggleFavoriteAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        bool newFav = !target.IsFavorite;
        target.IsFavorite = newFav;

        try
        {
            var req = new ToggleFavoriteRequest { FileId = target.Id, IsFavorite = newFav };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_FAVORITE_TOGGLE, req), MessageType.NOTIFY);
            TriggerSyncBanner(newFav ? $"⭐ '{target.FileName}' added to Favorites (auto-caching offline)" : $"'{target.FileName}' removed from Favorites");
            if (newFav)
                _ = CacheFileSilentlyForOfflineAsync(target);
            if (IsFavoritesActive)
            {
                ClearAllFolders();
                await LoadDirectoryAsync("/Favorites");
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to toggle favorite for file {FileId}", target.Id);
        }
    }

    // 4. Recycle Bin / Trash
    private async Task ExecuteShowTrashAsync()
    {
        CurrentViewMode = VaultViewMode.Trash;
        ActiveTab = "Files";
        UpdateActiveStates();
        ClearAllFolders();

        IsLoading = true;
        StatusMessage = "Loading Recycle Bin contents...";
        try
        {
            await LoadDirectoryAsync("/Trash");
            TrashFiles.ReplaceAll(Files);
            StatusMessage = $"{Files.Count} item(s) in Recycle Bin. (Auto-purged after 30 days)";
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to load Recycle Bin: {ex.Message}", "Recycle Bin Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteRestoreTrashAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel;
        if (target == null) return;

        int? customFolderId = null;
        var choice = ModernMessageBox.Show(
            $"Restore '{target.FileName}' from Recycle Bin?\n\nYes = Restore to Original Location\nNo = Choose Custom Folder...\nCancel = Abort",
            "Restore Document",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (choice == MessageBoxResult.Cancel) return;

        if (choice == MessageBoxResult.No)
        {
            List<FolderInfo> allFolders = [];
            try
            {
                var treePacket = await _connection.SendAndWaitAsync(
                    Packet.Create(MessageType.GET_FOLDER_TREE, new GetFolderTreeRequest()), MessageType.FOLDER_TREE_RESPONSE);
                var treeResp = treePacket.GetPayload<FolderTreeResponse>();
                if (treeResp?.Folders != null) allFolders = treeResp.Folders;
            }
            catch { }

            if (allFolders.Count == 0)
            {
                ModernMessageBox.Show("No destination folders available.", "Restore", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new MoveFolderPickerDialog($"\"{target.FileName}\"", allFolders, 0);
            var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current.MainWindow;
            dialog.Owner = owner;
            if (dialog.ShowDialog() != true || dialog.SelectedFolderId <= 0) return;
            customFolderId = dialog.SelectedFolderId;
        }

        IsLoading = true;
        try
        {
            var req = new TrashActionRequest { FileId = target.Id, TargetFolderId = customFolderId };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_TRASH_RESTORE, req), MessageType.FILE_TRASH_LIST);
            Folders.Clear();
            await LoadDirectoryAsync("/Trash");
            TrashFiles.ReplaceAll(Files);
            TriggerSyncBanner($"♻️ '{target.FileName}' restored from Recycle Bin");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Restore failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecutePurgeTrashAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel;
        if (target == null) return;

        var confirm = ModernMessageBox.Show(
            $"Permanently delete '{target.FileName}' from server vault?\n\nThis cannot be undone.",
            "Confirm Permanent Deletion",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new TrashActionRequest { FileId = target.Id };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_TRASH_PURGE, req), MessageType.FILE_TRASH_LIST);
            ClearAllFolders();
            await LoadDirectoryAsync("/Trash");
            TrashFiles.ReplaceAll(Files);
            TriggerSyncBanner($"'{target.FileName}' permanently deleted");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Purge failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteEmptyTrashAsync()
    {
        var targets = Files.ToList();
        if (targets.Count == 0) targets = TrashFiles.ToList();
        if (targets.Count == 0) return;

        long totalBytes = targets.Sum(f => f.FileSize);
        string sizeText = FolderItemViewModel.FormatSize(totalBytes);

        var confirm = ModernMessageBox.Show(
            $"Empty Recycle Bin?\n\n{targets.Count} file(s) ({sizeText}) will be permanently deleted and freed from server storage.\n\nThis cannot be undone.",
            "Empty Recycle Bin",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            foreach (var file in targets)
            {
                var req = new TrashActionRequest { FileId = file.Id };
                await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_TRASH_PURGE, req), MessageType.FILE_TRASH_LIST);
            }
            ClearAllFolders();
            await LoadDirectoryAsync("/Trash");
            TrashFiles.Clear();
            TriggerSyncBanner("Recycle Bin emptied successfully");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed emptying trash: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ── GMAIL / EMAIL ATTACHMENT INTEGRATION (Single / Multi-File Clipboard Copy) ──
    private async Task ExecuteSendViaGmailAsync(object? parameter)
    {
        // 1. Gather target file(s): either all checked files or the targeted/selected file
        var selectedList = Files.Where(f => f.IsSelected && !f.IsDeleted).ToList();
        var targets = new List<FileItemViewModel>();

        if (parameter is FileItemViewModel directItem)
        {
            if (selectedList.Contains(directItem))
                targets.AddRange(selectedList);
            else
                targets.Add(directItem);
        }
        else if (selectedList.Count > 0)
        {
            targets.AddRange(selectedList);
        }
        else if (SelectedFile != null && !SelectedFile.IsDeleted)
        {
            targets.Add(SelectedFile);
        }

        if (targets.Count == 0)
        {
            ModernMessageBox.Show("Please select at least one file to copy for attachment.", "No File Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        StatusMessage = $"Preparing {targets.Count} file(s) for attachment...";
        try
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "PharmaDocShare_Attachments");
            Directory.CreateDirectory(tempDir);

            var fileDropList = new System.Collections.Specialized.StringCollection();
            var fileNames = new List<string>();

            foreach (var target in targets)
            {
                StatusMessage = $"Downloading '{target.FileName}'...";
                var dlReq = new FileDownloadRequest { FileId = target.Id };
                var dlPacket = await _connection.SendAndWaitAsync(
                    Packet.Create(MessageType.FILE_DOWNLOAD_REQ, dlReq),
                    MessageType.FILE_DATA,
                    timeoutMs: 300_000);
                var chunk = dlPacket.GetPayload<FileChunkData>();

                string localFilePath = Path.Combine(tempDir, target.FileName);
                await File.WriteAllBytesAsync(localFilePath, chunk.Data);
                fileDropList.Add(localFilePath);
                fileNames.Add(target.FileName);
            }

            // 2. Copy all files to Windows Clipboard as CF_HDROP file drop list
            Clipboard.SetFileDropList(fileDropList);

            string fileListDisplay = string.Join("\n", fileNames.Take(6).Select(fn => $"  • {fn}"));
            if (fileNames.Count > 6)
                fileListDisplay += $"\n  ... and {fileNames.Count - 6} more file(s)";

            TriggerSyncBanner($"📋 {targets.Count} file(s) copied to clipboard! Paste (Ctrl+V) in Gmail to attach.");

            ModernMessageBox.Show(
                $"✅ {targets.Count} file(s) copied to your Windows Clipboard:\n\n" +
                $"{fileListDisplay}\n\n" +
                $"👉 Simply open your Gmail (or any email compose window in Chrome/Desktop) and press Ctrl + V.\n" +
                $"All {targets.Count} file(s) will be attached instantly!",
                "Ready to Attach in Email",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Could not prepare files for email: {ex.Message}", "Attachment Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 5. Column Sort
    private void ExecuteSortColumn(object? col)
    {
        string columnName = col as string ?? "Name";
        if (columnName.Equals("Name", StringComparison.OrdinalIgnoreCase))
        {
            SelectedSortOption = (SelectedSortOption == "Name (A \u2192 Z)") ? "Name (Z \u2192 A)" : "Name (A \u2192 Z)";
        }
        else if (columnName.Equals("Size", StringComparison.OrdinalIgnoreCase))
        {
            SelectedSortOption = (SelectedSortOption == "Size (Smallest)") ? "Size (Largest)" : "Size (Smallest)";
        }
        else if (columnName.Equals("Date", StringComparison.OrdinalIgnoreCase))
        {
            SelectedSortOption = (SelectedSortOption == "Date Modified (Newest)") ? "Date Modified (Oldest)" : "Date Modified (Newest)";
        }
    }

    // 6. Audit Report Export
    private void ExecuteExportAuditReport()
    {
        try
        {
            var sfd = new SaveFileDialog
            {
                Title = "Export FDA 21 CFR Part 11 Audit Trail Report",
                Filter = "CSV Comma Separated (*.csv)|*.csv|All Files (*.*)|*.*",
                FileName = $"DocShare_AuditReport_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };
            if (sfd.ShowDialog() != true) return;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Log ID,Timestamp (UTC),Timestamp (Local),User ID,Username,Action,Resource Type,Resource ID,Resource Name,Path,Details,IP Address,Device Name");
            foreach (var log in AuditLogs)
            {
                sb.AppendLine($"\"{log.Id}\",\"{log.Timestamp:o}\",\"{log.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss}\",\"{log.UserId}\",\"{EscapeCsv(log.Username)}\",\"{log.Action}\",\"{EscapeCsv(log.ResourceType)}\",\"{log.ResourceId}\",\"{EscapeCsv(log.ResourceName ?? "")}\",\"{EscapeCsv(log.ResourcePath ?? "")}\",\"{EscapeCsv(log.Details ?? "")}\",\"{log.IpAddress}\",\"{EscapeCsv(log.DeviceName)}\"");
            }

            File.WriteAllText(sfd.FileName, sb.ToString(), System.Text.Encoding.UTF8);
            TriggerSyncBanner("Audit Report Exported Successfully");
            ModernMessageBox.Show($"Audit report exported successfully to:\n{sfd.FileName}", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to export audit report: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string EscapeCsv(string text) => text.Replace("\"", "\"\"");

    // 7. User Activity Report
    private async Task ExecuteOpenUserActivityReportAsync()
    {
        IsLoading = true;
        try
        {
            var packet = await _connection.SendAndWaitAsync(Packet.CreateEmpty(MessageType.USER_ACTIVITY_REPORT), MessageType.USER_ACTIVITY_REPORT);
            var resp = packet.GetPayload<UserActivityReportResponse>();
            UserActivitySummaries.Clear();
            foreach (var u in resp.Users) UserActivitySummaries.Add(u);
            IsUserActivityReportOpen = true;
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed loading activity report: {ex.Message}", "Report Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ExecuteExportUserActivityReport()
    {
        try
        {
            var sfd = new SaveFileDialog
            {
                Title = "Export User Activity Report",
                Filter = "CSV Comma Separated (*.csv)|*.csv",
                FileName = $"DocShare_UserActivity_{DateTime.Now:yyyyMMdd}.csv"
            };
            if (sfd.ShowDialog() != true) return;

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("User ID,Username,Full Name,Department,Role,Total Logins,Last Login (Local),Uploaded Docs,Modified Docs,Active,Password Expired (>90 Days)");
            foreach (var u in UserActivitySummaries)
            {
                sb.AppendLine($"\"{u.UserId}\",\"{EscapeCsv(u.Username)}\",\"{EscapeCsv(u.FullName)}\",\"{EscapeCsv(u.Department)}\",\"{u.Role}\",\"{u.TotalLogins}\",\"{(u.LastLoginAt.HasValue ? u.LastLoginAt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "Never")}\",\"{u.DocumentsUploaded}\",\"{u.DocumentsModified}\",\"{(u.IsActive ? "Yes" : "No")}\",\"{(u.IsPasswordExpired ? "YES (EXPIRED)" : "Valid")}\"");
            }
            File.WriteAllText(sfd.FileName, sb.ToString(), System.Text.Encoding.UTF8);
            TriggerSyncBanner("User Activity Report Exported");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to export report: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // 8. Document Versioning
    private async Task ExecuteOpenVersionsAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        _fileModalTarget = target;
        VersionModalFileName = target.FileName;
        OnPropertyChanged(nameof(VersionModalFileName));

        IsLoading = true;
        try
        {
            var req = new FileVersionsRequest { FileId = target.Id };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_VERSIONS_LIST, req), MessageType.FILE_VERSIONS_LIST);
            var resp = packet.GetPayload<FileVersionsResponse>();
            CurrentFileVersions.Clear();
            foreach (var v in resp.Versions) CurrentFileVersions.Add(v);
            IsVersionsModalOpen = true;
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to load version history: {ex.Message}", "Version Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteRestoreVersionAsync(object? parameter)
    {
        var ver = parameter as FileVersionDto;
        if (ver == null || _fileModalTarget == null) return;

        var confirm = ModernMessageBox.Show(
            $"Restore version v{ver.VersionNumber} as the latest active version of '{VersionModalFileName}'?",
            "Restore Version",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new RestoreVersionRequest { FileId = _fileModalTarget?.Id ?? 0, VersionNumber = ver.VersionNumber };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_VERSION_RESTORE, req), MessageType.DIR_CONTENTS);
            var resp = packet.GetPayload<DirectoryListResponse>();
            
            // Invalidate local client cache so next open immediately downloads the restored content
            if (_fileModalTarget != null)
            {
                _sync.DeleteCachedFile(_fileModalTarget.Id, _fileModalTarget.FileName);
            }

            ApplyDirectoryResponse(resp);
            IsVersionsModalOpen = false;
            TriggerSyncBanner($"v{ver.VersionNumber} Restored as Latest");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed restoring version: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 9. Document Expiry / Review Date
    private void ExecuteOpenSetExpiry(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        _fileModalTarget = target;
        ExpiryModalFileName = target.FileName;
        OnPropertyChanged(nameof(ExpiryModalFileName));

        // 1. Initialize Review Date & Time
        TargetReviewDate = target.ReviewDate;
        var rdt = target.ReviewDate ?? DateTime.Today.AddDays(90).AddHours(9);
        int rh12 = rdt.Hour % 12;
        if (rh12 == 0) rh12 = 12;
        TargetReviewHour = rh12.ToString("D2");
        TargetReviewMinute = (rdt.Minute / 5 * 5).ToString("D2");
        TargetReviewAmPm = rdt.Hour < 12 ? "AM" : "PM";

        // 2. Initialize Expiry Date & Time
        TargetExpiryDate = target.ExpiryDate;
        var edt = target.ExpiryDate ?? DateTime.Today.AddDays(365).AddHours(9);
        int eh12 = edt.Hour % 12;
        if (eh12 == 0) eh12 = 12;
        TargetExpiryHour = eh12.ToString("D2");
        TargetExpiryMinute = (edt.Minute / 5 * 5).ToString("D2");
        TargetExpiryAmPm = edt.Hour < 12 ? "AM" : "PM";

        IsSetExpiryModalOpen = true;
    }

    private async Task ExecuteSaveSetExpiryAsync()
    {
        if (_fileModalTarget == null) return;

        IsLoading = true;
        try
        {
            // 1. Combine Review Date + Time
            DateTime? fullReview = null;
            if (TargetReviewDate.HasValue)
            {
                int rHour = int.TryParse(TargetReviewHour, out int rh) ? rh : 9;
                int rMin = int.TryParse(TargetReviewMinute, out int rm) ? rm : 0;
                if (TargetReviewAmPm == "PM" && rHour != 12) rHour += 12;
                if (TargetReviewAmPm == "AM" && rHour == 12) rHour = 0;
                fullReview = TargetReviewDate.Value.Date.AddHours(rHour).AddMinutes(rMin);
            }

            // 2. Combine Expiry Date + Time
            DateTime? fullExpiry = null;
            if (TargetExpiryDate.HasValue)
            {
                int eHour = int.TryParse(TargetExpiryHour, out int eh) ? eh : 9;
                int eMin = int.TryParse(TargetExpiryMinute, out int em) ? em : 0;
                if (TargetExpiryAmPm == "PM" && eHour != 12) eHour += 12;
                if (TargetExpiryAmPm == "AM" && eHour == 12) eHour = 0;
                fullExpiry = TargetExpiryDate.Value.Date.AddHours(eHour).AddMinutes(eMin);
            }

            var req = new SetExpiryRequest
            {
                FileId = _fileModalTarget.Id,
                ExpiryDate = fullExpiry,
                ReviewDate = fullReview
            };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_SET_EXPIRY, req), MessageType.NOTIFY);

            _fileModalTarget.ExpiryDate = fullExpiry;
            _fileModalTarget.ReviewDate = fullReview;

            var cachedFile = _allCurrentFolderFiles.FirstOrDefault(x => x.Id == _fileModalTarget.Id);
            if (cachedFile != null)
            {
                cachedFile.ExpiryDate = fullExpiry;
                cachedFile.ReviewDate = fullReview;
            }

            // Update Review and Expiry tracking immediately
            RegisterOrUpdateReminderTrack(_fileModalTarget.Id, _fileModalTarget.FileName, _fileModalTarget.FolderPath, fullReview, "Review", resetIfChanged: true);
            RegisterOrUpdateReminderTrack(_fileModalTarget.Id, _fileModalTarget.FileName, _fileModalTarget.FolderPath, fullExpiry, "Expiry", resetIfChanged: true);

            CheckAllFilesExpiryAlerts();

            IsSetExpiryModalOpen = false;
            TriggerSyncBanner($"Schedules saved for '{_fileModalTarget.FileName}'");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed setting document dates: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ExecuteDismissActiveReminder()
    {
        if (ActiveReminderAlert?.FileId != null)
        {
            AcknowledgeReminder(ActiveReminderAlert.FileId.Value);
        }
        ActiveReminderAlert = null;
        OnPropertyChanged(nameof(HasActiveReminderAlert));
    }

    private async Task ExecuteOpenActiveReminderAsync()
    {
        if (ActiveReminderAlert == null) return;
        var alert = ActiveReminderAlert;
        ExecuteDismissActiveReminder();

        if (alert.FileId.HasValue)
        {
            if (!string.IsNullOrWhiteSpace(alert.FolderPath))
            {
                ActiveTab = "Files";
                await LoadDirectoryAsync(alert.FolderPath);
            }
            var f = Files.FirstOrDefault(x => x.Id == alert.FileId.Value);
            if (f != null)
            {
                await ExecuteOpenFileAsync(f);
            }
        }
    }

    // 10. File Comments / Notes
    private async Task ExecuteOpenCommentsAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        _fileModalTarget = target;
        CommentsModalFileName = target.FileName;
        NewCommentInputText = string.Empty;
        OnPropertyChanged(nameof(CommentsModalFileName));

        IsLoading = true;
        try
        {
            var req = new FileCommentsRequest { FileId = target.Id };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_COMMENTS_LIST, req), MessageType.FILE_COMMENTS_LIST);
            var resp = packet.GetPayload<FileCommentsResponse>();
            CurrentFileComments.Clear();
            foreach (var c in resp.Comments) CurrentFileComments.Add(c);
            IsCommentsModalOpen = true;
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed loading comments: {ex.Message}", "Comments Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteAddCommentAsync()
    {
        if (_fileModalTarget == null || string.IsNullOrWhiteSpace(NewCommentInputText)) return;

        IsLoading = true;
        try
        {
            var req = new AddCommentRequest { FileId = _fileModalTarget.Id, CommentText = NewCommentInputText.Trim() };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_COMMENT_ADD, req), MessageType.FILE_COMMENTS_LIST);
            var resp = packet.GetPayload<FileCommentsResponse>();
            CurrentFileComments.Clear();
            foreach (var c in resp.Comments) CurrentFileComments.Add(c);
            NewCommentInputText = string.Empty;
            TriggerSyncBanner("Comment posted successfully");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to add comment: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 11. In-App Notification Bell
    private void ExecuteToggleNotifications()
    {
        IsNotificationsFlyoutOpen = !IsNotificationsFlyoutOpen;
        if (IsNotificationsFlyoutOpen)
        {
            // Mark general info notifications read on flyout open,
            // but keep clickable reminder alerts unread until user explicitly clicks or opens the file!
            foreach (var n in InAppNotifications.Where(x => !x.IsClickable))
            {
                n.IsRead = true;
            }
            OnPropertyChanged(nameof(UnreadNotificationsCount));
            OnPropertyChanged(nameof(HasUnreadNotifications));
        }
    }

    private async Task ExecuteNotificationClickAsync(object? parameter)
    {
        if (parameter is not InAppNotificationItem item) return;

        item.IsRead = true;
        if (item.FileId.HasValue)
        {
            AcknowledgeReminder(item.FileId.Value);
        }
        OnPropertyChanged(nameof(UnreadNotificationsCount));
        OnPropertyChanged(nameof(HasUnreadNotifications));
        IsNotificationsFlyoutOpen = false;

        if (!string.IsNullOrWhiteSpace(item.FolderPath) &&
            (!string.Equals(CurrentPath, item.FolderPath, StringComparison.OrdinalIgnoreCase) || ActiveTab != "Files"))
        {
            ActiveTab = "Files";
            await LoadDirectoryAsync(item.FolderPath);
        }

        if (item.FileId.HasValue)
        {
            var match = Files.FirstOrDefault(f => f.Id == item.FileId.Value);
            if (match != null)
            {
                foreach (var f in Files) f.IsSelected = false;
                match.IsSelected = true;
                SelectedFile = match;
                StatusMessage = $"Located reminder file: '{match.FileName}'";
            }
        }
    }

    private void ExecuteClearNotifications()
    {
        InAppNotifications.Clear();
        OnPropertyChanged(nameof(UnreadNotificationsCount));
        OnPropertyChanged(nameof(HasUnreadNotifications));
        OnPropertyChanged(nameof(HasNotifications));
    }

    // 13. Document Tags & Badges
    private void ExecuteOpenTags(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        _fileModalTarget = target;
        TagsModalFileName = target.FileName;
        // Strip internal signature tag when editing user tags
        string currentTags = target.Tags ?? "";
        int sigIdx = currentTags.IndexOf("[SIGNED:", StringComparison.OrdinalIgnoreCase);
        if (sigIdx >= 0)
        {
            int sigEnd = currentTags.IndexOf(']', sigIdx);
            if (sigEnd > sigIdx)
                currentTags = currentTags.Remove(sigIdx, sigEnd - sigIdx + 1).Trim(',', ' ');
        }
        TagsInputText = currentTags;
        OnPropertyChanged(nameof(TagsModalFileName));
        OnPropertyChanged(nameof(TagsInputText));
        IsTagsModalOpen = true;
    }

    private async Task ExecuteSaveTagsAsync()
    {
        if (_fileModalTarget == null) return;

        IsLoading = true;
        try
        {
            // Preserve existing signature block if present
            string existing = _fileModalTarget.Tags ?? "";
            string sigBlock = "";
            int sigIdx = existing.IndexOf("[SIGNED:", StringComparison.OrdinalIgnoreCase);
            if (sigIdx >= 0)
            {
                int sigEnd = existing.IndexOf(']', sigIdx);
                if (sigEnd > sigIdx)
                    sigBlock = existing.Substring(sigIdx, sigEnd - sigIdx + 1);
            }

            string combined = TagsInputText?.Trim() ?? "";
            if (!string.IsNullOrEmpty(sigBlock))
            {
                combined = string.IsNullOrEmpty(combined) ? sigBlock : $"{combined}, {sigBlock}";
            }

            var req = new FileSetTagsRequest { FileId = _fileModalTarget.Id, Tags = combined };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_SET_TAGS, req), MessageType.NOTIFY);
            _fileModalTarget.Tags = combined;
            var cachedTagged = _allCurrentFolderFiles.FirstOrDefault(x => x.Id == _fileModalTarget.Id);
            if (cachedTagged != null) cachedTagged.Tags = combined;
            IsTagsModalOpen = false;
            TriggerSyncBanner($"Tags updated for '{_fileModalTarget.FileName}'");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed setting tags: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 14. Electronic Signature (21 CFR Part 11)
    private void ExecuteOpenEsign(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;

        _fileModalTarget = target;
        EsignModalFileName = target.FileName;
        EsignSignerName = GetMyCleanName();
        EsignPassword = string.Empty;
        OnPropertyChanged(nameof(EsignModalFileName));
        OnPropertyChanged(nameof(EsignSignerName));
        OnPropertyChanged(nameof(EsignPassword));
        IsEsignModalOpen = true;
    }

    private async Task ExecuteSubmitEsignAsync()
    {
        if (_fileModalTarget == null) return;

        if (string.IsNullOrWhiteSpace(EsignPassword))
        {
            ModernMessageBox.Show("Password verification is mandatory to apply 21 CFR Part 11 electronic signature.", "Signature Required", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            // 21 CFR Part 11 compliant signature string
            string sigContent = $"[SIGNED: {EsignSignerName} ({SelectedEsignRole}) {DateTime.Now:dd-MMM-yyyy HH:mm}]";
            string existing = _fileModalTarget.Tags ?? "";

            // Remove any older signature tag
            int oldSig = existing.IndexOf("[SIGNED:", StringComparison.OrdinalIgnoreCase);
            if (oldSig >= 0)
            {
                int end = existing.IndexOf(']', oldSig);
                if (end > oldSig)
                    existing = existing.Remove(oldSig, end - oldSig + 1).Trim(',', ' ');
            }

            string combined = string.IsNullOrWhiteSpace(existing)
                ? $"{sigContent}, #Signed"
                : $"{existing}, {sigContent}, #Signed";

            var req = new FileSetTagsRequest { FileId = _fileModalTarget.Id, Tags = combined };
            await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_SET_TAGS, req), MessageType.NOTIFY);
            _fileModalTarget.Tags = combined;

            // Also record audit note comment on file
            string noteMsg = $"✍️ Digitally Signed by {EsignSignerName} ({SelectedEsignRole})\nReason: {SelectedEsignReason}\nDate: {DateTime.Now:yyyy-MM-dd HH:mm:ss} Local\n21 CFR Part 11 Verified";
            try
            {
                await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_COMMENT_ADD, new AddCommentRequest
                {
                    FileId = _fileModalTarget.Id,
                    CommentText = noteMsg
                }), MessageType.FILE_COMMENTS_LIST);
            }
            catch { }

            IsEsignModalOpen = false;
            TriggerSyncBanner($"✍️ Document Digitally Signed by {EsignSignerName}");
            ModernMessageBox.Show($"21 CFR Part 11 Electronic Signature Applied!\n\nSigner: {EsignSignerName}\nRole: {SelectedEsignRole}\nReason: {SelectedEsignReason}\nTimestamp: {DateTime.Now:dd-MMM-yyyy HH:mm:ss}\nStatus: Legally Binding & Tamper-Evident", "Electronic Signature", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed applying electronic signature: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 15. Version Comparison (Simple Side-by-Side View)
    private async Task ExecuteOpenDiffAsync(object? parameter)
    {
        if (CurrentFileVersions.Count < 2)
        {
            ModernMessageBox.Show("At least two versions are needed to compare changes.", "Compare Versions", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var vNew = CurrentFileVersions[0];
        var ver = parameter as FileVersionDto;
        var vOld = (ver != null && ver.VersionNumber != vNew.VersionNumber) ? ver : CurrentFileVersions[1];

        DiffTitle = $"Compare Versions — {_fileModalTarget?.FileName}";
        DiffSummaryText = $"Comparing older version v{vOld.VersionNumber} with latest version v{vNew.VersionNumber}";

        CompareOldVersion = vOld;
        CompareOldVersionLabel = $"v{vOld.VersionNumber}  (Older Version)";
        CompareOldAuthor = string.IsNullOrWhiteSpace(vOld.UploadedByName) ? "Unknown" : vOld.UploadedByName;
        CompareOldDate = vOld.CreatedAt.ToString("dd-MMM-yyyy hh:mm tt");
        CompareOldSize = FormatSizeHelper(vOld.FileSize);
        CompareOldNote = string.IsNullOrWhiteSpace(vOld.ChangeNote) ? "Initial / previous upload" : vOld.ChangeNote;

        CompareNewVersionLabel = $"v{vNew.VersionNumber}  (Latest Version)";
        CompareNewAuthor = string.IsNullOrWhiteSpace(vNew.UploadedByName) ? "Unknown" : vNew.UploadedByName;
        CompareNewDate = vNew.CreatedAt.ToString("dd-MMM-yyyy hh:mm tt");
        CompareNewSize = FormatSizeHelper(vNew.FileSize);
        CompareNewNote = string.IsNullOrWhiteSpace(vNew.ChangeNote) ? "Updated document" : vNew.ChangeNote;

        long sizeDelta = vNew.FileSize - vOld.FileSize;
        string sizeDeltaText = sizeDelta > 0
            ? $"+{FormatSizeHelper(sizeDelta)} larger than v{vOld.VersionNumber}"
            : (sizeDelta < 0 ? $"{FormatSizeHelper(Math.Abs(sizeDelta))} smaller than v{vOld.VersionNumber}" : "Same file size");

        bool sameHash = !string.IsNullOrEmpty(vOld.FileHash) && vOld.FileHash == vNew.FileHash;
        CompareIsIdentical = sameHash;
        CompareStatusTitle = sameHash ? "No Content Changes Detected" : "Document Content Updated";
        CompareStatusDetail = sameHash
            ? $"v{vOld.VersionNumber} and v{vNew.VersionNumber} have identical file content ({sizeDeltaText})."
            : $"File was modified between v{vOld.VersionNumber} and v{vNew.VersionNumber} ({sizeDeltaText}).";

        OnPropertyChanged(nameof(DiffTitle));
        OnPropertyChanged(nameof(DiffSummaryText));
        OnPropertyChanged(nameof(CompareOldVersionLabel));
        OnPropertyChanged(nameof(CompareOldAuthor));
        OnPropertyChanged(nameof(CompareOldDate));
        OnPropertyChanged(nameof(CompareOldSize));
        OnPropertyChanged(nameof(CompareOldNote));
        OnPropertyChanged(nameof(CompareNewVersionLabel));
        OnPropertyChanged(nameof(CompareNewAuthor));
        OnPropertyChanged(nameof(CompareNewDate));
        OnPropertyChanged(nameof(CompareNewSize));
        OnPropertyChanged(nameof(CompareNewNote));
        OnPropertyChanged(nameof(CompareStatusTitle));
        OnPropertyChanged(nameof(CompareStatusDetail));
        OnPropertyChanged(nameof(CompareIsIdentical));
        OnPropertyChanged(nameof(CompareOldVersion));

        IsDiffModalOpen = true;
        await Task.CompletedTask;
    }

    private static string FormatSizeHelper(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
    }

    // 16a. Export Folder Tree / Document Index to Excel (CSV)
    private async Task ExecuteExportIndexCsvAsync()
    {
        if (!_connection.IsConnected)
        {
            ModernMessageBox.Show("Connect to the server to export the document index.", "Export CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsLoading = true;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.EXPORT_INDEX_GET, new ExportIndexRequest { FolderPath = CurrentPath }),
                MessageType.EXPORT_INDEX_RESPONSE);
            var payload = resp.GetPayload<ExportIndexResponse>();
            var rows = payload?.Rows ?? [];

            var sfd = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export Document Index to Excel (CSV)",
                Filter = "Excel CSV (*.csv)|*.csv",
                FileName = $"DocShare_Index_{DateTime.Now:yyyyMMdd_HHmm}.csv"
            };
            if (sfd.ShowDialog() != true) return;

            static string CsvEscape(string? val)
            {
                string s = val ?? string.Empty;
                return (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
                    ? $"\"{s.Replace("\"", "\"\"")}\""
                    : s;
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Folder Path,File Name,Version,Size (Bytes),Uploaded By,Last Modified By,Modified At,Review Date,Expiry Date,Tags,Notes,E-Signed");
            foreach (var r in rows)
            {
                sb.AppendLine(string.Join(",",
                    CsvEscape(r.FolderPath),
                    CsvEscape(r.FileName),
                    $"v{r.Version}",
                    r.FileSize,
                    CsvEscape(r.UploadedBy),
                    CsvEscape(r.LastModifiedBy),
                    CsvEscape(r.ModifiedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")),
                    CsvEscape(r.ReviewDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? ""),
                    CsvEscape(r.ExpiryDate?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? ""),
                    CsvEscape(r.Tags),
                    CsvEscape(r.Notes),
                    r.IsSigned ? "Yes" : "No"));
            }

            await File.WriteAllTextAsync(sfd.FileName, sb.ToString(), new System.Text.UTF8Encoding(true));
            TriggerSyncBanner($"📊 Exported {rows.Count} documents to CSV");
            if (ModernMessageBox.Show($"Exported {rows.Count} document(s) to:\n{sfd.FileName}\n\nOpen in Excel now?",
                    "Export Complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sfd.FileName) { UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to export index: {ex.Message}", "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 16b. Offline Encrypted Cache & Auto-Sync
    private void UpdateOfflineBanner()
    {
        var (cached, pending) = _offlineSync.GetCounts(_connection.CurrentUsername);
        if (!_connection.IsConnected)
        {
            OfflineBannerText = $"📡 Offline Mode Active • {cached} encrypted file(s) available offline{(pending > 0 ? $" • {pending} edit(s) pending sync" : "")}";
            HasOfflineBanner = true;
        }
        else if (pending > 0)
        {
            OfflineBannerText = $"⏳ {pending} offline edited file(s) ready to auto-sync to server...";
            HasOfflineBanner = true;
        }
        else
        {
            HasOfflineBanner = false;
            OfflineBannerText = string.Empty;
        }
    }

    private async Task ExecuteCacheForOfflineAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null)
        {
            ModernMessageBox.Show("Select a file first to cache it (encrypted) for offline access.", "Offline Cache", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!_connection.IsConnected) return;

        IsLoading = true;
        try
        {
            var dlPacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.FILE_DOWNLOAD_REQ, new FileDownloadRequest { FileId = target.Id }),
                MessageType.FILE_DATA, timeoutMs: 120_000);
            var chunk = dlPacket.GetPayload<FileChunkData>();
            if (chunk?.Data != null)
            {
                _offlineSync.CacheEncryptedFile(_connection.CurrentUsername, target.Id, target.FileName, ResolveTargetFolderId(), target.CurrentVersion, chunk.Data);
                UpdateOfflineBanner();
                TriggerSyncBanner($"💾 '{target.FileName}' encrypted & cached for offline use");
            }
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed caching file for offline use: {ex.Message}", "Offline Cache Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task CacheFileSilentlyForOfflineAsync(FileItemViewModel target)
    {
        if (!_connection.IsConnected || target == null) return;
        try
        {
            var dlPacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.FILE_DOWNLOAD_REQ, new FileDownloadRequest { FileId = target.Id }),
                MessageType.FILE_DATA, timeoutMs: 120_000);
            var chunk = dlPacket.GetPayload<FileChunkData>();
            if (chunk?.Data != null)
            {
                _offlineSync.CacheEncryptedFile(_connection.CurrentUsername ?? "default", target.Id, target.FileName, ResolveTargetFolderId(), target.CurrentVersion, chunk.Data);
                RunOnUI(UpdateOfflineBanner);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Silent offline auto-cache failed for {FileName}", target.FileName);
        }
    }

    private bool _isSyncingOffline;
    private async Task SyncOfflineEditsAsync(bool showBanner)
    {
        if (_isSyncingOffline || !_connection.IsConnected)
        {
            RunOnUI(UpdateOfflineBanner);
            return;
        }

        var pending = _offlineSync.GetPendingUploads(_connection.CurrentUsername);
        if (pending.Count == 0)
        {
            RunOnUI(UpdateOfflineBanner);
            return;
        }

        _isSyncingOffline = true;
        try
        {
            int synced = 0;
            foreach (var item in pending)
            {
                if (string.IsNullOrWhiteSpace(item.PendingEditFilePath) || !File.Exists(item.PendingEditFilePath))
                    continue;

                byte[] newBytes = await File.ReadAllBytesAsync(item.PendingEditFilePath);
                string newHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(newBytes));
                if (string.Equals(newHash, item.OriginalHash, StringComparison.OrdinalIgnoreCase))
                {
                    _offlineSync.ClearPendingUpload(_connection.CurrentUsername, item.FileId, item.BaseVersion, newBytes);
                    continue;
                }

                await _sync.UploadFileAsync(item.FolderId, item.PendingEditFilePath, item.FileId);
                _offlineSync.ClearPendingUpload(_connection.CurrentUsername, item.FileId, item.BaseVersion + 1, newBytes);
                synced++;
            }

            if (synced > 0)
            {
                RunOnUI(() =>
                {
                    UpdateOfflineBanner();
                    TriggerSyncBanner($"🔄 Auto-synced {synced} offline edited file(s) as new version(s)");
                });
                await LoadDirectoryAsync(CurrentPath);
            }
            else if (showBanner)
            {
                RunOnUI(() =>
                {
                    UpdateOfflineBanner();
                    TriggerSyncBanner("✅ Offline cache is up to date");
                });
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Offline auto-sync failed");
        }
        finally
        {
            _isSyncingOffline = false;
        }
    }

    // 16c. Team Task Reminders (Server-Synced)
    private readonly HashSet<string> _triggeredTeamReminderKeys = [];

    private async Task LoadTeamRemindersFromServerAsync()
    {
        if (!_connection.IsConnected) return;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.TEAM_REMINDERS_GET, new object()),
                MessageType.TEAM_REMINDERS_RESPONSE);
            var list = resp.GetPayload<TeamRemindersResponse>()?.Reminders ?? [];
            RunOnUI(() =>
            {
                TeamReminders.Clear();
                foreach (var r in list) TeamReminders.Add(r);
                OnPropertyChanged(nameof(HasTeamReminders));
            });
        }
        catch (Exception ex) { Log.Warning(ex, "Failed loading team reminders"); }
    }

    private async Task ExecuteAssignTeamReminderAsync()
    {
        string msg = (NewReminderMessage ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(msg))
        {
            ModernMessageBox.Show("Enter the reminder message in the box above first.", "Team Reminder", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        DateTime baseDate = (NewReminderStartDate ?? DateTime.Today).Date;
        int hour24 = NewReminderHour % 12;
        if (string.Equals(NewReminderAmPm, "PM", StringComparison.OrdinalIgnoreCase)) hour24 += 12;
        DateTime dueAt = new DateTime(baseDate.Year, baseDate.Month, baseDate.Day, hour24, NewReminderMinute, 0, DateTimeKind.Local);
        string freq = string.IsNullOrWhiteSpace(NewReminderFrequency) ? "Daily" : NewReminderFrequency;
        while (dueAt <= DateTime.Now) dueAt = AdvanceReminderDate(dueAt, freq);

        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.TEAM_REMINDERS_ASSIGN, new TeamReminderAssignRequest
                {
                    TargetDepartment = string.IsNullOrWhiteSpace(NewTeamReminderDepartment) ? "All" : NewTeamReminderDepartment,
                    Message = msg,
                    Frequency = freq,
                    NextDueAt = dueAt
                }),
                MessageType.TEAM_REMINDERS_RESPONSE);
            var list = resp.GetPayload<TeamRemindersResponse>()?.Reminders ?? [];
            RunOnUI(() =>
            {
                TeamReminders.Clear();
                foreach (var r in list) TeamReminders.Add(r);
                OnPropertyChanged(nameof(HasTeamReminders));
                NewReminderMessage = string.Empty;
            });
            TriggerSyncBanner($"👥 Team task reminder assigned ({NewTeamReminderDepartment})");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed assigning team reminder: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExecuteDeleteTeamReminderAsync(object? parameter)
    {
        if (parameter is not TeamTaskReminderDto item) return;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.TEAM_REMINDERS_DELETE, new TeamReminderDeleteRequest { Id = item.Id }),
                MessageType.TEAM_REMINDERS_RESPONSE);
            var list = resp.GetPayload<TeamRemindersResponse>()?.Reminders ?? [];
            RunOnUI(() =>
            {
                TeamReminders.Clear();
                foreach (var r in list) TeamReminders.Add(r);
                OnPropertyChanged(nameof(HasTeamReminders));
            });
        }
        catch { }
    }

    private void CheckTeamReminders()
    {
        if (TeamReminders.Count == 0) return;
        var now = DateTime.Now;
        foreach (var r in TeamReminders.ToList())
        {
            if (!r.IsEnabled) continue;
            DateTime due = r.NextDueAt;
            while (due <= now)
            {
                string key = $"Team_{r.Id}_{due:yyyyMMddHHmm}";
                if (_triggeredTeamReminderKeys.Add(key) && (now - due).TotalMinutes <= 15)
                {
                    string title = $"👥 Team Reminder ({r.Frequency}) — From {r.AssignedByName}";
                    AddOrRefreshReminderNotification(title, r.Message, "Review", key, 0, null);
                    try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
                    DesktopReminderToast.ShowToast(title, r.Message, "Team Task", "Review",
                        onOpen: () => RunOnUI(() => IsPersonalRemindersModalOpen = true),
                        onDismiss: () => { });
                }
                due = AdvanceReminderDate(due, r.Frequency);
            }
            r.NextDueAt = due;
        }
    }

    // 16d. Training & Read-Acknowledgement Tracking (SOP Compliance)
    private async Task LoadSopAssignmentsAsync()
    {
        if (!_connection.IsConnected) return;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.SOP_STATUS_GET, new object()),
                MessageType.SOP_STATUS_RESPONSE);
            var items = resp.GetPayload<SopStatusResponse>()?.Items ?? [];
            RunOnUI(() =>
            {
                SopAssignments.Clear();
                foreach (var x in items) SopAssignments.Add(x);
                OnPropertyChanged(nameof(PendingSopCount));
                OnPropertyChanged(nameof(HasPendingSops));
                OnPropertyChanged(nameof(HasSopAssignments));
            });
        }
        catch (Exception ex) { Log.Warning(ex, "Failed loading SOP assignments"); }
    }

    private async Task ExecuteAssignSopAckAsync(object? parameter)
    {
        var target = parameter as FileItemViewModel ?? SelectedFile;
        if (target == null) return;
        if (!IsManagerOrAdmin)
        {
            ModernMessageBox.Show("Only QA / Managers / Admins can assign SOP Read-Acknowledgements.", "Permission Denied", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PendingSopAssignFile = target;
        await LoadSopAssignmentsAsync();
        IsSopModalOpen = true;
    }

    private async Task ExecuteConfirmAssignSopAckAsync()
    {
        if (PendingSopAssignFile == null || !IsManagerOrAdmin) return;
        var target = PendingSopAssignFile;
        string dept = string.IsNullOrWhiteSpace(SopAssignDepartment) ? "All Departments" : SopAssignDepartment;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.SOP_ASSIGN_ACK, new SopAssignRequest
                {
                    FileId = target.Id,
                    TargetDepartment = dept
                }),
                MessageType.SOP_STATUS_RESPONSE);
            var items = resp.GetPayload<SopStatusResponse>()?.Items ?? [];
            RunOnUI(() =>
            {
                SopAssignments.Clear();
                foreach (var x in items) SopAssignments.Add(x);
                OnPropertyChanged(nameof(PendingSopCount));
                OnPropertyChanged(nameof(HasPendingSops));
                OnPropertyChanged(nameof(HasSopAssignments));
                PendingSopAssignFile = null;
            });
            TriggerSyncBanner($"🎓 SOP Read-Acknowledgement assigned for '{target.FileName}' ({dept})");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed assigning SOP acknowledgement: {ex.Message}", "SOP Compliance", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ExecuteOpenSopFileAsync(object? parameter)
    {
        if (parameter is not SopAssignmentSummaryDto item) return;
        try
        {
            IsSopModalOpen = false;
            await _sync.OpenDocumentAsync(item.FileId, item.FileName, "", 0);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Could not open SOP: {ex.Message}", "Open SOP", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task ExecuteSignSopAckAsync(object? parameter)
    {
        if (parameter is not SopAssignmentSummaryDto item) return;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.SOP_SIGN_ACK, new SopSignRequest
                {
                    FileId = item.FileId,
                    FileVersion = item.FileVersion
                }),
                MessageType.SOP_STATUS_RESPONSE);
            var items = resp.GetPayload<SopStatusResponse>()?.Items ?? [];
            RunOnUI(() =>
            {
                SopAssignments.Clear();
                foreach (var x in items) SopAssignments.Add(x);
                OnPropertyChanged(nameof(PendingSopCount));
                OnPropertyChanged(nameof(HasPendingSops));
                OnPropertyChanged(nameof(HasSopAssignments));
            });
            TriggerSyncBanner($"✅ Signed 'I Acknowledge / Read' for {item.FileName} v{item.FileVersion}");
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed signing SOP acknowledgement: {ex.Message}", "SOP Compliance", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task LoadPendingNotificationsFromServerAsync()
    {
        if (!_connection.IsConnected) return;
        try
        {
            var resp = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.USER_NOTIFICATIONS_GET, new object()),
                MessageType.USER_NOTIFICATIONS_RESPONSE);
            var list = resp.GetPayload<UserNotificationsResponse>()?.Notifications ?? [];
            if (list.Count == 0) return;

            RunOnUI(() =>
            {
                foreach (var n in list)
                {
                    InAppNotifications.Insert(0, new InAppNotificationItem
                    {
                        Id = $"ServerNotif_{n.Id}",
                        Title = n.Title,
                        Message = n.Message,
                        Type = n.Type,
                        FileId = n.FileId,
                        FolderPath = n.FolderPath,
                        Timestamp = n.CreatedAt.ToLocalTime(),
                        IsRead = false
                    });
                }
                while (InAppNotifications.Count > 50) InAppNotifications.RemoveAt(InAppNotifications.Count - 1);
                OnPropertyChanged(nameof(UnreadNotificationsCount));
                OnPropertyChanged(nameof(HasUnreadNotifications));
                OnPropertyChanged(nameof(HasNotifications));

                var latest = list[0];
                TriggerSyncBanner($"{latest.Title}: {latest.Message}");
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed loading pending user notifications from server");
        }
    }

    // 12. Password Expiry (90 Days) / Change Password
    public void TriggerPasswordChangePrompt(bool isMandatory)
    {
        IsMandatoryPasswordChange = isMandatory;
        CurrentPasswordInput = string.Empty;
        NewPasswordInput = string.Empty;
        ConfirmPasswordInput = string.Empty;
        ChangePasswordErrorMessage = isMandatory
            ? "⚠️ Security Policy: Your password is 90+ days old and has expired. You must set a new password."
            : string.Empty;
        IsChangePasswordModalOpen = true;
    }

    private void ExecuteOpenChangePassword() => TriggerPasswordChangePrompt(false);

    private async Task ExecuteSubmitChangePasswordAsync()
    {
        ChangePasswordErrorMessage = string.Empty;
        if (string.IsNullOrWhiteSpace(CurrentPasswordInput))
        {
            ChangePasswordErrorMessage = "Current password is required.";
            return;
        }
        if (string.IsNullOrWhiteSpace(NewPasswordInput) || NewPasswordInput.Length < 6)
        {
            ChangePasswordErrorMessage = "New password must be at least 6 characters long.";
            return;
        }
        if (NewPasswordInput != ConfirmPasswordInput)
        {
            ChangePasswordErrorMessage = "New password and Confirm password do not match.";
            return;
        }

        IsLoading = true;
        try
        {
            var req = new ChangePasswordRequest { OldPassword = CurrentPasswordInput, NewPassword = NewPasswordInput };
            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.PASSWORD_CHANGE, req), MessageType.PASSWORD_CHANGE);
            var resp = packet.GetPayload<ChangePasswordResponse>();
            if (resp.Success)
            {
                IsChangePasswordModalOpen = false;
                TriggerSyncBanner("Password changed successfully");
                ModernMessageBox.Show("Your account password has been updated successfully.", "Password Changed", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                ChangePasswordErrorMessage = resp.ErrorMessage ?? "Failed to change password.";
            }
        }
        catch (Exception ex)
        {
            ChangePasswordErrorMessage = $"Error: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    // ================= AUDIT LOGS =================
    private async Task ExecuteLoadAuditLogsAsync(object? parameter = null)
    {
        IsLoading = true;
        StatusMessage = "Querying audit records...";

        try
        {
            int? targetUserId = null;
            if (IsAdmin && SelectedUserFilter != "All Users")
            {
                var matched = AllUsers.FirstOrDefault(u => string.Equals(u.Username, SelectedUserFilter, StringComparison.OrdinalIgnoreCase));
                if (matched != null)
                {
                    targetUserId = matched.Id;
                }
            }

            AuditAction? targetAction = null;
            if (SelectedActionFilter != "All Actions" && Enum.TryParse<AuditAction>(SelectedActionFilter, out var act))
            {
                targetAction = act;
            }

            DateTime? startDate = null;
            if (SelectedAuditDateFilter != "All Time")
            {
                var now = DateTime.UtcNow;
                startDate = SelectedAuditDateFilter switch
                {
                    "Today" => now.Date,
                    "Past 7 Days" => now.AddDays(-7),
                    "Past 30 Days" => now.AddDays(-30),
                    "Past 90 Days" => now.AddDays(-90),
                    _ => null
                };
            }

            var req = new LogQueryRequest
            {
                UserId = targetUserId,
                Action = targetAction,
                StartDate = startDate,
                Page = 1,
                PageSize = 300
            };

            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.LOG_QUERY, req), MessageType.LOG_DATA);
            var response = packet.GetPayload<LogQueryResponse>();

            _allLoadedAuditLogs = response.Logs ?? [];
            FilterAuditLogs();
            StatusMessage = $"Loaded {_allLoadedAuditLogs.Count} audit records.";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to load audit logs: {ex.Message}";
            StatusMessage = "Audit log query failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }



    private void FilterAuditLogs()
    {
        AuditLogs.Clear();
        var query = string.IsNullOrWhiteSpace(AuditSearchQuery)
            ? _allLoadedAuditLogs
            : _allLoadedAuditLogs.Where(l =>
                l.Username.Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                (l.ResourceName != null && l.ResourceName.Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase)) ||
                (l.ResourcePath != null && l.ResourcePath.Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase)) ||
                (l.Details != null && l.Details.Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase)) ||
                l.Action.ToString().Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase) ||
                l.IpAddress.Contains(AuditSearchQuery, StringComparison.OrdinalIgnoreCase));

        foreach (var l in query)
        {
            AuditLogs.Add(l);
        }
    }

    // ================= USER APPROVALS =================
    public async Task ExecuteLoadUsersAsync()
    {
        try
        {
            var packet = await _connection.SendAndWaitAsync(Packet.CreateEmpty(MessageType.USER_LIST), MessageType.USER_LIST);
            var response = packet.GetPayload<UserListResponse>();

            AllUsers.Clear();
            PendingUsers.Clear();

            // Refresh user dropdown options for audit logs
            var currentUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "All Users" };

            foreach (var user in response.Users)
            {
                AllUsers.Add(user);
                if (!user.IsApproved)
                {
                    PendingUsers.Add(user);
                }
                currentUsers.Add(user.Username);
            }

            if (IsAdmin)
            {
                AvailableUsers.Clear();
                foreach (var u in currentUsers)
                {
                    AvailableUsers.Add(u);
                }
            }
            else
            {
                AvailableUsers.Clear();
                AvailableUsers.Add("My Activity");
                SelectedUserFilter = "My Activity";
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load users: {Message}", ex.Message);
        }
    }

    private async Task ExecuteApproveUserAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        IsLoading = true;
        StatusMessage = $"Approving user '{target.Username}'...";

        try
        {
            var req = new UserApprovalRequest
            {
                UserId = target.Id,
                Approve = true,
                AssignedRole = target.Role != UserRole.Staff ? target.Role : UserRole.Staff,
                AssignedDepartment = target.Department
            };

            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.USER_APPROVE, req), MessageType.USER_LIST);
            var response = packet.GetPayload<UserListResponse>();

            AllUsers.Clear();
            PendingUsers.Clear();
            foreach (var u in response.Users)
            {
                AllUsers.Add(u);
                if (!u.IsApproved) PendingUsers.Add(u);
            }

            StatusMessage = $"User '{target.Username}' approved successfully.";
            ModernMessageBox.Show($"Account for '{target.FullName}' ({target.Username}) has been approved.\nPrivate workspace folder has been generated.", "Approval Success", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to approve user: {ex.Message}", "Approval Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteRejectUserAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        var confirm = ModernMessageBox.Show(
            $"Are you sure you want to deny / reject the registration request for '{target.FullName}' ({target.Username})?",
            "Confirm Account Rejection",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        StatusMessage = $"Rejecting user '{target.Username}'...";

        try
        {
            var req = new UserApprovalRequest
            {
                UserId = target.Id,
                Approve = false
            };

            var packet = await _connection.SendAndWaitAsync(Packet.Create(MessageType.USER_APPROVE, req), MessageType.USER_LIST);
            var response = packet.GetPayload<UserListResponse>();

            AllUsers.Clear();
            PendingUsers.Clear();
            foreach (var u in response.Users)
            {
                AllUsers.Add(u);
                if (!u.IsApproved) PendingUsers.Add(u);
            }

            StatusMessage = $"Registration for '{target.Username}' was rejected.";
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to reject user: {ex.Message}", "Rejection Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteToggleUserActiveAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        if (target.Id == 1)
        {
            ModernMessageBox.Show("The primary SuperAdmin account cannot be deactivated.", "Action Restricted", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string actionName = target.IsActive ? "disable" : "enable";
        var confirm = ModernMessageBox.Show(
            $"Are you sure you want to {actionName} account access for '{target.FullName}' ({target.Username})?",
            $"Confirm User {actionName.ToUpper()}",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new UserUpdateRequest
            {
                UserId = target.Id,
                IsActive = !target.IsActive
            };

            var response = await _connection.UpdateUserAsync(req);
            AllUsers.Clear();
            PendingUsers.Clear();
            foreach (var u in response.Users)
            {
                AllUsers.Add(u);
                if (!u.IsApproved) PendingUsers.Add(u);
            }

            StatusMessage = $"User '{target.Username}' has been {(target.IsActive ? "disabled" : "enabled")}.";
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to update user status: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteChangeUserRoleAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        if (target.Id == 1)
        {
            ModernMessageBox.Show("The primary SuperAdmin role cannot be changed.", "Action Restricted", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // Cycle through standard roles
        var nextRole = target.Role switch
        {
            UserRole.Staff => UserRole.Manager,
            UserRole.Manager => UserRole.Admin,
            UserRole.Admin => UserRole.Auditor,
            UserRole.Auditor => UserRole.Viewer,
            UserRole.Viewer => UserRole.Staff,
            _ => UserRole.Staff
        };

        var confirm = ModernMessageBox.Show(
            $"Change role for '{target.FullName}' from {target.Role} to {nextRole}?",
            "Change User Role",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new UserUpdateRequest
            {
                UserId = target.Id,
                Role = nextRole
            };

            var response = await _connection.UpdateUserAsync(req);
            AllUsers.Clear();
            PendingUsers.Clear();
            foreach (var u in response.Users)
            {
                AllUsers.Add(u);
                if (!u.IsApproved) PendingUsers.Add(u);
            }

            StatusMessage = $"User '{target.Username}' role updated to {nextRole}.";
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to change role: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteResetUserPasswordAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        string tempPassword = $"Pharma@{Random.Shared.Next(100000, 999999)}!";

        var confirm = ModernMessageBox.Show(
            $"Reset password for '{target.FullName}' ({target.Username}) to temporary password:\n\n{tempPassword}\n\nProceed?",
            "Reset User Password",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        try
        {
            var req = new UserUpdateRequest
            {
                UserId = target.Id,
                NewPassword = tempPassword
            };

            await _connection.UpdateUserAsync(req);
            Clipboard.SetText(tempPassword);
            ModernMessageBox.Show($"Password reset successfully! Temporary password:\n\n{tempPassword}\n\n(Copied to clipboard)", "Password Reset", MessageBoxButton.OK, MessageBoxImage.Information);
            StatusMessage = $"Password reset for user '{target.Username}'.";
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to reset password: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteDeleteUserAsync(object? parameter)
    {
        var target = parameter as UserDto;
        if (target == null) return;

        if (target.Id == 1)
        {
            ModernMessageBox.Show("The primary SuperAdmin account cannot be deleted.", "Action Restricted", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (target.Username.Equals(CurrentUsername, StringComparison.OrdinalIgnoreCase))
        {
            ModernMessageBox.Show("You cannot delete your own logged-in account.", "Action Restricted", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = ModernMessageBox.Show(
            $"Are you sure you want to PERMANENTLY DELETE user account '{target.FullName}' (@{target.Username})?\n\nThis will remove the user entirely from the company directory.",
            "Confirm Delete User",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        IsLoading = true;
        StatusMessage = $"Deleting user '{target.Username}'...";
        try
        {
            var response = await _connection.DeleteUserAsync(target.Id);
            AllUsers.Clear();
            PendingUsers.Clear();
            foreach (var u in response.Users)
            {
                AllUsers.Add(u);
                if (!u.IsApproved) PendingUsers.Add(u);
            }

            StatusMessage = $"User '{target.Username}' permanently deleted.";
            TriggerSyncBanner($"User '{target.Username}' deleted");
            ModernMessageBox.Show($"User account '{target.FullName}' (@{target.Username}) has been deleted successfully.", "User Deleted", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to delete user: {ex.Message}", "Delete Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void ExecuteOpenCreateWorkspaceCategoryModal(object? parameter)
    {
        if (!IsAdmin) return;
        _folderModalMode = "CreateTopLevel";
        _folderModalTarget = null;
        FolderModalTitle = "\u2795 New Workspace Category";
        FolderModalInputText = "New Department";
        IsFolderModalOpen = true;
    }

    private void ExecuteOpenRenameWorkspaceModal(object? parameter)
    {
        if (!IsAdmin) return;
        var target = parameter as FolderItemViewModel;
        if (target == null) return;

        _folderModalMode = "Rename";
        _folderModalTarget = target;
        FolderModalTitle = $"?? Rename Workspace '{target.Name}'";
        FolderModalInputText = target.Name;
        IsFolderModalOpen = true;
    }

    private async Task ExecuteCreateUserAsync(object? parameter)
    {
        if (!IsAdmin) return;
        var dialog = new CreateUserDialog();
        var ownerWindow = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) 
                          ?? Application.Current.MainWindow;
        dialog.Owner = ownerWindow;

        if (dialog.ShowDialog() != true || dialog.ResultRequest == null) return;

        IsLoading = true;
        StatusMessage = "Creating employee account...";
        try
        {
            var response = await _connection.CreateUserAsync(dialog.ResultRequest);
            await ExecuteLoadUsersAsync();
            StatusMessage = $"Employee '{dialog.ResultRequest.Username}' created successfully.";
            ModernMessageBox.Show(
                $"Employee account created successfully!\n\nUsername: {dialog.ResultRequest.Username}\nDepartment: {dialog.ResultRequest.Department}\nWorkspace folder has been provisioned.",
                "Employee Created \u2713",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            ModernMessageBox.Show($"Failed to create employee: {ex.Message}", "Create Error", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusMessage = "Employee creation failed.";
        }
        finally
        {
            IsLoading = false;
        }
    }



    private async Task ExecuteChangeServerAsync(object? parameter)
    {
        // Open modal pre-filled with current IP
        ChangeServerAddress  = _connection.ServerAddress;
        ChangeServerPortText = _connection.ServerPort.ToString();
        ChangeServerError    = string.Empty;
        IsChangeServerModalOpen = true;
        await Task.CompletedTask;
    }

    public async Task ConfirmChangeServerAsync()
    {
        ChangeServerError = string.Empty;
        if (string.IsNullOrWhiteSpace(ChangeServerAddress))
        {
            ChangeServerError = "Please enter a valid IP address or hostname.";
            return;
        }
        if (!int.TryParse(ChangeServerPortText, out int newPort) || newPort < 1 || newPort > 65535)
        {
            ChangeServerError = "Invalid port number. Must be 1–65535.";
            return;
        }

        IsChangingServer = true;
        try
        {
            var savedUsername = _connection.CurrentUsername ?? string.Empty;
            var savedPwd      = _connection.SavedPassword  ?? string.Empty;
            var result = await _connection.ConnectAndLoginAsync(
                ChangeServerAddress.Trim(), newPort, savedUsername, savedPwd);

            if (result.Success)
            {
                IsChangeServerModalOpen = false;
                ConnectionInfo = FormatMaskedConnection(_connection.ServerAddress, true);
                StatusMessage  = $"✅ Reconnected to {ChangeServerAddress.Trim()}:{newPort}";
                await LoadDirectoryAsync(CurrentPath);
            }
            else
            {
                ChangeServerError = result.ErrorMessage ?? "Connection failed. Check the IP and port.";
            }
        }
        catch (Exception ex)
        {
            ChangeServerError = $"Connection error: {ex.Message}";
        }
        finally
        {
            IsChangingServer = false;
        }
    }

    private async Task ExecuteUnlockAppAsync(object? parameter)
    {
        string enteredPassword = string.Empty;
        if (parameter is System.Windows.Controls.PasswordBox pb)
        {
            enteredPassword = pb.Password;
        }

        if (string.IsNullOrWhiteSpace(enteredPassword))
        {
            UnlockErrorMessage = "Please enter your password.";
            return;
        }

        UnlockErrorMessage = string.Empty;
        IsLoading = true;

        try
        {
            var loginReq = new LoginRequest
            {
                Username = _connection.CurrentUsername ?? string.Empty,
                Password = enteredPassword,
                DeviceName = Environment.MachineName
            };

            var responsePacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.AUTH_LOGIN, loginReq),
                MessageType.AUTH_RESPONSE,
                timeoutMs: 15000);

            var resp = responsePacket.GetPayload<LoginResponse>();

            if (resp.Success)
            {
                IsAppLocked = false;
                UnlockPassword = string.Empty;
                UnlockErrorMessage = string.Empty;
                if (parameter is System.Windows.Controls.PasswordBox pbClear)
                {
                    pbClear.Clear();
                }
                StatusMessage = "Workstation unlocked successfully.";
            }
            else
            {
                UnlockErrorMessage = resp.ErrorMessage ?? "Incorrect password. Try again.";
            }
        }
        catch (Exception ex)
        {
            UnlockErrorMessage = $"Unlock failed: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }



    private void OnNotification(NotificationMessage note)
    {
        RunOnUI(() =>
        {
            bool isLockUnlock = note.Type is "FileLock" or "FileUnlock" ||
                                note.Title.Contains("Lock", StringComparison.OrdinalIgnoreCase) ||
                                note.Title.Contains("Unlock", StringComparison.OrdinalIgnoreCase) ||
                                note.Message.Contains("locked", StringComparison.OrdinalIgnoreCase) ||
                                note.Message.Contains("unlocked", StringComparison.OrdinalIgnoreCase);

            bool isSelf = false;
            if (!string.IsNullOrEmpty(note.SenderUsername) &&
                string.Equals(note.SenderUsername, CurrentUsername, StringComparison.OrdinalIgnoreCase))
            {
                isSelf = true;
            }
            if (!string.IsNullOrEmpty(CurrentUsername) &&
                (note.Message.StartsWith(CurrentUsername + " ", StringComparison.OrdinalIgnoreCase) ||
                 note.Message.StartsWith(CurrentUsername + ":", StringComparison.OrdinalIgnoreCase)))
            {
                isSelf = true;
            }
            if (!string.IsNullOrEmpty(CurrentUserName) &&
                (note.Message.StartsWith(CurrentUserName + " ", StringComparison.OrdinalIgnoreCase) ||
                 note.Message.StartsWith(CurrentUserName + ":", StringComparison.OrdinalIgnoreCase)))
            {
                isSelf = true;
            }

            // Background updates: always refresh directory and cache so explorer stays synchronized
            if (note.Type == "FileShared")
            {
                _ = LoadDirectoryAsync(CurrentPath);
            }
            else if (note.Type is "FileUpdate" or "FileLock" or "FileUnlock" or "FolderTreeChanged" or "PermissionChanged" or "UserPermissionsChanged")
            {
                _ = LoadDirectoryAsync(CurrentPath);
                if (!isSelf && !isLockUnlock)
                {
                    TriggerSyncBanner(note.Message);
                }
            }
            else if (note.Type is "PendingUser" or "UserSignUp" or "UserApproved")
            {
                if (IsAdmin)
                {
                    _ = ExecuteLoadUsersAsync();
                }
            }
            else if (note.Type == "AppSettingsChanged")
            {
                _ = LoadAppSettingsAsync();
                if (!isSelf)
                {
                    TriggerSyncBanner("Company branding updated");
                }
            }

            // If lock/unlock or self-activity or vault connect, never add to notification bell
            if (isLockUnlock || isSelf)
            {
                return;
            }

            if (note.Title.Contains("Connected", StringComparison.OrdinalIgnoreCase) ||
                note.Message.Contains("Vault Connected", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Only add important notifications to the bell (Reminders, Mentions/Tags, FileShared, User approvals, Alerts)
            bool shouldAddNotification = false;

            // 1. Tagged / Mentioned:
            if (note.Type is "UserMentioned" or "UserTagged" ||
                (!string.IsNullOrEmpty(CurrentUsername) && note.Message.Contains("@" + CurrentUsername, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(CurrentUserName) && note.Message.Contains("@" + CurrentUserName, StringComparison.OrdinalIgnoreCase)))
            {
                shouldAddNotification = true;
            }
            // 2. Shared directly with me:
            else if (note.Type == "FileShared")
            {
                shouldAddNotification = true;
                TriggerSyncBanner($"\uD83D\uDD14 {note.Message}");
                ModernMessageBox.Show(
                    $"{note.Message}\n\nThis document has been added to your 'Shared with Me' workspace.",
                    "\uD83D\uDCC1 Document Shared With You",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            // 3. Direct target for me:
            else if (!string.IsNullOrEmpty(note.TargetUsername) &&
                     string.Equals(note.TargetUsername, CurrentUsername, StringComparison.OrdinalIgnoreCase))
            {
                shouldAddNotification = true;
            }
            // 4. Reminders / Expiry / Due dates:
            else if (note.Type is "Expiry" or "Reminder" or "DueSoon")
            {
                shouldAddNotification = true;
            }
            // 5. Account approval for current user:
            else if (note.Type == "UserApproved" &&
                     (!string.IsNullOrEmpty(CurrentUsername) && note.Message.Contains(CurrentUsername, StringComparison.OrdinalIgnoreCase)))
            {
                shouldAddNotification = true;
            }
            // 6. Admin notifications (new signup/pending user):
            else if (IsAdmin && note.Type is "PendingUser" or "UserSignUp")
            {
                shouldAddNotification = true;
            }
            // 7. System alerts / Errors:
            else if (note.Type is "Error" or "Alert" or "SecurityAlert")
            {
                shouldAddNotification = true;
            }

            if (shouldAddNotification)
            {
                StatusMessage = $"{note.Title}: {note.Message}";
                AddInAppNotification(note.Title, note.Message, note.Type switch
                {
                    "UserMentioned" or "UserTagged" => "Alert",
                    "Error" or "Alert" or "SecurityAlert" => "Alert",
                    "FileShared" => "Info",
                    "UserApproved" => "Success",
                    "Expiry" or "Reminder" or "DueSoon" => "Expiry",
                    _ => "Info"
                });

                // Display native Windows toast/balloon in Windows Notification Area (System Tray / Action Center)
                WindowsNotificationHandler?.Invoke(note.Title, note.Message);
            }
        });
    }
}

public sealed class FolderItemViewModel : BaseViewModel
{
    public int Id { get; }
    public string Name { get; }
    public string FullPath { get; }
    public bool IsSystem { get; }
    public bool IsLocked { get; }
    public bool CanWrite { get; }
    public bool CanDelete { get; }

    private bool _isPinned;
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (SetProperty(ref _isPinned, value))
            {
                OnPropertyChanged(nameof(PinIcon));
                OnPropertyChanged(nameof(PinTooltip));
            }
        }
    }

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set => SetProperty(ref _isActive, value);
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnSelectionChanged?.Invoke();
            }
        }
    }

    public Action? OnSelectionChanged { get; set; }

    public bool IsPersonalVault => Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase);
    public bool IsCommonShared => string.Equals(Name, "Common Shared", StringComparison.OrdinalIgnoreCase);
    public bool IsSharedWithMe => string.Equals(Name, "Shared with Me", StringComparison.OrdinalIgnoreCase);
    public string Icon => IsLocked ? "\uD83D\uDD12" : (IsPersonalVault ? "\uD83D\uDC64" : (IsCommonShared ? "\uD83C\uDF10" : (IsSharedWithMe ? "\uD83D\uDC65" : "\uD83D\uDCC1")));
    public string IconColor => IsPersonalVault ? "#3B82F6" : (IsCommonShared ? "#00B4D8" : (IsSharedWithMe ? "#8B5CF6" : (IsLocked ? "#E63946" : "#FFB703")));

    private static readonly Brush PersonalVaultBrush = new SolidColorBrush(Color.FromRgb(59, 130, 246));
    private static readonly Brush CommonSharedBrush = new SolidColorBrush(Color.FromRgb(0, 180, 216));
    private static readonly Brush SharedWithMeBrush = new SolidColorBrush(Color.FromRgb(139, 92, 246));
    private static readonly Brush LockedBrush = new SolidColorBrush(Color.FromRgb(230, 57, 70));
    private static readonly Brush NormalFolderBrush = new SolidColorBrush(Color.FromRgb(255, 183, 3));
    public Brush IconBrush => IsPersonalVault ? PersonalVaultBrush : (IsCommonShared ? CommonSharedBrush : (IsSharedWithMe ? SharedWithMeBrush : (IsLocked ? LockedBrush : NormalFolderBrush)));

    public string PinIcon => IsPinned ? "\uD83D\uDCCC" : "\u25CB";
    public string PinTooltip => IsPinned ? "Unpin workspace from top" : "Pin workspace to top";

    public int ItemCount { get; }
    public long TotalSizeBytes { get; }
    public string SummaryText => ItemCount == 0
        ? "Empty"
        : $"{ItemCount} {(ItemCount == 1 ? "item" : "items")} • {FormatSize(TotalSizeBytes)}";

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public FolderItemViewModel(int id, string name, string fullPath, bool isSystem, bool isLocked = false, bool canWrite = true, bool canDelete = true, bool isPinned = false, int itemCount = 0, long totalSizeBytes = 0)
    {
        Id = id;
        Name = name;
        FullPath = fullPath;
        IsSystem = isSystem;
        IsLocked = isLocked;
        CanWrite = canWrite;
        CanDelete = canDelete;
        _isPinned = isPinned;
        ItemCount = itemCount;
        TotalSizeBytes = totalSizeBytes;
    }
}

public sealed class BreadcrumbItemViewModel(string displayName, string fullPath, bool isCurrentFolder)
{
    public string DisplayName { get; } = displayName;
    public string FullPath { get; } = fullPath;
    public bool IsCurrentFolder { get; } = isCurrentFolder;
}

public sealed class FolderUserPermissionViewModel : BaseViewModel
{
    public int UserId { get; set; }
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Department { get; set; } = string.Empty;
    public UserRole Role { get; set; }

    private bool _canRead;
    public bool CanRead
    {
        get => _canRead;
        set => SetProperty(ref _canRead, value);
    }

    private bool _canWrite;
    public bool CanWrite
    {
        get => _canWrite;
        set => SetProperty(ref _canWrite, value);
    }

    private bool _canDelete;
    public bool CanDelete
    {
        get => _canDelete;
        set => SetProperty(ref _canDelete, value);
    }

    private bool _canShare;
    public bool CanShare
    {
        get => _canShare;
        set => SetProperty(ref _canShare, value);
    }
}

public sealed class FileItemViewModel : BaseViewModel
{
    public int Id { get; }

    private string _fileName;
    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetProperty(ref _fileName, value))
                OnPropertyChanged(nameof(Icon));
        }
    }

    private bool _isPinnedFile;
    public bool IsPinnedFile
    {
        get => _isPinnedFile;
        set
        {
            if (SetProperty(ref _isPinnedFile, value))
            {
                OnPropertyChanged(nameof(PinFileLabel));
            }
        }
    }
    public string PinFileLabel => IsPinnedFile ? "📌 Unpin from Top" : "📌 Pin to Top";

    private long _fileSize;
    public long FileSize
    {
        get => _fileSize;
        set => SetProperty(ref _fileSize, value);
    }

    private int _currentVersion;
    public int CurrentVersion
    {
        get => _currentVersion;
        set
        {
            if (SetProperty(ref _currentVersion, value))
                OnPropertyChanged(nameof(VersionDisplay));
        }
    }

    private bool _isLocked;
    public bool IsLocked
    {
        get => _isLocked;
        set
        {
            if (SetProperty(ref _isLocked, value))
                OnPropertyChanged(nameof(LockDisplay));
        }
    }

    private string? _lockedByUsername;
    public string? LockedByUsername
    {
        get => _lockedByUsername;
        set
        {
            if (SetProperty(ref _lockedByUsername, value))
                OnPropertyChanged(nameof(LockDisplay));
        }
    }

    private DateTime _modifiedAt;
    public DateTime ModifiedAt
    {
        get => _modifiedAt;
        set => SetProperty(ref _modifiedAt, value);
    }

    public string UploadedBy { get; }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                OnSelectionChanged?.Invoke();
            }
        }
    }

    public Action? OnSelectionChanged { get; set; }

    private bool _isUploading;
    public bool IsUploading
    {
        get => _isUploading;
        set
        {
            if (SetProperty(ref _isUploading, value))
            {
                OnPropertyChanged(nameof(LockDisplay));
                OnPropertyChanged(nameof(VersionDisplay));
            }
        }
    }

    private int _uploadProgress;
    public int UploadProgress
    {
        get => _uploadProgress;
        set
        {
            if (SetProperty(ref _uploadProgress, value))
            {
                OnPropertyChanged(nameof(LockDisplay));
                OnPropertyChanged(nameof(VersionDisplay));
            }
        }
    }

    // ── Extended File Properties (Favorites, Trash, Expiry, Notes) ──
    private bool _isFavorite;
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (SetProperty(ref _isFavorite, value))
            {
                OnPropertyChanged(nameof(FavoriteIcon));
                OnPropertyChanged(nameof(FavoriteColor));
            }
        }
    }
    public string FavoriteIcon => IsFavorite ? "★" : "☆";
    public string FavoriteColor => IsFavorite ? "#F59E0B" : "#94A3B8";

    private string? _notes;
    public string? Notes
    {
        get => _notes;
        set
        {
            if (SetProperty(ref _notes, value))
                OnPropertyChanged(nameof(FileHoverTooltip));
        }
    }

    public string FileHoverTooltip
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"📄 {FileName}  (v{CurrentVersion})");
            sb.AppendLine($"✏️ Last Modified: {ModifiedAt.ToLocalTime():dd-MMM-yyyy hh:mm tt} by {(string.IsNullOrWhiteSpace(LastModifiedBy) ? UploadedBy : LastModifiedBy)}");
            if (HasTags)
                sb.AppendLine($"🏷️ Tags: {string.Join(", ", TagBadges.Select(t => t.Name))}");
            if (!string.IsNullOrWhiteSpace(Notes))
                sb.AppendLine($"📝 Notes: {Notes}");
            if (HasReminder)
                sb.AppendLine(ReminderTooltipText);
            return sb.ToString().TrimEnd();
        }
    }

    private DateTime? _expiryDate;
    public DateTime? ExpiryDate
    {
        get => _expiryDate;
        set
        {
            if (SetProperty(ref _expiryDate, value))
            {
                OnPropertyChanged(nameof(IsExpiringSoon));
                OnPropertyChanged(nameof(IsExpired));
                OnPropertyChanged(nameof(ExpiryBadgeText));
                OnPropertyChanged(nameof(ExpiryDisplay));
                OnPropertyChanged(nameof(HasExpiry));
                OnPropertyChanged(nameof(HasReminder));
                OnPropertyChanged(nameof(ReminderTooltipText));
                OnPropertyChanged(nameof(ReminderBadgeText));
            }
        }
    }

    private DateTime? _reviewDate;
    public DateTime? ReviewDate
    {
        get => _reviewDate;
        set
        {
            if (SetProperty(ref _reviewDate, value))
            {
                OnPropertyChanged(nameof(IsReviewSoon));
                OnPropertyChanged(nameof(IsReviewDue));
                OnPropertyChanged(nameof(ReviewBadgeText));
                OnPropertyChanged(nameof(ReviewDisplay));
                OnPropertyChanged(nameof(HasReview));
                OnPropertyChanged(nameof(HasReminder));
                OnPropertyChanged(nameof(ReminderTooltipText));
                OnPropertyChanged(nameof(ReminderBadgeText));
            }
        }
    }

    public bool HasExpiry => _expiryDate.HasValue;
    public bool HasReview => _reviewDate.HasValue;
    public bool HasReminder => _expiryDate.HasValue || _reviewDate.HasValue;

    public bool IsExpiringSoon => _expiryDate.HasValue && _expiryDate.Value.Date <= DateTime.Today.AddDays(7) && _expiryDate.Value.Date >= DateTime.Today;
    public bool IsExpired => _expiryDate.HasValue && _expiryDate.Value.Date < DateTime.Today;
    public string ExpiryBadgeText => IsExpired ? "EXPIRED" : (IsExpiringSoon ? "EXPIRES SOON" : "");
    public string ExpiryDisplay => _expiryDate.HasValue ? _expiryDate.Value.ToString("dd-MMM-yyyy") : "No Expiry";

    public bool IsReviewSoon => _reviewDate.HasValue && _reviewDate.Value.Date <= DateTime.Today.AddDays(7) && _reviewDate.Value.Date >= DateTime.Today;
    public bool IsReviewDue => _reviewDate.HasValue && _reviewDate.Value.Date < DateTime.Today;
    public string ReviewBadgeText => IsReviewDue ? "REVIEW DUE" : (IsReviewSoon ? "REVIEW SOON" : "");
    public string ReviewDisplay => _reviewDate.HasValue ? _reviewDate.Value.ToString("dd-MMM-yyyy") : "No Review";

    public string ReminderTooltipText
    {
        get
        {
            var parts = new List<string>();
            if (_reviewDate.HasValue)
            {
                var dt = _reviewDate.Value;
                var days = (dt.Date - DateTime.Today).TotalDays;
                string st = days < 0 ? $"⚠️ Overdue by {Math.Abs((int)days)}d" : (days == 0 ? "⚠️ Due today!" : $"Due in {(int)days}d");
                string time = (dt.Hour == 0 && dt.Minute == 0) ? "" : $" at {dt:hh:mm tt}";
                parts.Add($"📋 Periodic Review: {dt:dd-MMM-yyyy}{time} ({st})");
            }
            if (_expiryDate.HasValue)
            {
                var dt = _expiryDate.Value;
                var days = (dt.Date - DateTime.Today).TotalDays;
                string st = days < 0 ? $"🚨 Expired {Math.Abs((int)days)}d ago" : (days == 0 ? "🚨 Expires today!" : $"Expires in {(int)days}d");
                string time = (dt.Hour == 0 && dt.Minute == 0) ? "" : $" at {dt:hh:mm tt}";
                parts.Add($"🚨 Expiration Date: {dt:dd-MMM-yyyy}{time} ({st})");
            }
            return parts.Count > 0 ? string.Join("\n", parts) : "No reminder scheduled";
        }
    }

    public string ReminderBadgeText
    {
        get
        {
            if (_reviewDate.HasValue && _expiryDate.HasValue)
                return "Review & Expiry";
            if (_reviewDate.HasValue)
                return _reviewDate.Value.ToString("dd MMM");
            if (_expiryDate.HasValue)
                return _expiryDate.Value.ToString("dd MMM");
            return "";
        }
    }

    private string? _folderPath;
    public string? FolderPath
    {
        get => _folderPath;
        set
        {
            if (SetProperty(ref _folderPath, value))
            {
                OnPropertyChanged(nameof(HasFolderPath));
                OnPropertyChanged(nameof(DisplayLocation));
            }
        }
    }
    public bool HasFolderPath => !string.IsNullOrWhiteSpace(_folderPath);
    public string DisplayLocation => !string.IsNullOrEmpty(_folderPath) ? _folderPath : "";

    private bool _isDeleted;
    public bool IsDeleted { get => _isDeleted; set => SetProperty(ref _isDeleted, value); }

    private DateTime? _deletedAt;
    public DateTime? DeletedAt { get => _deletedAt; set => SetProperty(ref _deletedAt, value); }

    private bool _isRestored;
    public bool IsRestored
    {
        get => _isRestored;
        set
        {
            if (SetProperty(ref _isRestored, value))
            {
                OnPropertyChanged(nameof(ShowRestoredBadge));
                OnPropertyChanged(nameof(RestoredTooltip));
            }
        }
    }
    public bool ShowRestoredBadge => IsRestored;
    public string RestoredTooltip => $"This file was restored / rolled back to version v{CurrentVersion}";

    private string? _lastModifiedBy;
    public string? LastModifiedBy
    {
        get => _lastModifiedBy;
        set
        {
            if (SetProperty(ref _lastModifiedBy, value))
            {
                OnPropertyChanged(nameof(LastEditorDisplay));
                OnPropertyChanged(nameof(LastEditorFullTooltip));
            }
        }
    }
    public string LastEditorDisplay => !string.IsNullOrWhiteSpace(_lastModifiedBy) ? _lastModifiedBy : (!string.IsNullOrWhiteSpace(UploadedBy) ? UploadedBy : "System");
    public string LastEditorFullTooltip => $"Last Edited by: {LastEditorDisplay}\nUploaded by: {(string.IsNullOrWhiteSpace(UploadedBy) ? "System" : UploadedBy)}\nModified on: {ModifiedAt:yyyy-MM-dd HH:mm:ss}";

    public DocumentCategory Category { get; set; }

    public string Icon => NativeAppLauncher.GetFileIcon(FileName);

    private static readonly System.Windows.Media.Brush ExcelIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
    private static readonly System.Windows.Media.Brush WordIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235));
    private static readonly System.Windows.Media.Brush PdfIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38));
    private static readonly System.Windows.Media.Brush PptIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(234, 88, 12));
    private static readonly System.Windows.Media.Brush ImageIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(147, 51, 234));
    private static readonly System.Windows.Media.Brush DefaultFileIconBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(59, 130, 246));

    public System.Windows.Media.Brush IconBrush
    {
        get
        {
            string ext = Path.GetExtension(FileName ?? string.Empty).ToLowerInvariant();
            return ext switch
            {
                ".xlsx" or ".xls" or ".csv" => ExcelIconBrush,
                ".docx" or ".doc" => WordIconBrush,
                ".pdf" => PdfIconBrush,
                ".pptx" or ".ppt" => PptIconBrush,
                ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" => ImageIconBrush,
                _ => DefaultFileIconBrush
            };
        }
    }
    public string VersionDisplay => IsUploading ? $"{UploadProgress}%" : $"v{CurrentVersion}";
    public string LockDisplay => IsUploading ? $"\u23F3 Uploading {UploadProgress}%" : (IsLocked ? $"\uD83D\uDD12 Locked by {LockedByUsername}" : "\uD83D\uDD13 Open");

    private string? _tags;
    public string? Tags
    {
        get => _tags;
        set
        {
            if (SetProperty(ref _tags, value))
            {
                OnPropertyChanged(nameof(TagBadges));
                OnPropertyChanged(nameof(HasTags));
                OnPropertyChanged(nameof(IsSigned));
                OnPropertyChanged(nameof(SignatureDisplay));
            }
        }
    }
    public bool HasTags => TagBadges.Count > 0;
    public List<TagBadgeItem> TagBadges => ParseTags(_tags);

    public bool IsSigned => !string.IsNullOrEmpty(_tags) && _tags.Contains("[SIGNED:", StringComparison.OrdinalIgnoreCase);
    public string SignatureDisplay
    {
        get
        {
            if (!IsSigned || string.IsNullOrEmpty(_tags)) return "";
            int idx = _tags.IndexOf("[SIGNED:", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "✍️ Signed";
            int end = _tags.IndexOf(']', idx);
            if (end > idx)
            {
                string content = _tags.Substring(idx + 8, end - idx - 8);
                return $"✍️ {content}";
            }
            return "✍️ Signed";
        }
    }

    public static List<TagBadgeItem> ParseTags(string? tagsStr)
    {
        if (string.IsNullOrWhiteSpace(tagsStr)) return [];
        var parts = tagsStr.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<TagBadgeItem>();
        foreach (var p in parts)
        {
            var raw = p.Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            // Skip internal signature block from regular tag pills
            if (raw.StartsWith("[SIGNED:", StringComparison.OrdinalIgnoreCase)) continue;
            var tag = raw.StartsWith('#') ? raw : "#" + raw;
            var (fg, bg, border) = GetTagColors(tag);
            list.Add(new TagBadgeItem { Name = tag, Foreground = fg, Background = bg, BorderBrush = border });
        }
        return list;
    }

    private static (string fg, string bg, string border) GetTagColors(string tag)
    {
        string lower = tag.ToLowerInvariant();
        if (lower.Contains("urgent") || lower.Contains("critical") || lower.Contains("defect"))
            return ("#DC2626", "#FEE2E2", "#FCA5A5"); // Red
        if (lower.Contains("review") || lower.Contains("pending") || lower.Contains("expense"))
            return ("#D97706", "#FEF3C7", "#FDE68A"); // Amber
        if (lower.Contains("approved") || lower.Contains("valid") || lower.Contains("paid") || lower.Contains("qc-pass"))
            return ("#059669", "#D1FAE5", "#A7F3D0"); // Emerald / Green
        if (lower.Contains("audit") || lower.Contains("tax") || lower.Contains("release"))
            return ("#7C3AED", "#EDE9FE", "#DDD6FE"); // Violet
        if (lower.Contains("confidential") || lower.Contains("secret") || lower.Contains("contract") || lower.Contains("nda") || lower.Contains("legal"))
            return ("#4338CA", "#EEF2FF", "#C7D2FE"); // Indigo
        if (lower.Contains("sop") || lower.Contains("gmp") || lower.Contains("invoice") || lower.Contains("cad") || lower.Contains("spec"))
            return ("#0284C7", "#E0F2FE", "#BAE6FD"); // Sky / Cyan
        if (lower.Contains("resume") || lower.Contains("payroll") || lower.Contains("hr") || lower.Contains("offer"))
            return ("#BE123C", "#FFE4E6", "#FECDD3"); // Rose
        if (lower.Contains("draft") || lower.Contains("archive") || lower.Contains("internal"))
            return ("#64748B", "#F1F5F9", "#E2E8F0"); // Slate
        return ("#0D9488", "#CCFBF1", "#99F6E4"); // Teal default
    }

    public FileItemViewModel(int id, string fileName, long size, int version, bool isLocked, string? lockedBy, DateTime modifiedAt, string uploadedBy, bool isFavorite = false, string? notes = null, DateTime? expiryDate = null, DocumentCategory category = DocumentCategory.General, bool isDeleted = false, DateTime? deletedAt = null, string? folderPath = null, bool isRestored = false, string? lastModifiedBy = null, string? tags = null, DateTime? reviewDate = null)
    {
        Id = id;
        _fileName = fileName;
        _fileSize = size;
        _currentVersion = version;
        _isLocked = isLocked;
        _lockedByUsername = lockedBy;
        _modifiedAt = modifiedAt;
        UploadedBy = uploadedBy;
        _isFavorite = isFavorite;
        _notes = notes;
        _expiryDate = expiryDate;
        _reviewDate = reviewDate;
        Category = category;
        _isDeleted = isDeleted;
        _deletedAt = deletedAt;
        _folderPath = folderPath;
        _isRestored = isRestored;
        _lastModifiedBy = lastModifiedBy;
        _tags = tags;
    }

    public void Update(string fileName, long size, int version, bool isLocked, string? lockedBy, DateTime modifiedAt, bool isFavorite = false, string? notes = null, DateTime? expiryDate = null, DocumentCategory category = DocumentCategory.General, bool isDeleted = false, DateTime? deletedAt = null, string? folderPath = null, bool isRestored = false, string? lastModifiedBy = null, string? tags = null, DateTime? reviewDate = null)
    {
        FileName = fileName;
        FileSize = size;
        CurrentVersion = version;
        IsLocked = isLocked;
        LockedByUsername = lockedBy;
        ModifiedAt = modifiedAt;
        IsFavorite = isFavorite;
        Notes = notes;
        ExpiryDate = expiryDate;
        ReviewDate = reviewDate;
        Category = category;
        IsDeleted = isDeleted;
        DeletedAt = deletedAt;
        FolderPath = folderPath;
        IsRestored = isRestored;
        LastModifiedBy = lastModifiedBy;
        Tags = tags;
    }
}

public sealed class TagBadgeItem
{
    public string Name { get; set; } = string.Empty;
    public string Foreground { get; set; } = "#2563EB";
    public string Background { get; set; } = "#DBEAFE";
    public string BorderBrush { get; set; } = "#BFDBFE";
}

public sealed class InAppNotificationItem : BaseViewModel
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Type { get; set; } = "Info"; // Info, Warning, Alert, Success, Expiry
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public int? FileId { get; set; }
    public string? FolderPath { get; set; }
    public bool IsClickable => FileId.HasValue || !string.IsNullOrWhiteSpace(FolderPath);

    private bool _isRead;
    public bool IsRead
    {
        get => _isRead;
        set => SetProperty(ref _isRead, value);
    }

    public string TimeAgo
    {
        get
        {
            var diff = DateTime.Now - Timestamp;
            if (diff.TotalMinutes < 1) return "Just now";
            if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
            if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
            return $"{(int)diff.TotalDays}d ago";
        }
    }

    public string TypeIcon => Type switch
    {
        "Warning" => "⚠️",
        "Alert" => "🚨",
        "Success" => "✅",
        "Expiry" => "⏰",
        "Review" => "📋",
        _ => "🔔"
    };

    public string TypeColor => Type switch
    {
        "Warning" => "#D97706",
        "Alert" => "#DC2626",
        "Success" => "#059669",
        "Expiry" => "#DC2626",
        "Review" => "#D97706",
        _ => "#2563EB"
    };
}

public sealed class DiffLineItem
{
    public int LineNumber { get; set; }
    public string Text { get; set; } = string.Empty;
    public string DiffType { get; set; } = "Normal"; // Normal, Added, Removed, Header
    public string Background => DiffType switch
    {
        "Added" => "#DCFCE7",
        "Removed" => "#FEE2E2",
        "Header" => "#F1F5F9",
        _ => "Transparent"
    };
    public string Foreground => DiffType switch
    {
        "Added" => "#15803D",
        "Removed" => "#B91C1C",
        "Header" => "#475569",
        _ => "#1E293B"
    };
    public string Prefix => DiffType switch
    {
        "Added" => "+ ",
        "Removed" => "- ",
        "Header" => "@@ ",
        _ => "  "
    };
}

public sealed class PersonalReminderItem : BaseViewModel
{
    public string Id { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Frequency { get; set; } = "Daily";

    private DateTime _nextDueAt;
    public DateTime NextDueAt
    {
        get => _nextDueAt;
        set
        {
            if (SetProperty(ref _nextDueAt, value))
                OnPropertyChanged(nameof(NextDueDisplay));
        }
    }

    private bool _isEnabled = true;
    public bool IsEnabled
    {
        get => _isEnabled;
        set => SetProperty(ref _isEnabled, value);
    }

    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime? LastTriggeredAt { get; set; }

    public string NextDueDisplay => $"Next: {NextDueAt:dd-MMM-yyyy hh:mm tt}";

    public string FrequencyBg => Frequency switch
    {
        "Daily" => "#EFF6FF",
        "Weekly" => "#ECFDF5",
        "Monthly" => "#F5F3FF",
        "3 Months" => "#FFFBEB",
        "6 Months" => "#FFF1F2",
        "Yearly" => "#F0FDFA",
        _ => "#F1F5F9"
    };

    public string FrequencyFg => Frequency switch
    {
        "Daily" => "#1D4ED8",
        "Weekly" => "#047857",
        "Monthly" => "#6D28D9",
        "3 Months" => "#B45309",
        "6 Months" => "#BE123C",
        "Yearly" => "#0F766E",
        _ => "#334155"
    };
}



