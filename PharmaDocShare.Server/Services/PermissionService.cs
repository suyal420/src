using System.Collections.Concurrent;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// Evaluates and manages hierarchical folder and file permissions.
/// Includes an in-memory cache with a 60-second TTL to avoid redundant DB lookups.
/// </summary>
public sealed class PermissionService(DatabaseManager db)
{
    private readonly PermissionRepository _permRepo = new(db);
    private readonly FolderRepository _folderRepo = new(db);
    private readonly UserRepository _userRepo = new(db);

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>
    /// In-memory permission cache keyed by (userId, folderId).
    /// Each entry stores the computed flags and the UTC time it was cached.
    /// </summary>
    private readonly ConcurrentDictionary<(int userId, int folderId), (PermissionFlags flags, DateTime cachedAt)> _cache = new();

    /// <summary>
    /// Gets effective permissions for a user on a given folder.
    /// Returns a cached result when available and not expired; otherwise queries
    /// the database and stores the result.
    /// </summary>
    public PermissionFlags GetEffectivePermissions(int userId, int folderId)
    {
        var key = (userId, folderId);

        if (_cache.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.cachedAt < CacheTtl)
        {
            return entry.flags;
        }

        var user = _userRepo.GetById(userId);
        if (user == null)
        {
            // Cache the "no permissions" result so we don't keep hitting the DB
            _cache[key] = (PermissionFlags.None, DateTime.UtcNow);
            return PermissionFlags.None;
        }

        var flags = _permRepo.GetEffectivePermissions(userId, folderId, user.Role, user.Department);
        _cache[key] = (flags, DateTime.UtcNow);
        return flags;
    }

    /// <summary>
    /// Checks whether a user has the specified required permission flags.
    /// </summary>
    public bool HasPermission(int userId, int folderId, PermissionFlags required)
    {
        var effective = GetEffectivePermissions(userId, folderId);
        return (effective & required) == required;
    }

    public void SetPermission(int folderId, int? userId, int? groupId, PermissionFlags flags, int grantedByUserId, DateTime? expiresAt = null)
    {
        _permRepo.DeleteForFolder(folderId, userId, groupId);
        
        // Always persist the explicit permission record (even if Flags == PermissionFlags.None).
        // This ensures an explicit Admin revoke is stored as a direct override and will
        // prevent universal rules, department auto-matching, and parent inheritance from granting access.
        _permRepo.Create(new Permission
        {
            FolderId = folderId,
            UserId = userId,
            GroupId = groupId,
            Flags = flags,
            GrantedByUserId = grantedByUserId,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = expiresAt
        });

        // Flush all cached permission calculations immediately so changes take effect across all connected clients
        InvalidateCache();
    }

    public void RemovePermission(int folderId, int? userId, int? groupId)
    {
        _permRepo.DeleteForFolder(folderId, userId, groupId);
        InvalidateCache();
    }

    public List<Permission> GetFolderPermissions(int folderId)
    {
        return _permRepo.GetForFolder(folderId);
    }

    public List<(Folder Folder, PermissionFlags Flags)> GetAccessibleFolders(int userId)
    {
        var allFolders = _folderRepo.GetFullTree();
        var user = _userRepo.GetById(userId);
        if (user == null) return [];

        var list = new List<(Folder, PermissionFlags)>();
        foreach (var f in allFolders)
        {
            var flags = _permRepo.GetEffectivePermissions(userId, f.Id, user.Role);
            if ((flags & PermissionFlags.Read) != 0)
            {
                list.Add((f, flags));
            }
        }
        return list;
    }

    // ────────────────────────────────────────────────────────────
    //  Cache invalidation
    // ────────────────────────────────────────────────────────────

    /// <summary>
    /// Clears the entire permission cache.
    /// </summary>
    public void InvalidateCache()
    {
        _cache.Clear();
    }

    /// <summary>
    /// Removes all cached entries for the specified folder.
    /// </summary>
    public void InvalidateFolderCache(int folderId)
    {
        foreach (var key in _cache.Keys)
        {
            if (key.folderId == folderId)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Removes all cached entries for the specified user.
    /// </summary>
    public void InvalidateUserCache(int userId)
    {
        foreach (var key in _cache.Keys)
        {
            if (key.userId == userId)
            {
                _cache.TryRemove(key, out _);
            }
        }
    }
}
