using System.Security.Cryptography;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Generates secure random tokens, transfer IDs, and TOTP secrets.
/// </summary>
public static class TokenGenerator
{
    /// <summary>
    /// Generates a cryptographically secure 64-character hexadecimal session token.
    /// </summary>
    public static string GenerateSessionToken()
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToHexString(randomBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Generates a unique transfer ID for tracked file transmissions.
    /// </summary>
    public static string GenerateTransferId()
    {
        return Guid.NewGuid().ToString("N");
    }

    /// <summary>
    /// Generates a base32 TOTP secret for two-factor authentication setup.
    /// </summary>
    public static (string Secret, string QrUri) GenerateTotpSecret(string username, string issuer = "PharmaDocShare")
    {
        byte[] secretBytes = RandomNumberGenerator.GetBytes(20);
        string base32Secret = ToBase32String(secretBytes);
        string qrUri = $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(username)}?secret={base32Secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period=30";
        return (base32Secret, qrUri);
    }

    /// <summary>
    /// Validates a 6-digit TOTP code against a Base32 secret allowing a +/- 1 step clock drift (90-second window).
    /// </summary>
    public static bool ValidateTotpCode(string base32Secret, string code)
    {
        if (string.IsNullOrWhiteSpace(base32Secret) || string.IsNullOrWhiteSpace(code) || code.Length != 6)
            return false;

        if (!int.TryParse(code, out int inputCode))
            return false;

        byte[] secretBytes = FromBase32String(base32Secret);
        long currentStep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;

        // Check window [-1, 0, +1]
        for (long step = currentStep - 1; step <= currentStep + 1; step++)
        {
            if (ComputeTotp(secretBytes, step) == inputCode)
                return true;
        }

        return false;
    }

    private static int ComputeTotp(byte[] key, long step)
    {
        byte[] stepBytes = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(stepBytes);

        using var hmac = new HMACSHA1(key);
        byte[] hash = hmac.ComputeHash(stepBytes);

        int offset = hash[^1] & 0x0F;
        int binaryCode = ((hash[offset] & 0x7F) << 24)
                       | ((hash[offset + 1] & 0xFF) << 16)
                       | ((hash[offset + 2] & 0xFF) << 8)
                       | (hash[offset + 3] & 0xFF);

        return binaryCode % 1_000_000;
    }

    private static readonly char[] Base32Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".ToCharArray();

    private static string ToBase32String(byte[] bytes)
    {
        var result = new System.Text.StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0;
        int bitsLeft = 0;

        foreach (byte b in bytes)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                result.Append(Base32Chars[(buffer >> bitsLeft) & 31]);
            }
        }

        if (bitsLeft > 0)
        {
            buffer <<= (5 - bitsLeft);
            result.Append(Base32Chars[buffer & 31]);
        }

        return result.ToString();
    }

    private static byte[] FromBase32String(string base32)
    {
        base32 = base32.Trim().ToUpperInvariant();
        var result = new List<byte>();
        int buffer = 0;
        int bitsLeft = 0;

        foreach (char c in base32)
        {
            int val = Array.IndexOf(Base32Chars, c);
            if (val < 0) continue;

            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                result.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }

        return result.ToArray();
    }
}

