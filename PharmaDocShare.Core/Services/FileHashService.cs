using System.Security.Cryptography;

namespace PharmaDocShare.Core.Services;

/// <summary>
/// Computes and verifies SHA-256 cryptographic hashes for document integrity assurance.
/// </summary>
public static class FileHashService
{
    private const int BufferSize = 81920;

    /// <summary>
    /// Computes lowercase hex SHA-256 hash of an in-memory byte buffer.
    /// </summary>
    public static string ComputeHash(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Streams and computes lowercase hex SHA-256 hash of a file without loading entire content into memory.
    /// </summary>
    public static async Task<string> ComputeFileHashAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (!File.Exists(filePath))
            throw new FileNotFoundException("File not found for hash calculation.", filePath);

        using var sha256 = SHA256.Create();
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        byte[] hash = await sha256.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies if a file matches an expected SHA-256 hash.
    /// </summary>
    public static async Task<bool> VerifyFileHashAsync(string filePath, string expectedHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(expectedHash) || !File.Exists(filePath))
            return false;

        string computed = await ComputeFileHashAsync(filePath, ct);
        return string.Equals(computed, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

