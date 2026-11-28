using System.Security.Cryptography;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Provides AES-256 symmetric encryption and decryption for files and in-memory byte buffers.
/// Uses AES-256-CBC with PKCS7 padding and a prepended 16-byte cryptographically random IV.
/// </summary>
public static class AesEncryptor
{
    private const int KeySizeBytes = 32; // 256 bits
    private const int IvSizeBytes = 16;  // 128 bits
    private const int BufferSize = 81920; // 80 KB streaming chunks

    /// <summary>
    /// Generates a cryptographically strong 256-bit (32 bytes) random AES key.
    /// </summary>
    public static byte[] GenerateKey()
    {
        return RandomNumberGenerator.GetBytes(KeySizeBytes);
    }

    /// <summary>
    /// Derives a 256-bit encryption key from a passphrase and salt using PBKDF2 with SHA-256.
    /// </summary>
    public static byte[] DeriveKey(string passphrase, byte[] salt, int iterations = 100_000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(passphrase);
        ArgumentNullException.ThrowIfNull(salt);

        using var pbkdf2 = new Rfc2898DeriveBytes(passphrase, salt, iterations, HashAlgorithmName.SHA256);
        return pbkdf2.GetBytes(KeySizeBytes);
    }

    /// <summary>
    /// Encrypts an in-memory byte array using AES-256. The 16-byte random IV is prepended to the result.
    /// </summary>
    public static byte[] Encrypt(byte[] plainData, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(plainData);
        ArgumentNullException.ThrowIfNull(key);

        if (key.Length != KeySizeBytes)
            throw new ArgumentException($"AES key must be {KeySizeBytes} bytes (256-bit).", nameof(key));

        byte[] iv = RandomNumberGenerator.GetBytes(IvSizeBytes);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var memoryStream = new MemoryStream();
        memoryStream.Write(iv, 0, iv.Length);

        using (var cryptoStream = new CryptoStream(memoryStream, aes.CreateEncryptor(), CryptoStreamMode.Write))
        {
            cryptoStream.Write(plainData, 0, plainData.Length);
            cryptoStream.FlushFinalBlock();
        }

        return memoryStream.ToArray();
    }

    /// <summary>
    /// Decrypts an in-memory ciphertext byte array using AES-256. The IV is read from the first 16 bytes.
    /// </summary>
    public static byte[] Decrypt(byte[] cipherData, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(cipherData);
        ArgumentNullException.ThrowIfNull(key);

        if (key.Length != KeySizeBytes)
            throw new ArgumentException($"AES key must be {KeySizeBytes} bytes (256-bit).", nameof(key));

        if (cipherData.Length < IvSizeBytes)
            throw new ArgumentException("Ciphertext is too short to contain IV.", nameof(cipherData));

        byte[] iv = new byte[IvSizeBytes];
        Buffer.BlockCopy(cipherData, 0, iv, 0, IvSizeBytes);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var cipherStream = new MemoryStream(cipherData, IvSizeBytes, cipherData.Length - IvSizeBytes);
        using var cryptoStream = new CryptoStream(cipherStream, aes.CreateDecryptor(), CryptoStreamMode.Read);
        using var plainStream = new MemoryStream();

        cryptoStream.CopyTo(plainStream);
        return plainStream.ToArray();
    }

    /// <summary>
    /// Encrypts a source file to a destination file in a memory-efficient streaming manner.
    /// </summary>
    public static async Task EncryptFileAsync(string sourcePath, string destPath, byte[] key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);
        ArgumentNullException.ThrowIfNull(key);

        string? destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

        byte[] iv = RandomNumberGenerator.GetBytes(IvSizeBytes);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        await using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using var destStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);

        // Prepend IV
        await destStream.WriteAsync(iv.AsMemory(0, iv.Length), ct);

        await using var cryptoStream = new CryptoStream(destStream, aes.CreateEncryptor(), CryptoStreamMode.Write);
        await sourceStream.CopyToAsync(cryptoStream, BufferSize, ct);
        await cryptoStream.FlushFinalBlockAsync(ct);
    }

    /// <summary>
    /// Decrypts a source file to a destination file in a memory-efficient streaming manner.
    /// </summary>
    public static async Task DecryptFileAsync(string sourcePath, string destPath, byte[] key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destPath);
        ArgumentNullException.ThrowIfNull(key);

        string? destDir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);

        await using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);

        byte[] iv = new byte[IvSizeBytes];
        int bytesRead = await sourceStream.ReadAsync(iv.AsMemory(0, IvSizeBytes), ct);
        if (bytesRead < IvSizeBytes)
            throw new InvalidDataException("Source file is too short to contain IV header.");

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        await using var destStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await using var cryptoStream = new CryptoStream(sourceStream, aes.CreateDecryptor(), CryptoStreamMode.Read);
        await cryptoStream.CopyToAsync(destStream, BufferSize, ct);
    }
}

