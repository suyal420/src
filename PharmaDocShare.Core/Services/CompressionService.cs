using K4os.Compression.LZ4;

namespace PharmaDocShare.Core.Services;

/// <summary>
/// Provides fast in-memory and file compression using LZ4 for high-throughput LAN transfers.
/// </summary>
public static class CompressionService
{
    private const int BufferSize = 81920;

    /// <summary>
    /// Compresses a raw byte array using LZ4 pickler.
    /// </summary>
    public static byte[] Compress(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0) return [];
        return LZ4Pickler.Pickle(data);
    }

    /// <summary>
    /// Decompresses LZ4-pickled data back to original bytes.
    /// </summary>
    public static byte[] Decompress(byte[] compressedData)
    {
        ArgumentNullException.ThrowIfNull(compressedData);
        if (compressedData.Length == 0) return [];
        return LZ4Pickler.Unpickle(compressedData);
    }

    /// <summary>
    /// Compresses a source file to a destination file.
    /// </summary>
    public static async Task CompressFileAsync(string sourcePath, string destPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);

        byte[] rawBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] compressed = Compress(rawBytes);

        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(destPath, compressed, ct);
    }

    /// <summary>
    /// Decompresses a compressed file to a destination file.
    /// </summary>
    public static async Task DecompressFileAsync(string sourcePath, string destPath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);

        byte[] compressed = await File.ReadAllBytesAsync(sourcePath, ct);
        byte[] decompressed = Decompress(compressed);

        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await File.WriteAllBytesAsync(destPath, decompressed, ct);
    }
}

