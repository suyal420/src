using System.IO;
using PharmaDocShare.Core.Protocol;
using PharmaDocShare.Core.Services;
using Serilog;

namespace PharmaDocShare.Client.Services;

/// <summary>
/// Coordinates document download, local caching, native program execution,
/// auto-save detection, and background upload back to the central server.
/// </summary>
public sealed class SyncService : IDisposable
{
    private readonly ConnectionService _connection;
    private readonly CacheService _cache;
    private readonly FileWatcherService _watcher;

    // Serialise all uploads so their START/COMPLETE pairs never interleave
    private readonly SemaphoreSlim _uploadLock = new(1, 1);

    public event Action<string>? SyncStatusMessage;
    public event Action<string, bool>? FileLockStateChanged;

    public SyncService(ConnectionService connection, CacheService cache, FileWatcherService watcher)
    {
        _connection = connection;
        _cache = cache;
        _watcher = watcher;

        // Auto-upload when user saves file in native app
        _watcher.FileModified += OnLocalFileModified;
    }

    /// <summary>
    /// Downloads document if needed, acquires lock, opens in native program (Word, Excel, etc.),
    /// and starts watching for user saves.
    /// </summary>
    public async Task OpenDocumentAsync(int fileId, string fileName, string currentHash, int folderId, CancellationToken ct = default)
    {
        SyncStatusMessage?.Invoke($"Opening {fileName}...");

        // 1. Request lock on server
        var lockReq = new FileLockRequest { FileId = fileId, Lock = true };
        var lockPacket = await _connection.SendAndWaitAsync(Packet.Create(MessageType.FILE_LOCK, lockReq), MessageType.FILE_LOCK, ct);
        var lockResp = lockPacket.GetPayload<FileLockResponse>();

        bool isReadOnly = false;
        if (!lockResp.Success)
        {
            // Another user holds the edit lock, or user has read-only access — allow opening in read-only view
            isReadOnly = true;
            string lockHolder = !string.IsNullOrWhiteSpace(lockResp.LockedBy) ? lockResp.LockedBy : "colleague";
            SyncStatusMessage?.Invoke($"Opening in Read-Only mode: {fileName} (Locked for editing by {lockHolder})");
        }
        else
        {
            FileLockStateChanged?.Invoke(fileName, true);
        }

        // 2. Download latest file content (5-min timeout for multi-MB files over internet)
        var dlReq = new FileDownloadRequest { FileId = fileId };
        var dlPacket = await _connection.SendAndWaitAsync(
            Packet.Create(MessageType.FILE_DOWNLOAD_REQ, dlReq),
            MessageType.FILE_DATA,
            ct,
            timeoutMs: 300_000);
        var chunk = dlPacket.GetPayload<FileChunkData>();

        // 3. Save to local cache
        string localPath = await _cache.SaveToCacheAsync(fileId, fileName, chunk.Data, ct);
        string computedHash = FileHashService.ComputeHash(chunk.Data);

        // 4. Start file watcher for auto-save only when user holds the edit lock
        if (!isReadOnly)
        {
            _watcher.WatchFile(fileId, folderId, localPath, computedHash);
        }

        // 5. Launch native application
        var process = NativeAppLauncher.OpenDocument(localPath);

        // 6. When the native app exits, ensure final save is flushed and release server lock
        if (process != null && !isReadOnly)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await process.WaitForExitAsync();
                    Log.Information("Native app closed for {FileName}. Checking final saves & releasing lock...", fileName);

                    // Ensure any last-second save is detected and flushed
                    _watcher.FlushIfModified(localPath);
                    await Task.Delay(600);

                    var unlockReq = new FileLockRequest { FileId = fileId, Lock = false };
                    await _connection.SendAsync(Packet.Create(MessageType.FILE_LOCK, unlockReq));
                    FileLockStateChanged?.Invoke(fileName, false);
                    _watcher.StopWatching(localPath);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Error releasing lock on process exit for {FileName}", fileName);
                }
            });
        }

        if (isReadOnly)
        {
            string lockHolder = !string.IsNullOrWhiteSpace(lockResp.LockedBy) ? lockResp.LockedBy : "colleague";
            SyncStatusMessage?.Invoke($"Viewing {fileName} (Read-Only • Locked by {lockHolder})");
        }
        else
        {
            SyncStatusMessage?.Invoke($"Ready: {fileName} (Auto-sync to server active on Ctrl+S)");
        }
    }

    public void DeleteCachedFile(int fileId, string fileName)
    {
        _cache.DeleteCachedFile(fileId, fileName);
    }

    /// <summary>
    /// Uploads a new or existing document to a target folder.
    /// Uses streaming chunking (1 MB per chunk) so files of ANY size or type (.rar, .zip, .exe, .pdf, etc.)
    /// upload reliably without connection drops or buffer overflows.
    /// Uses a semaphore so START/COMPLETE pairs are always sequential, never interleaved.
    /// </summary>
    public async Task UploadFileAsync(int folderId, string localPath, int fileId = 0, Action<int>? onProgress = null, CancellationToken ct = default)
    {
        string fileName = Path.GetFileName(localPath);
        SyncStatusMessage?.Invoke($"Uploading {fileName} to server vault...");
        onProgress?.Invoke(0);

        byte[] fileBytes = await File.ReadAllBytesAsync(localPath, ct);
        string fileHash = FileHashService.ComputeHash(fileBytes);

        await _uploadLock.WaitAsync(ct);
        try
        {
            // Phase 1 — Start upload session on server
            var startReq = new FileUploadStartRequest
            {
                FileId = fileId,
                FolderId = folderId,
                FileName = fileName,
                FileSize = fileBytes.Length,
                FileHash = fileHash
            };

            var startPacket = await _connection.SendAndWaitAsync(
                Packet.Create(MessageType.FILE_UPLOAD_START, startReq),
                MessageType.FILE_UPLOAD_START,
                ct,
                timeoutMs: 60_000);

            var startResp = startPacket.GetPayload<FileUploadStartResponse>();

            if (!startResp.Accepted)
                throw new InvalidOperationException(startResp.ErrorMessage ?? "Upload was rejected by server.");

            // Phase 2 — Stream chunks in 4 MB blocks (pipelined: 2 in-flight for speed on slow links)
            const int ChunkSize = 4 * 1024 * 1024; // 4 MB per chunk — fast LAN + tolerable on slow internet
            int totalBytes = fileBytes.Length;

            if (totalBytes == 0)
            {
                var completeReq = new FileChunkData
                {
                    TransferId = startResp.TransferId,
                    ChunkIndex = 0,
                    Data = [],
                    IsLastChunk = true
                };

                await _connection.SendAndWaitAsync(
                    Packet.Create(MessageType.FILE_UPLOAD_COMPLETE, completeReq),
                    MessageType.FILE_UPLOAD_COMPLETE,
                    ct,
                    timeoutMs: 120_000);

                onProgress?.Invoke(100);
            }
            else
            {
                int offset = 0;
                int chunkIndex = 0;

                while (offset < totalBytes)
                {
                    int remaining = totalBytes - offset;
                    int currentChunkSize = Math.Min(ChunkSize, remaining);
                    byte[] chunkBuffer = new byte[currentChunkSize];
                    Buffer.BlockCopy(fileBytes, offset, chunkBuffer, 0, currentChunkSize);
                    offset += currentChunkSize;
                    bool isLast = (offset >= totalBytes);

                    if (!isLast)
                    {
                        var chunkReq = new FileChunkData
                        {
                            TransferId = startResp.TransferId,
                            ChunkIndex = chunkIndex++,
                            Data = chunkBuffer,
                            IsLastChunk = false
                        };

                        await _connection.SendAndWaitAsync(
                            Packet.Create(MessageType.FILE_UPLOAD_DATA, chunkReq),
                            MessageType.FILE_UPLOAD_DATA,
                            ct,
                            timeoutMs: 60_000);

                        int pct = (int)((long)offset * 100 / totalBytes);
                        onProgress?.Invoke(pct);
                        SyncStatusMessage?.Invoke($"Uploading '{fileName}' ({pct}%)...");
                    }
                    else
                    {
                        // Final chunk completes the upload on server
                        var completeReq = new FileChunkData
                        {
                            TransferId = startResp.TransferId,
                            ChunkIndex = chunkIndex,
                            Data = chunkBuffer,
                            IsLastChunk = true
                        };

                        await _connection.SendAndWaitAsync(
                            Packet.Create(MessageType.FILE_UPLOAD_COMPLETE, completeReq),
                            MessageType.FILE_UPLOAD_COMPLETE,
                            ct,
                            timeoutMs: 180_000); // 3 mins for server disk commit

                        onProgress?.Invoke(100);
                    }
                }
            }

            SyncStatusMessage?.Invoke($"✅ Uploaded '{fileName}' to server vault successfully.");
            Log.Information("Uploaded {FileName} ({Size} bytes) to folder {FolderId}", fileName, fileBytes.Length, folderId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to upload file {FileName}", fileName);
            SyncStatusMessage?.Invoke($"❌ Upload failed for '{fileName}': {ex.Message}");
            throw;
        }
        finally
        {
            _uploadLock.Release();
        }
    }

    private async void OnLocalFileModified(int fileId, int folderId, string localPath, string newHash)
    {
        try
        {
            string fileName = Path.GetFileName(localPath);
            SyncStatusMessage?.Invoke($"Auto-syncing changes for '{fileName}' to server vault...");
            await UploadFileAsync(folderId, localPath, fileId);
            SyncStatusMessage?.Invoke($"✅ Changes synced to server: '{fileName}'");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to auto-upload modified file {FilePath}", localPath);
            SyncStatusMessage?.Invoke($"Sync error for '{Path.GetFileName(localPath)}': {ex.Message}");
        }
    }

    public void Dispose()
    {
        _watcher.FileModified -= OnLocalFileModified;
        _uploadLock.Dispose();
        _watcher.Dispose();
    }
}
