using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace PharmaDocShare.Client.Services;

public sealed class OfflineCacheEntry
{
    public int FileId { get; set; }
    public string FileName { get; set; } = string.Empty;
    public int FolderId { get; set; }
    public int BaseVersion { get; set; }
    public string OriginalHash { get; set; } = string.Empty;
    public bool HasPendingUpload { get; set; }
    public string? PendingEditFilePath { get; set; }
    public DateTime CachedAtUtc { get; set; }
}

/// <summary>
/// Local DPAPI-encrypted cache for Pinned/Favorite files so users can view & edit offline
/// and auto-sync new versions when reconnected to the server.
/// </summary>
public sealed class OfflineSyncService
{
    private static string GetUserDir(string username)
    {
        string key = string.IsNullOrWhiteSpace(username) ? "default" : username.Trim().ToLowerInvariant();
        foreach (char c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare", "OfflineCache", key);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string GetManifestPath(string username) => Path.Combine(GetUserDir(username), "manifest.json");
    private static string GetBlobPath(string username, int fileId) => Path.Combine(GetUserDir(username), $"file_{fileId}.enc");

    private static Dictionary<int, OfflineCacheEntry> LoadManifest(string username)
    {
        try
        {
            string path = GetManifestPath(username);
            if (!File.Exists(path)) return new();
            var list = JsonSerializer.Deserialize<List<OfflineCacheEntry>>(File.ReadAllText(path));
            return list?.ToDictionary(x => x.FileId) ?? new();
        }
        catch { return new(); }
    }

    private static void SaveManifest(string username, Dictionary<int, OfflineCacheEntry> map)
    {
        try
        {
            File.WriteAllText(GetManifestPath(username), JsonSerializer.Serialize(map.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public void CacheEncryptedFile(string username, int fileId, string fileName, int folderId, int version, byte[] plainBytes)
    {
        try
        {
            byte[] encrypted = ProtectedData.Protect(plainBytes, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(GetBlobPath(username, fileId), encrypted);

            string hash = Convert.ToHexString(SHA256.HashData(plainBytes));
            var map = LoadManifest(username);
            if (!map.TryGetValue(fileId, out var entry))
                entry = new OfflineCacheEntry { FileId = fileId };

            entry.FileName = fileName;
            entry.FolderId = folderId;
            entry.BaseVersion = version;
            entry.OriginalHash = hash;
            entry.CachedAtUtc = DateTime.UtcNow;
            map[fileId] = entry;
            SaveManifest(username, map);
        }
        catch { }
    }

    public bool TryReadDecryptedCache(string username, int fileId, out byte[]? plainBytes, out OfflineCacheEntry? entry)
    {
        plainBytes = null;
        entry = null;
        try
        {
            var map = LoadManifest(username);
            if (!map.TryGetValue(fileId, out entry)) return false;
            string blob = GetBlobPath(username, fileId);
            if (!File.Exists(blob)) return false;
            byte[] encrypted = File.ReadAllBytes(blob);
            plainBytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void MarkPendingUpload(string username, int fileId, string editedFilePath)
    {
        var map = LoadManifest(username);
        if (!map.TryGetValue(fileId, out var entry)) return;
        entry.HasPendingUpload = true;
        entry.PendingEditFilePath = editedFilePath;
        SaveManifest(username, map);
    }

    public List<OfflineCacheEntry> GetPendingUploads(string username)
        => LoadManifest(username).Values.Where(x => x.HasPendingUpload && !string.IsNullOrWhiteSpace(x.PendingEditFilePath) && File.Exists(x.PendingEditFilePath)).ToList();

    public void ClearPendingUpload(string username, int fileId, int newVersion, byte[] newBytes)
    {
        CacheEncryptedFile(username, fileId, LoadManifest(username).GetValueOrDefault(fileId)?.FileName ?? $"file_{fileId}",
            LoadManifest(username).GetValueOrDefault(fileId)?.FolderId ?? 0, newVersion, newBytes);
        var map = LoadManifest(username);
        if (map.TryGetValue(fileId, out var entry))
        {
            entry.HasPendingUpload = false;
            entry.PendingEditFilePath = null;
            SaveManifest(username, map);
        }
    }

    public (int CachedCount, int PendingCount) GetCounts(string username)
    {
        var vals = LoadManifest(username).Values.ToList();
        return (vals.Count, vals.Count(x => x.HasPendingUpload));
    }
}
