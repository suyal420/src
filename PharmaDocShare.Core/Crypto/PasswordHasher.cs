using System.Text.RegularExpressions;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Provides secure password hashing, verification using BCrypt, and validation for pharma security compliance.
/// </summary>
public static partial class PasswordHasher
{
    private const int WorkFactor = 12;

    /// <summary>
    /// Hashes a plain-text password using BCrypt with work factor 12.
    /// </summary>
    public static string HashPassword(string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        return BCrypt.Net.BCrypt.HashPassword(password, WorkFactor);
    }

    /// <summary>
    /// Verifies a plain-text password against a stored BCrypt hash.
    /// </summary>
    public static bool VerifyPassword(string password, string hash)
    {
        if (string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(hash))
            return false;

        try
        {
            return BCrypt.Net.BCrypt.Verify(password, hash);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Validates password complexity against pharma standard requirements.
    /// </summary>
    public static bool MeetsComplexityRequirements(
        string password,
        int minLength = 8,
        bool requireUpper = true,
        bool requireSpecial = true,
        bool requireDigit = true)
    {
        if (string.IsNullOrEmpty(password) || password.Length < minLength)
            return false;

        if (requireUpper && !password.Any(char.IsUpper))
            return false;

        if (requireDigit && !password.Any(char.IsDigit))
            return false;

        if (requireSpecial && !password.Any(ch => !char.IsLetterOrDigit(ch)))
            return false;

        return true;
    }
}

