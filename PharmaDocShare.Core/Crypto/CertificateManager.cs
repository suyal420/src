using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PharmaDocShare.Core.Crypto;

/// <summary>
/// Manages TLS X.509 certificate creation and loading for secure transport over LAN and Radmin VPN.
/// </summary>
public static class CertificateManager
{
    /// <summary>
    /// Generates a self-signed X.509 certificate for TLS server authentication with RSA 2048.
    /// Includes Subject Alternative Names for localhost, LAN IPs, and wildcards.
    /// </summary>
    public static X509Certificate2 GenerateSelfSignedCertificate(string subjectName = "CN=PharmaDocShare Server", int validDays = 3650)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            new X500DistinguishedName(subjectName),
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        // Basic constraints: Not a CA
        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, false));

        // Key usage: Digital Signature & Key Encipherment
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
                false));

        // Enhanced Key Usage: Server Authentication
        request.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                [new Oid("1.3.6.1.5.5.7.3.1")], // Server Auth
                false));

        // Subject Alternative Name: localhost, 127.0.0.1, 0.0.0.0, and machine host
        var sanBuilder = new SubjectAlternativeNameBuilder();
        sanBuilder.AddDnsName("localhost");
        sanBuilder.AddDnsName(Dns.GetHostName());
        sanBuilder.AddIpAddress(IPAddress.Loopback);
        sanBuilder.AddIpAddress(IPAddress.IPv6Loopback);
        sanBuilder.AddIpAddress(IPAddress.Any);

        // Attempt to add local network IP addresses
        try
        {
            var hostAddresses = Dns.GetHostAddresses(Dns.GetHostName());
            foreach (var addr in hostAddresses)
            {
                sanBuilder.AddIpAddress(addr);
            }
        }
        catch { /* Ignore DNS lookup failures */ }

        request.CertificateExtensions.Add(sanBuilder.Build());

        var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
        var notAfter = DateTimeOffset.UtcNow.AddDays(validDays);

        var cert = request.CreateSelfSigned(notBefore, notAfter);
        return cert;
    }

    /// <summary>
    /// Exports and saves a certificate as a password-protected PKCS#12 (.pfx) file.
    /// </summary>
    public static void SaveCertificate(X509Certificate2 cert, string path, string password = "")
    {
        ArgumentNullException.ThrowIfNull(cert);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        byte[] pfxBytes = cert.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(path, pfxBytes);
    }

    /// <summary>
    /// Loads an X.509 certificate from a .pfx file.
    /// </summary>
    public static X509Certificate2 LoadCertificate(string path, string password = "")
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Certificate file not found.", path);

        return new X509Certificate2(path, password, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.PersistKeySet);
    }

    /// <summary>
    /// Loads the certificate if the specified file exists; otherwise generates and saves a new one.
    /// </summary>
    public static X509Certificate2 GetOrCreateCertificate(string certPath, string password = "")
    {
        if (File.Exists(certPath))
        {
            try
            {
                return LoadCertificate(certPath, password);
            }
            catch
            {
                // If corrupted or invalid password, recreate
            }
        }

        var cert = GenerateSelfSignedCertificate();
        SaveCertificate(cert, certPath, password);
        return cert;
    }
}

