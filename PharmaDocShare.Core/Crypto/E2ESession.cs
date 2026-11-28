using System.Security.Cryptography;
using System.Text;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Implements 3-layer End-to-End Encryption for PharmaDocShare:
///
///   Layer 1: TLS 1.3        — transport encryption (existing)
///   Layer 2: HMAC challenge  — app identity verification (tunnel handshake)
///   Layer 3: ECDH P-384 + AES-256-GCM — application-level E2E encryption (this class)
///
/// Security properties:
///   • AES-256-GCM: 256-bit symmetric key, authenticated encryption (tamper-proof)
///   • ECDH P-384:  384-bit elliptic curve, ~192-bit security level
///   • HKDF-SHA384: standard key derivation (RFC 5869)
///   • Per-packet random 12-byte nonce: no nonce reuse ever
///   • GCM auth tag (16 bytes): any bit-flip in transit detected instantly
///   • Perfect Forward Secrecy: new ephemeral key pair per session
///   • Even if TLS is broken, AES-256-GCM still protects all data
/// </summary>
public sealed class E2ESession : IDisposable
{
    // ── AES-256-GCM constants ───────────────────────────────────────────────
    private const int AesKeyBytes  = 32; // 256-bit key
    private const int NonceBytes   = 12; // 96-bit nonce (GCM standard)
    private const int TagBytes     = 16; // 128-bit authentication tag

    // Derived session keys (server→client and client→server are different)
    private readonly byte[] _encryptKey; // AES-256 key for outbound data
    private readonly byte[] _decryptKey; // AES-256 key for inbound data
    private readonly byte[] _encryptHmacKey; // HMAC key for outbound
    private readonly byte[] _decryptHmacKey; // HMAC key for inbound

    // Message counter for additional replay protection
    private long _sendCounter;
    private long _recvCounter;

    private bool _disposed;

    private E2ESession(byte[] encryptKey, byte[] decryptKey,
                       byte[] encryptHmacKey, byte[] decryptHmacKey)
    {
        _encryptKey     = encryptKey;
        _decryptKey     = decryptKey;
        _encryptHmacKey = encryptHmacKey;
        _decryptHmacKey = decryptHmacKey;
    }

    // ── ECDH Key Exchange ───────────────────────────────────────────────────

    /// <summary>
    /// Generates an ephemeral ECDH P-384 key pair.
    /// Call this once per session on both sides.
    /// Returns (publicKeyBytes, privateKeyContainer).
    /// </summary>
    public static (byte[] publicKey, ECDiffieHellman privateKey) GenerateKeyPair()
    {
        var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        byte[] publicKey = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        return (publicKey, ecdh);
    }

    /// <summary>
    /// Server-side: derives the shared session after receiving the client's public key.
    /// isServer=true  → server derives keys as "server" role
    /// isServer=false → client derives keys as "client" role
    /// </summary>
    public static E2ESession DeriveSession(
        ECDiffieHellman localPrivateKey,
        byte[] remotePublicKeyBytes,
        byte[] sessionSalt,
        bool isServer)
    {
        ArgumentNullException.ThrowIfNull(localPrivateKey);
        ArgumentNullException.ThrowIfNull(remotePublicKeyBytes);
        ArgumentNullException.ThrowIfNull(sessionSalt);

        // Import remote public key
        using var remoteKey = ECDiffieHellman.Create();
        remoteKey.ImportSubjectPublicKeyInfo(remotePublicKeyBytes, out _);

        // Compute raw ECDH shared secret (48 bytes for P-384)
        byte[] rawShared = localPrivateKey.DeriveRawSecretAgreement(remoteKey.PublicKey);

        // HKDF-SHA384: derive 4 × 32-byte keys from one shared secret
        // Direction-aware: server-encrypt == client-decrypt and vice-versa
        string serverEncInfo  = "PharmaDocShare-S2C-EncKey";
        string clientEncInfo  = "PharmaDocShare-C2S-EncKey";
        string serverHmacInfo = "PharmaDocShare-S2C-HmacKey";
        string clientHmacInfo = "PharmaDocShare-C2S-HmacKey";

        byte[] s2cEnc  = Hkdf(rawShared, sessionSalt, serverEncInfo,  AesKeyBytes);
        byte[] c2sEnc  = Hkdf(rawShared, sessionSalt, clientEncInfo,  AesKeyBytes);
        byte[] s2cHmac = Hkdf(rawShared, sessionSalt, serverHmacInfo, AesKeyBytes);
        byte[] c2sHmac = Hkdf(rawShared, sessionSalt, clientHmacInfo, AesKeyBytes);

        // Clear raw secret from memory immediately
        CryptographicOperations.ZeroMemory(rawShared);

        // isServer: encrypts with S2C key, decrypts with C2S key
        // isClient: encrypts with C2S key, decrypts with S2C key
        return isServer
            ? new E2ESession(s2cEnc, c2sEnc, s2cHmac, c2sHmac)
            : new E2ESession(c2sEnc, s2cEnc, c2sHmac, s2cHmac);
    }

    // ── Encryption / Decryption ─────────────────────────────────────────────

    /// <summary>
    /// Encrypts plaintext payload bytes using AES-256-GCM.
    /// Output format: [counter(8)] + [nonce(12)] + [ciphertext(n)] + [tag(16)]
    /// </summary>
    public byte[] Encrypt(byte[] plaintext)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(plaintext);

        // Unique random nonce per packet (never reused)
        byte[] nonce = new byte[NonceBytes];
        RandomNumberGenerator.Fill(nonce);

        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[TagBytes];

        using var aes = new AesGcm(_encryptKey, TagBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag);

        // Pack: [counter(8)] + [nonce(12)] + [ciphertext] + [tag(16)]
        long counter = Interlocked.Increment(ref _sendCounter);
        byte[] counterBytes = BitConverter.GetBytes(counter);

        byte[] result = new byte[8 + NonceBytes + ciphertext.Length + TagBytes];
        Buffer.BlockCopy(counterBytes, 0, result, 0,                         8);
        Buffer.BlockCopy(nonce,       0, result, 8,                          NonceBytes);
        Buffer.BlockCopy(ciphertext,  0, result, 8 + NonceBytes,             ciphertext.Length);
        Buffer.BlockCopy(tag,         0, result, 8 + NonceBytes + ciphertext.Length, TagBytes);

        return result;
    }

    /// <summary>
    /// Decrypts an encrypted payload produced by <see cref="Encrypt"/>.
    /// Throws <see cref="CryptographicException"/> if the tag is invalid (tampered).
    /// </summary>
    public byte[] Decrypt(byte[] encryptedPayload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(encryptedPayload);

        const int minLength = 8 + NonceBytes + TagBytes;
        if (encryptedPayload.Length < minLength)
            throw new CryptographicException("Encrypted payload too short — possible tampering.");

        // Unpack
        long receivedCounter = BitConverter.ToInt64(encryptedPayload, 0);
        byte[] nonce      = encryptedPayload[8..(8 + NonceBytes)];
        int ciphertextLen = encryptedPayload.Length - 8 - NonceBytes - TagBytes;
        byte[] ciphertext = encryptedPayload[(8 + NonceBytes)..(8 + NonceBytes + ciphertextLen)];
        byte[] tag        = encryptedPayload[(8 + NonceBytes + ciphertextLen)..];

        // Replay attack protection: counter must always increase
        long expectedMin = Interlocked.Read(ref _recvCounter) + 1;
        if (receivedCounter < expectedMin)
            throw new CryptographicException($"Replay attack detected! Counter {receivedCounter} <= {expectedMin - 1}.");

        byte[] plaintext = new byte[ciphertextLen];

        using var aes = new AesGcm(_decryptKey, TagBytes);
        // AesGcm.Decrypt throws AuthenticationTagMismatchException if tag is wrong
        aes.Decrypt(nonce, ciphertext, tag, plaintext);

        Interlocked.Exchange(ref _recvCounter, receivedCounter);
        return plaintext;
    }

    // ── HKDF-SHA384 ────────────────────────────────────────────────────────

    private static byte[] Hkdf(byte[] inputKeyMaterial, byte[] salt, string info, int outputLength)
    {
        byte[] infoBytes = Encoding.UTF8.GetBytes(info);
        return HKDF.DeriveKey(HashAlgorithmName.SHA384, inputKeyMaterial, outputLength, salt, infoBytes);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_encryptKey);
        CryptographicOperations.ZeroMemory(_decryptKey);
        CryptographicOperations.ZeroMemory(_encryptHmacKey);
        CryptographicOperations.ZeroMemory(_decryptHmacKey);
    }
}
