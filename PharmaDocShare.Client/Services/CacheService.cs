using System.IO;

namespace PharmaDocShare.Client.Services;

/// <summary>
/// Manages local cached copies of documents downloaded from the server.
/// </summary>
public sealed class CacheService
{
    private readonly string _cacheDirectory;

    public CacheService(string cachePath)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cachePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PharmaDocShare", "Cache")
            : cachePath;

        Directory.CreateDirectory(_cacheDirectory);
    }

    /// <summary>
    /// Computes full path for a cached document preserving its original name.
    /// </summary>
    public string GetLocalFilePath(int fileId, string fileName)
    {
        string subDir = Path.Combine(_cacheDirectory, fileId.ToString());
        Directory.CreateDirectory(subDir);
        return Path.Combine(subDir, fileName);
    }

    /// <summary>
    /// Writes downloaded bytes to local file cache.
    /// </summary>
    public async Task<string> SaveToCacheAsync(int fileId, string fileName, byte[] data, CancellationToken ct = default)
    {
        string filePath = GetLocalFilePath(fileId, fileName);
        await File.WriteAllBytesAsync(filePath, data, ct);
        return filePath;
    }

    /// <summary>
    /// Checks if a file is already present in cache.
    /// </summary>
    public bool IsCached(int fileId, string fileName)
    {
        string path = GetLocalFilePath(fileId, fileName);
        return File.Exists(path);
    }

    /// <summary>
    /// Deletes the cached file copy for a specific document (e.g. after version restore).
    /// </summary>
    public void DeleteCachedFile(int fileId, string fileName)
    {
        try
        {
            string path = GetLocalFilePath(fileId, fileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { }
    }

    /// <summary>
    /// Clears all cached files.
    /// </summary>
    public void ClearCache()
    {
        try
        {
            if (Directory.Exists(_cacheDirectory))
            {
                var dir = new DirectoryInfo(_cacheDirectory);
                foreach (var file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { file.Delete(); } catch { /* In use */ }
                }
            }
        }
        catch { /* Ignore */ }
    }
}
