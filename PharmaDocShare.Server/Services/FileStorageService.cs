using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PharmaDocShare.Core.Crypto;
using PharmaDocShare.Core.Database;
using PharmaDocShare.Core.Models;
using Serilog;

namespace PharmaDocShare.Server.Services;

/// <summary>
/// Manages encrypted at-rest storage for document files and version histories.
/// </summary>
public sealed class FileStorageService
{
    private readonly string _primaryStoragePath;
    private readonly List<string> _storagePools = [];
    private readonly long _minFreeSpaceThresholdBytes;
    private readonly byte[] _masterKey;

    public FileStorageService(AppConfig config)
    {
        // Primary storage path
        string basePath = config.Server?.StoragePath ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Storage");
        _primaryStoragePath = Path.Combine(basePath, ".pharma_vault");
        EnsureVaultDirectory(_primaryStoragePath);
        _storagePools.Add(_primaryStoragePath);

        // Additional HDD storage drives (configured in appsettings.json)
        if (config.Server?.AdditionalStoragePaths != null)
        {
            foreach (var extraPath in config.Server.AdditionalStoragePaths)
            {
                if (!string.IsNullOrWhiteSpace(extraPath))
                {
                    string extraVault = Path.Combine(extraPath, ".pharma_vault");
                    EnsureVaultDirectory(extraVault);
                    if (!_storagePools.Contains(extraVault, StringComparer.OrdinalIgnoreCase))
                    {
                        _storagePools.Add(extraVault);
                        Log.Information("Registered additional HDD storage pool: {Path}", extraVault);
                    }
                }
            }
        }

        _minFreeSpaceThresholdBytes = Math.Max(100, config.Server?.MinFreeSpaceThresholdMb ?? 1024) * 1024 * 1024;

        // Derive storage encryption key
        string rawKey = config.Security?.EncryptionKey ?? "PharmaDocShare-Default-Secure-MasterKey-2026!";
        _masterKey = AesEncryptor.DeriveKey(rawKey, "PharmaVaultSalt2026"u8.ToArray());
    }

    private static void EnsureVaultDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var di = new DirectoryInfo(path);
            if (!di.Attributes.HasFlag(FileAttributes.Hidden))
                di.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        }
        catch { }
    }

    /// <summary>
    /// Dynamically registers a new HDD storage path to the pool at runtime.
    /// </summary>
    public void AddStorageDrive(string drivePath)
    {
        if (string.IsNullOrWhiteSpace(drivePath)) return;
        string vault = Path.Combine(drivePath, ".pharma_vault");
        EnsureVaultDirectory(vault);
        lock (_storagePools)
        {
            if (!_storagePools.Contains(vault, StringComparer.OrdinalIgnoreCase))
            {
                _storagePools.Add(vault);
                Log.Information("Added new HDD storage pool dynamically: {Path}", vault);
            }
        }
    }

    /// <summary>
    /// Chooses the best storage HDD pool for saving data.
    /// If primary HDD is low on free space, automatically spills over to secondary HDDs.
    /// </summary>
    private string GetBestStorageDirectory(long requiredBytes)
    {
        // 1. Check primary storage HDD
        if (HasSufficientSpace(_primaryStoragePath, requiredBytes))
        {
            return _primaryStoragePath;
        }

        Log.Warning("Primary HDD storage {Path} is low on space. Evaluating secondary HDD storage pools...", _primaryStoragePath);

        // 2. Check configured secondary HDDs
        lock (_storagePools)
        {
            foreach (var pool in _storagePools)
            {
                if (string.Equals(pool, _primaryStoragePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (HasSufficientSpace(pool, requiredBytes))
                {
                    Log.Information("Spilling over to secondary HDD pool: {Pool}", pool);
                    return pool;
                }
            }
        }

        // 3. Dynamic Auto-Spillover: If no configured extra pool has space, check all mounted fixed drives on Windows
        try
        {
            var bestDrive = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .OrderByDescending(d => d.AvailableFreeSpace)
                .FirstOrDefault();

            if (bestDrive != null && bestDrive.AvailableFreeSpace > (_minFreeSpaceThresholdBytes + requiredBytes))
            {
                string autoPool = Path.Combine(bestDrive.RootDirectory.FullName, "PharmaDocShare_Storage", ".pharma_vault");
                EnsureVaultDirectory(autoPool);
                lock (_storagePools)
                {
                    if (!_storagePools.Contains(autoPool, StringComparer.OrdinalIgnoreCase))
                    {
                        _storagePools.Add(autoPool);
                    }
                }
                Log.Warning("Auto-spillover: Routed file storage to HDD {Drive} ({FreeGb:F1} GB free): {Path}",
                    bestDrive.Name, (double)bestDrive.AvailableFreeSpace / (1024 * 1024 * 1024), autoPool);
                return autoPool;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to auto-discover secondary storage drives");
        }

        return _primaryStoragePath;
    }

    private bool HasSufficientSpace(string path, long requiredBytes)
    {
        try
        {
            string root = Path.GetPathRoot(Path.GetFullPath(path)) ?? path;
            var drive = new DriveInfo(root);
            if (drive.IsReady)
            {
                return drive.AvailableFreeSpace > (_minFreeSpaceThresholdBytes + requiredBytes);
            }
        }
        catch { }
        return true;
    }

    /// <summary>
    /// Resolves the absolute path of a stored encrypted file across all storage HDDs.
    /// </summary>
    private string ResolveFilePath(string relativeStoragePath)
    {
        string primaryCandidate = Path.Combine(_primaryStoragePath, relativeStoragePath);
        if (File.Exists(primaryCandidate)) return primaryCandidate;

        lock (_storagePools)
        {
            foreach (var pool in _storagePools)
            {
                string candidate = Path.Combine(pool, relativeStoragePath);
                if (File.Exists(candidate)) return candidate;
            }
        }

        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
            {
                string autoCandidate = Path.Combine(drive.RootDirectory.FullName, "PharmaDocShare_Storage", ".pharma_vault", relativeStoragePath);
                if (File.Exists(autoCandidate)) return autoCandidate;
            }
        }
        catch { }

        return primaryCandidate;
    }

    /// <summary>
    /// Encrypts and writes raw file data to the versioned storage vault on the best available HDD.
    /// </summary>
    public async Task<string> StoreFileAsync(byte[] data, int fileId, int version, CancellationToken ct = default)
    {
        byte[] encrypted = AesEncryptor.Encrypt(data, _masterKey);
        string targetVault = GetBestStorageDirectory(encrypted.Length);

        string fileDir = Path.Combine(targetVault, fileId.ToString());
        Directory.CreateDirectory(fileDir);

        string relativePath = Path.Combine(fileId.ToString(), $"v{version}.enc");
        string fullPath = Path.Combine(targetVault, relativePath);

        await File.WriteAllBytesAsync(fullPath, encrypted, ct);

        Log.Information("Stored encrypted file {FileId} version {Version} at {Path}", fileId, version, fullPath);
        return relativePath;
    }

    /// <summary>
    /// Reads and decrypts file data for transmission to the client, searching across all storage HDDs.
    /// </summary>
    public async Task<byte[]> RetrieveFileAsync(string relativeStoragePath, CancellationToken ct = default)
    {
        string fullPath = ResolveFilePath(relativeStoragePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Encrypted document file was not found on server storage.", fullPath);

        byte[] encrypted = await File.ReadAllBytesAsync(fullPath, ct);
        return AesEncryptor.Decrypt(encrypted, _masterKey);
    }

    /// <summary>
    /// Deletes a specific storage file across pools.
    /// </summary>
    public bool DeleteFile(string relativeStoragePath)
    {
        try
        {
            string fullPath = ResolveFilePath(relativeStoragePath);
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
                return true;
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to delete storage file: {Path}", relativeStoragePath);
        }
        return false;
    }

    /// <summary>
    /// Deletes the directory containing all versions of a specific file across all storage HDDs.
    /// </summary>
    public bool DeleteFileDirectory(int fileId)
    {
        bool deleted = false;
        lock (_storagePools)
        {
            foreach (var pool in _storagePools)
            {
                try
                {
                    string fileDir = Path.Combine(pool, fileId.ToString());
                    if (Directory.Exists(fileDir))
                    {
                        Directory.Delete(fileDir, recursive: true);
                        deleted = true;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Failed to delete directory for file {FileId} in pool {Pool}", fileId, pool);
                }
            }
        }
        return deleted;
    }

    /// <summary>
    /// Calculates total storage occupied by all files in bytes across all storage HDDs.
    /// </summary>
    public long GetTotalStorageUsed()
    {
        long total = 0;
        lock (_storagePools)
        {
            foreach (var pool in _storagePools)
            {
                if (Directory.Exists(pool))
                {
                    try
                    {
                        var dirInfo = new DirectoryInfo(pool);
                        total += dirInfo.EnumerateFiles("*", SearchOption.AllDirectories).Sum(fi => fi.Length);
                    }
                    catch { }
                }
            }
        }
        return total;
    }

    /// <summary>
    /// Creates a zip archive backup of all encrypted documents and SQLite database.
    /// Safely handles active database locks using SQLite online VACUUM INTO and FileShare.ReadWrite streams.
    /// </summary>
    public async Task<string> CreateBackupAsync(string backupDirectory, string databasePath, CancellationToken ct = default)
    {
        Directory.CreateDirectory(backupDirectory);
        string zipFileName = $"PharmaBackup_{DateTime.UtcNow:yyyyMMdd_HHmmss}.zip";
        string zipFilePath = Path.Combine(backupDirectory, zipFileName);

        await Task.Run(() =>
        {
            using var zipArchive = ZipFile.Open(zipFilePath, ZipArchiveMode.Create);

            // Safely snapshot SQLite DB file without lock violations
            if (File.Exists(databasePath))
            {
                string tempDbSnapshot = Path.Combine(Path.GetTempPath(), $"pharma_snapshot_{Guid.NewGuid():N}.db");
                bool vacuumSucceeded = false;

                try
                {
                    // 1. Attempt SQLite online VACUUM INTO for a 100% consistent WAL-flushed snapshot
                    try
                    {
                        var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                        {
                            DataSource = databasePath,
                            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                            Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Shared
                        };
                        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(csb.ToString());
                        conn.Open();

                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = "VACUUM INTO @dest;";
                        cmd.Parameters.AddWithValue("@dest", tempDbSnapshot);
                        cmd.ExecuteNonQuery();
                        vacuumSucceeded = File.Exists(tempDbSnapshot);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "VACUUM INTO snapshot failed, falling back to non-locking FileShare.ReadWrite copy");
                        vacuumSucceeded = false;
                    }

                    // 2. Fallback: Copy via FileStream with FileShare.ReadWrite so active locks don't block
                    if (!vacuumSucceeded)
                    {
                        using (var src = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var dst = new FileStream(tempDbSnapshot, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            src.CopyTo(dst);
                        }
                    }

                    // Write SQLite DB to zip
                    var dbEntry = zipArchive.CreateEntry("pharma.db", CompressionLevel.Optimal);
                    using (var entryStream = dbEntry.Open())
                    using (var snapStream = new FileStream(tempDbSnapshot, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        snapStream.CopyTo(entryStream);
                    }

                    // If fallback was used, check for WAL and SHM files
                    if (!vacuumSucceeded)
                    {
                        string walPath = databasePath + "-wal";
                        if (File.Exists(walPath))
                        {
                            try
                            {
                                var walEntry = zipArchive.CreateEntry("pharma.db-wal", CompressionLevel.Optimal);
                                using var entryStream = walEntry.Open();
                                using var walStream = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                walStream.CopyTo(entryStream);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(ex, "Could not capture WAL file in backup fallback");
                            }
                        }
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempDbSnapshot)) File.Delete(tempDbSnapshot);
                    }
                    catch { }
                }
            }

            // Add all files from all storage HDD pools with FileShare.ReadWrite so active uploads don't block
            lock (_storagePools)
            {
                foreach (var pool in _storagePools)
                {
                    if (Directory.Exists(pool))
                    {
                        var files = Directory.GetFiles(pool, "*", SearchOption.AllDirectories);
                        foreach (var file in files)
                        {
                            try
                            {
                                string relative = Path.GetRelativePath(pool, file);
                                var entry = zipArchive.CreateEntry(Path.Combine("Storage", relative), CompressionLevel.Fastest);
                                using var entryStream = entry.Open();
                                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                                fs.CopyTo(entryStream);
                            }
                            catch (Exception ex)
                            {
                                Log.Warning(ex, "Failed to include file in backup: {FilePath}", file);
                            }
                        }
                    }
                }
            }
        }, ct);

        Log.Information("Backup successfully created at: {ZipPath}", zipFilePath);
        return zipFilePath;
    }

    /// <summary>
    /// Restores the SQLite database and vault storage files from a backup zip archive.
    /// </summary>
    public async Task RestoreBackupAsync(string zipFilePath, string databasePath, CancellationToken ct = default)
    {
        if (!File.Exists(zipFilePath))
            throw new FileNotFoundException("Backup archive not found.", zipFilePath);

        await Task.Run(() =>
        {
            using var zipArchive = ZipFile.OpenRead(zipFilePath);

            // 1. Extract pharma.db
            var dbEntry = zipArchive.GetEntry("pharma.db");
            if (dbEntry != null)
            {
                SqliteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();

                string tempRestoreDb = Path.Combine(Path.GetTempPath(), $"restore_db_{Guid.NewGuid():N}.db");
                dbEntry.ExtractToFile(tempRestoreDb, overwrite: true);

                File.Copy(tempRestoreDb, databasePath, overwrite: true);
                try { File.Delete(tempRestoreDb); } catch { }

                // Remove active WAL & SHM to prevent mismatch
                string wal = databasePath + "-wal";
                string shm = databasePath + "-shm";
                if (File.Exists(wal)) try { File.Delete(wal); } catch { }
                if (File.Exists(shm)) try { File.Delete(shm); } catch { }
            }

            // 2. Extract Storage files
            foreach (var entry in zipArchive.Entries)
            {
                if (entry.FullName.StartsWith("Storage/", StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.StartsWith("Storage\\", StringComparison.OrdinalIgnoreCase))
                {
                    string rel = entry.FullName.Substring("Storage/".Length).Replace('/', Path.DirectorySeparatorChar);
                    if (string.IsNullOrWhiteSpace(rel)) continue;
                    string target = Path.Combine(_primaryStoragePath, rel);
                    string? dir = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    entry.ExtractToFile(target, overwrite: true);
                }
            }
        }, ct);

        Log.Information("Successfully restored database and vault storage from {ZipPath}", zipFilePath);
    }
}

