using System.Collections.Concurrent;
using System.IO;
using PharmaDocShare.Core.Services;
using Serilog;

namespace PharmaDocShare.Client.Services;

/// <summary>
/// Monitors opened files in local cache and triggers automatic background upload
/// when the user saves changes in their native Windows program (Word, Excel, etc.).
/// </summary>
public sealed class FileWatcherService : IDisposable
{
    private readonly ConcurrentDictionary<string, WatchedFileEntry> _watchedFiles = new();
    private readonly int _debounceMs;

    public event Action<int, int, string, string>? FileModified;

    public FileWatcherService(int debounceMs = 1500)
    {
        _debounceMs = debounceMs;
    }

    /// <summary>
    /// Starts monitoring a local file for native app saves.
    /// </summary>
    public void WatchFile(int fileId, int folderId, string localPath, string initialHash)
    {
        if (_watchedFiles.ContainsKey(localPath)) return;

        string? dir = Path.GetDirectoryName(localPath);
        string fileName = Path.GetFileName(localPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

        var watcher = new FileSystemWatcher(dir, fileName)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };

        var entry = new WatchedFileEntry(fileId, folderId, localPath, initialHash, watcher, _debounceMs, OnDebouncedChange);
        _watchedFiles[localPath] = entry;

        watcher.Changed += (s, e) => entry.TriggerChange();
        watcher.Created += (s, e) => entry.TriggerChange();
        Log.Information("Started watching {FilePath} for native app saves (Folder {FolderId})", localPath, folderId);
    }

    /// <summary>
    /// Synchronously checks if file was modified and forces immediate upload callback if changed.
    /// Called when the native program exits.
    /// </summary>
    public void FlushIfModified(string localPath)
    {
        if (_watchedFiles.TryGetValue(localPath, out var entry))
        {
            OnDebouncedChange(entry);
        }
    }

    private void OnDebouncedChange(WatchedFileEntry entry)
    {
        try
        {
            // Wait briefly for native app to finish releasing file write handle
            if (!WaitForFileAvailable(entry.LocalPath, 4000))
            {
                Log.Warning("File {FilePath} was still busy after debounce", entry.LocalPath);
                return;
            }

            string newHash = FileHashService.ComputeFileHashAsync(entry.LocalPath).GetAwaiter().GetResult();
            if (!string.Equals(newHash, entry.LastHash, StringComparison.OrdinalIgnoreCase))
            {
                entry.LastHash = newHash;
                Log.Information("Native app save detected for file {FileId}: {FilePath}. Auto-uploading directly to server...", entry.FileId, entry.LocalPath);
                FileModified?.Invoke(entry.FileId, entry.FolderId, entry.LocalPath, newHash);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error processing native save change for {FilePath}", entry.LocalPath);
        }
    }

    /// <summary>
    /// Stops watching a specific file.
    /// </summary>
    public void StopWatching(string localPath)
    {
        if (_watchedFiles.TryRemove(localPath, out var entry))
        {
            entry.Dispose();
            Log.Information("Stopped watching {FilePath}", localPath);
        }
    }

    private static bool WaitForFileAvailable(string filePath, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try
            {
                using var fs = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(200);
            }
        }
        return false;
    }

    public void Dispose()
    {
        foreach (var entry in _watchedFiles.Values)
        {
            entry.Dispose();
        }
        _watchedFiles.Clear();
    }
}

internal sealed class WatchedFileEntry : IDisposable
{
    public int FileId { get; }
    public int FolderId { get; }
    public string LocalPath { get; }
    public string LastHash { get; set; }

    private readonly FileSystemWatcher _watcher;
    private readonly System.Timers.Timer _debounceTimer;
    private readonly Action<WatchedFileEntry> _callback;

    public WatchedFileEntry(int fileId, int folderId, string localPath, string initialHash, FileSystemWatcher watcher, int debounceMs, Action<WatchedFileEntry> callback)
    {
        FileId = fileId;
        FolderId = folderId;
        LocalPath = localPath;
        LastHash = initialHash;
        _watcher = watcher;
        _callback = callback;

        _debounceTimer = new System.Timers.Timer(debounceMs) { AutoReset = false };
        _debounceTimer.Elapsed += (s, e) => _callback(this);
    }

    public void TriggerChange()
    {
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public void Dispose()
    {
        _debounceTimer.Dispose();
        _watcher.Dispose();
    }
}
