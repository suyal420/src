using System.Security.Cryptography;
using System.Text;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Implements the PharmaDocShare secure tunnel handshake protocol.
///
/// Flow (after TLS is established):
///   1. Server generates 32-byte random nonce → sends TUNNEL_HELLO
///   2. Client computes HMAC-SHA256(nonce, AppSecret) → sends TUNNEL_ACK
///   3. Server verifies HMAC → sends TUNNEL_OK (success) or TUNNEL_REJECT (drop)
///   4. Only after TUNNEL_OK can the client send AUTH_LOGIN
///
/// This prevents:
///   - Port scanners / bots hitting the login endpoint
///   - Rogue or fake client apps connecting
///   - Replay attacks (nonce is unique per connection)
///   - Credential stuffing from non-PharmaDocShare tools
/// </summary>
public static class TunnelHandshake
{
    /// <summary>
    /// Application identity secret — shared between server and client builds.
    /// Never transmitted on the wire; only its HMAC output is sent.
    /// </summary>
    private const string AppIdentitySecret =
        "PharmaDocShare-2026-SecureTunnel-HMAC-Key!@#LAN-ONLY-INTERNAL";

    /// <summary>Nonce length in bytes.</summary>
    public const int NonceLength = 32;

    /// <summary>HMAC-SHA256 output length in bytes.</summary>
    public const int HmacLength = 32;

    /// <summary>
    /// Server: generates a cryptographically random nonce to send as the challenge.
    /// </summary>
    public static byte[] GenerateNonce()
    {
        byte[] nonce = new byte[NonceLength];
        RandomNumberGenerator.Fill(nonce);
        return nonce;
    }

    /// <summary>
    /// Client: computes HMAC-SHA256(nonce, AppIdentitySecret).
    /// This is the response the client sends back to the server.
    /// </summary>
    public static byte[] ComputeResponse(byte[] nonce)
    {
        ArgumentNullException.ThrowIfNull(nonce);
        if (nonce.Length != NonceLength)
            throw new ArgumentException($"Nonce must be {NonceLength} bytes.", nameof(nonce));

        byte[] key = Encoding.UTF8.GetBytes(AppIdentitySecret);
        return HMACSHA256.HashData(key, nonce);
    }

    /// <summary>
    /// Server: verifies that the client's HMAC matches the expected value.
    /// Uses constant-time comparison to prevent timing attacks.
    /// </summary>
    public static bool VerifyResponse(byte[] nonce, byte[] clientHmac)
    {
        if (nonce == null || clientHmac == null) return false;
        if (clientHmac.Length != HmacLength) return false;

        byte[] expected = ComputeResponse(nonce);

        // CryptographicOperations.FixedTimeEquals prevents timing side-channel attacks
        return CryptographicOperations.FixedTimeEquals(expected, clientHmac);
    }
}
