namespace PharmaDocShare.Core.Protocol;

/// <summary>
/// Defines all protocol message type constants used for client-server communication.
/// Each constant is a unique ushort identifier embedded in the packet header.
/// </summary>
public static class MessageType
{
    #region Secure Tunnel Handshake (0x00) — MUST complete before any other message

    /// <summary>Server→Client: sends a random challenge nonce immediately after TLS.</summary>
    public const ushort TUNNEL_HELLO = 0x00;

    /// <summary>Client→Server: responds with HMAC-SHA256(challenge, AppSecret).</summary>
    public const ushort TUNNEL_ACK = 0x05;

    /// <summary>Server→Client: tunnel established — client may now send login.</summary>
    public const ushort TUNNEL_OK = 0x06;

    /// <summary>Server→Client: challenge failed — connection will be dropped.</summary>
    public const ushort TUNNEL_REJECT = 0x07;

    #endregion

    #region Authentication (0x01 – 0x0F)

    /// <summary>Client sends login credentials.</summary>
    public const ushort AUTH_LOGIN = 0x01;

    /// <summary>Server responds with authentication result.</summary>
    public const ushort AUTH_RESPONSE = 0x02;

    /// <summary>Client sends TOTP code for two-factor authentication.</summary>
    public const ushort AUTH_2FA = 0x03;

    /// <summary>Client requests logout / session termination.</summary>
    public const ushort AUTH_LOGOUT = 0x04;

    #endregion

    #region Directory Operations (0x10 – 0x1F)

    /// <summary>Client requests contents of a directory.</summary>
    public const ushort LIST_DIR = 0x10;

    /// <summary>Server responds with directory contents.</summary>
    public const ushort DIR_CONTENTS = 0x11;

    /// <summary>Client requests directory creation.</summary>
    public const ushort CREATE_DIR = 0x12;

    /// <summary>Client requests directory deletion.</summary>
    public const ushort DELETE_DIR = 0x13;

    /// <summary>Client requests directory rename/update.</summary>
    public const ushort RENAME_DIR = 0x14;

    /// <summary>Client requests complete directory tree of accessible folders.</summary>
    public const ushort GET_FOLDER_TREE = 0x15;

    /// <summary>Server responds with full folder tree hierarchy.</summary>
    public const ushort FOLDER_TREE_RESPONSE = 0x16;

    /// <summary>Admin requests generation of industry-specific workspace folders.</summary>
    public const ushort GENERATE_INDUSTRY_WORKSPACES = 0x17;

    /// <summary>Server responds with generated workspaces result.</summary>
    public const ushort GENERATE_INDUSTRY_WORKSPACES_RESPONSE = 0x18;

    #endregion

    #region File Operations (0x20 – 0x2F)

    /// <summary>Client requests a file download.</summary>
    public const ushort FILE_DOWNLOAD_REQ = 0x20;

    /// <summary>Server sends file data (chunk).</summary>
    public const ushort FILE_DATA = 0x21;

    /// <summary>Client initiates a file upload.</summary>
    public const ushort FILE_UPLOAD_START = 0x22;

    /// <summary>Client sends file upload data (chunk).</summary>
    public const ushort FILE_UPLOAD_DATA = 0x23;

    /// <summary>Client signals upload completion.</summary>
    public const ushort FILE_UPLOAD_COMPLETE = 0x24;

    /// <summary>Client requests file deletion.</summary>
    public const ushort FILE_DELETE = 0x25;

    /// <summary>Client requests file lock.</summary>
    public const ushort FILE_LOCK = 0x26;

    /// <summary>Client requests file unlock.</summary>
    public const ushort FILE_UNLOCK = 0x27;

    /// <summary>Server sends file information/metadata.</summary>
    public const ushort FILE_INFO = 0x28;

    /// <summary>Client requests duplication / copy of an existing document.</summary>
    public const ushort FILE_DUPLICATE = 0x29;

    /// <summary>Client requests creation of a new document template (Word, Excel, PowerPoint, Text).</summary>
    public const ushort FILE_CREATE_NEW = 0x2A;

    /// <summary>Client shares an existing document with another user or group.</summary>
    public const ushort FILE_SHARE = 0x2B;

    /// <summary>Client requests renaming an existing document.</summary>
    public const ushort FILE_RENAME = 0x2C;

    /// <summary>Client requests moving a file to another folder.</summary>
    public const ushort FILE_MOVE = 0x2D;

    #endregion

    #region Permission Operations (0x30 – 0x3F)

    /// <summary>Client requests permissions for a resource.</summary>
    public const ushort PERM_GET = 0x30;

    /// <summary>Client sets permissions on a resource.</summary>
    public const ushort PERM_SET = 0x31;

    /// <summary>Server responds with permission list.</summary>
    public const ushort PERM_LIST = 0x32;

    #endregion

    #region User Management (0x40 – 0x4F)

    /// <summary>Client requests list of all users.</summary>
    public const ushort USER_LIST = 0x40;

    /// <summary>Client requests user creation.</summary>
    public const ushort USER_CREATE = 0x41;

    /// <summary>Client requests user update.</summary>
    public const ushort USER_UPDATE = 0x42;

    /// <summary>Client requests user deletion.</summary>
    public const ushort USER_DELETE = 0x43;

    /// <summary>Client requests list of all groups.</summary>
    public const ushort GROUP_LIST = 0x44;

    /// <summary>Client requests group creation.</summary>
    public const ushort GROUP_CREATE = 0x45;

    /// <summary>Client requests group update.</summary>
    public const ushort GROUP_UPDATE = 0x46;

    /// <summary>Client requests group deletion.</summary>
    public const ushort GROUP_DELETE = 0x47;

    /// <summary>Public client requests user self-registration.</summary>
    public const ushort USER_SIGNUP = 0x48;

    /// <summary>Administrator approves or rejects a pending user registration.</summary>
    public const ushort USER_APPROVE = 0x49;

    /// <summary>Server responds specifically to user registration request.</summary>
    public const ushort USER_SIGNUP_RESPONSE = 0x4A;

    #endregion

    #region Audit Logs (0x50 – 0x5F)

    /// <summary>Client queries audit logs.</summary>
    public const ushort LOG_QUERY = 0x50;

    /// <summary>Server sends audit log data.</summary>
    public const ushort LOG_DATA = 0x51;

    #endregion

    #region Extended Features (0x70 – 0x7F)

    /// <summary>Request list of file versions.</summary>
    public const ushort FILE_VERSIONS_LIST = 0x70;

    /// <summary>Restore a specific version of a file.</summary>
    public const ushort FILE_VERSION_RESTORE = 0x71;

    /// <summary>List soft-deleted files in recycle bin.</summary>
    public const ushort FILE_TRASH_LIST = 0x72;

    /// <summary>Restore soft-deleted file from recycle bin.</summary>
    public const ushort FILE_TRASH_RESTORE = 0x73;

    /// <summary>Permanently purge file from recycle bin.</summary>
    public const ushort FILE_TRASH_PURGE = 0x74;

    /// <summary>Toggle favorite / pinned status of a file.</summary>
    public const ushort FILE_FAVORITE_TOGGLE = 0x75;

    /// <summary>Set file review / expiry date.</summary>
    public const ushort FILE_SET_EXPIRY = 0x76;

    /// <summary>List comments for a file.</summary>
    public const ushort FILE_COMMENTS_LIST = 0x77;

    /// <summary>Add comment to a file.</summary>
    public const ushort FILE_COMMENT_ADD = 0x78;

    /// <summary>Request User Activity Report.</summary>
    public const ushort USER_ACTIVITY_REPORT = 0x79;

    /// <summary>Change user password.</summary>
    public const ushort PASSWORD_CHANGE = 0x7A;

    /// <summary>Client requests deep recursive search across nested folders.</summary>
    public const ushort FILE_SEARCH = 0x7E;

    /// <summary>Server responds with deep recursive search results.</summary>
    public const ushort FILE_SEARCH_RESPONSE = 0x7F;

    /// <summary>Client sets tags/badges on a file.</summary>
    public const ushort FILE_SET_TAGS = 0x7D;

    /// <summary>Client requests company app settings (logo, name).</summary>
    public const ushort APP_SETTINGS_GET = 0x7B;

    /// <summary>Admin saves company app settings (logo, name, about, terms).</summary>
    public const ushort APP_SETTINGS_SET = 0x7C;

    /// <summary>Client requests saved search history from server.</summary>
    public const ushort SEARCH_HISTORY_GET = 0x80;

    /// <summary>Server returns user's saved search history.</summary>
    public const ushort SEARCH_HISTORY_RESPONSE = 0x81;

    /// <summary>Client requests clearing user's saved search history.</summary>
    public const ushort SEARCH_HISTORY_CLEAR = 0x82;

    /// <summary>Client checks if a file hash/name already exists before upload.</summary>
    public const ushort FILE_CHECK_DUPLICATE = 0x83;

    /// <summary>Server responds with duplicate detection result.</summary>
    public const ushort FILE_CHECK_DUPLICATE_RESPONSE = 0x84;

    /// <summary>Client requests user's personal recurring reminders from server.</summary>
    public const ushort USER_REMINDERS_GET = 0x85;

    /// <summary>Client syncs user's personal recurring reminders to server.</summary>
    public const ushort USER_REMINDERS_SYNC = 0x86;

    /// <summary>Server responds with user's personal recurring reminders.</summary>
    public const ushort USER_REMINDERS_RESPONSE = 0x87;

    /// <summary>Client requests all accessible files with scheduled review/expiry dates.</summary>
    public const ushort DOC_REMINDERS_GET = 0x88;

    /// <summary>Server responds with accessible files that have scheduled review/expiry dates.</summary>
    public const ushort DOC_REMINDERS_RESPONSE = 0x89;

    /// <summary>Client requests recursive folder/workspace document index for CSV export.</summary>
    public const ushort EXPORT_INDEX_GET = 0x8A;

    /// <summary>Server responds with document index rows for CSV export.</summary>
    public const ushort EXPORT_INDEX_RESPONSE = 0x8B;

    /// <summary>Client requests team task reminders.</summary>
    public const ushort TEAM_REMINDERS_GET = 0x8C;

    /// <summary>Manager/Admin assigns a recurring team task reminder.</summary>
    public const ushort TEAM_REMINDERS_ASSIGN = 0x8D;

    /// <summary>Manager/Admin deletes a team task reminder.</summary>
    public const ushort TEAM_REMINDERS_DELETE = 0x8E;

    /// <summary>Server responds with team task reminders list.</summary>
    public const ushort TEAM_REMINDERS_RESPONSE = 0x8F;

    /// <summary>Admin/QA assigns SOP read-acknowledgement to team/users.</summary>
    public const ushort SOP_ASSIGN_ACK = 0x90;

    /// <summary>Employee signs "I Acknowledge / Read" for an SOP.</summary>
    public const ushort SOP_SIGN_ACK = 0x91;

    /// <summary>Client/Dashboard requests SOP read-acknowledgement compliance status.</summary>
    public const ushort SOP_STATUS_GET = 0x92;

    /// <summary>Server responds with SOP read-acknowledgement compliance list.</summary>
    public const ushort SOP_STATUS_RESPONSE = 0x93;

    /// <summary>Client requests pending/offline notifications (e.g. shared files) on login.</summary>
    public const ushort USER_NOTIFICATIONS_GET = 0x94;

    /// <summary>Server responds with pending notifications for the logged-in user.</summary>
    public const ushort USER_NOTIFICATIONS_RESPONSE = 0x95;

    #endregion

    #region Notifications & System (0x60 – 0xFF)

    /// <summary>Server pushes a notification to client(s).</summary>
    public const ushort NOTIFY = 0x60;

    /// <summary>Server indicates an error for a previous operation.</summary>
    public const ushort ERROR = 0xFE;

    /// <summary>Bidirectional heartbeat keep-alive.</summary>
    public const ushort HEARTBEAT = 0xFF;

    #endregion
    public static string GetName(ushort type) => type switch
    {
        AUTH_LOGIN => nameof(AUTH_LOGIN),
        AUTH_RESPONSE => nameof(AUTH_RESPONSE),
        AUTH_2FA => nameof(AUTH_2FA),
        AUTH_LOGOUT => nameof(AUTH_LOGOUT),
        TUNNEL_HELLO => nameof(TUNNEL_HELLO),
        TUNNEL_ACK => nameof(TUNNEL_ACK),
        TUNNEL_OK => nameof(TUNNEL_OK),
        TUNNEL_REJECT => nameof(TUNNEL_REJECT),
        LIST_DIR => nameof(LIST_DIR),
        DIR_CONTENTS => nameof(DIR_CONTENTS),
        CREATE_DIR => nameof(CREATE_DIR),
        DELETE_DIR => nameof(DELETE_DIR),
        RENAME_DIR => nameof(RENAME_DIR),
        GET_FOLDER_TREE => nameof(GET_FOLDER_TREE),
        FOLDER_TREE_RESPONSE => nameof(FOLDER_TREE_RESPONSE),
        GENERATE_INDUSTRY_WORKSPACES => nameof(GENERATE_INDUSTRY_WORKSPACES),
        GENERATE_INDUSTRY_WORKSPACES_RESPONSE => nameof(GENERATE_INDUSTRY_WORKSPACES_RESPONSE),
        FILE_DOWNLOAD_REQ => nameof(FILE_DOWNLOAD_REQ),
        FILE_DATA => nameof(FILE_DATA),
        FILE_UPLOAD_START => nameof(FILE_UPLOAD_START),
        FILE_UPLOAD_DATA => nameof(FILE_UPLOAD_DATA),
        FILE_UPLOAD_COMPLETE => nameof(FILE_UPLOAD_COMPLETE),
        FILE_DELETE => nameof(FILE_DELETE),
        FILE_LOCK => nameof(FILE_LOCK),
        FILE_UNLOCK => nameof(FILE_UNLOCK),
        FILE_INFO => nameof(FILE_INFO),
        FILE_DUPLICATE => nameof(FILE_DUPLICATE),
        FILE_CREATE_NEW => nameof(FILE_CREATE_NEW),
        FILE_SHARE => nameof(FILE_SHARE),
        FILE_RENAME => nameof(FILE_RENAME),
        FILE_MOVE => nameof(FILE_MOVE),
        PERM_GET => nameof(PERM_GET),
        PERM_SET => nameof(PERM_SET),
        PERM_LIST => nameof(PERM_LIST),
        USER_LIST => nameof(USER_LIST),
        USER_CREATE => nameof(USER_CREATE),
        USER_UPDATE => nameof(USER_UPDATE),
        USER_DELETE => nameof(USER_DELETE),
        GROUP_LIST => nameof(GROUP_LIST),
        GROUP_CREATE => nameof(GROUP_CREATE),
        GROUP_UPDATE => nameof(GROUP_UPDATE),
        GROUP_DELETE => nameof(GROUP_DELETE),
        USER_SIGNUP => nameof(USER_SIGNUP),
        USER_APPROVE => nameof(USER_APPROVE),
        USER_SIGNUP_RESPONSE => nameof(USER_SIGNUP_RESPONSE),
        LOG_QUERY => nameof(LOG_QUERY),
        LOG_DATA => nameof(LOG_DATA),
        FILE_VERSIONS_LIST => nameof(FILE_VERSIONS_LIST),
        FILE_VERSION_RESTORE => nameof(FILE_VERSION_RESTORE),
        FILE_TRASH_LIST => nameof(FILE_TRASH_LIST),
        FILE_TRASH_RESTORE => nameof(FILE_TRASH_RESTORE),
        FILE_TRASH_PURGE => nameof(FILE_TRASH_PURGE),
        FILE_FAVORITE_TOGGLE => nameof(FILE_FAVORITE_TOGGLE),
        FILE_SET_EXPIRY => nameof(FILE_SET_EXPIRY),
        FILE_COMMENTS_LIST => nameof(FILE_COMMENTS_LIST),
        FILE_COMMENT_ADD => nameof(FILE_COMMENT_ADD),
        USER_ACTIVITY_REPORT => nameof(USER_ACTIVITY_REPORT),
        PASSWORD_CHANGE => nameof(PASSWORD_CHANGE),
        APP_SETTINGS_GET => nameof(APP_SETTINGS_GET),
        APP_SETTINGS_SET => nameof(APP_SETTINGS_SET),
        FILE_SEARCH => nameof(FILE_SEARCH),
        FILE_SEARCH_RESPONSE => nameof(FILE_SEARCH_RESPONSE),
        FILE_SET_TAGS => nameof(FILE_SET_TAGS),
        SEARCH_HISTORY_GET => nameof(SEARCH_HISTORY_GET),
        SEARCH_HISTORY_RESPONSE => nameof(SEARCH_HISTORY_RESPONSE),
        SEARCH_HISTORY_CLEAR => nameof(SEARCH_HISTORY_CLEAR),
        FILE_CHECK_DUPLICATE => nameof(FILE_CHECK_DUPLICATE),
        FILE_CHECK_DUPLICATE_RESPONSE => nameof(FILE_CHECK_DUPLICATE_RESPONSE),
        USER_REMINDERS_GET => nameof(USER_REMINDERS_GET),
        USER_REMINDERS_SYNC => nameof(USER_REMINDERS_SYNC),
        USER_REMINDERS_RESPONSE => nameof(USER_REMINDERS_RESPONSE),
        DOC_REMINDERS_GET => nameof(DOC_REMINDERS_GET),
        DOC_REMINDERS_RESPONSE => nameof(DOC_REMINDERS_RESPONSE),
        EXPORT_INDEX_GET => nameof(EXPORT_INDEX_GET),
        EXPORT_INDEX_RESPONSE => nameof(EXPORT_INDEX_RESPONSE),
        TEAM_REMINDERS_GET => nameof(TEAM_REMINDERS_GET),
        TEAM_REMINDERS_ASSIGN => nameof(TEAM_REMINDERS_ASSIGN),
        TEAM_REMINDERS_DELETE => nameof(TEAM_REMINDERS_DELETE),
        TEAM_REMINDERS_RESPONSE => nameof(TEAM_REMINDERS_RESPONSE),
        SOP_ASSIGN_ACK => nameof(SOP_ASSIGN_ACK),
        SOP_SIGN_ACK => nameof(SOP_SIGN_ACK),
        SOP_STATUS_GET => nameof(SOP_STATUS_GET),
        SOP_STATUS_RESPONSE => nameof(SOP_STATUS_RESPONSE),
        USER_NOTIFICATIONS_GET => nameof(USER_NOTIFICATIONS_GET),
        USER_NOTIFICATIONS_RESPONSE => nameof(USER_NOTIFICATIONS_RESPONSE),
        NOTIFY => nameof(NOTIFY),
        ERROR => nameof(ERROR),
        HEARTBEAT => nameof(HEARTBEAT),
        _ => $"0x{type:X2}"
    };
}
