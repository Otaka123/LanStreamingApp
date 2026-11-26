using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace LanScreenStreaming.Core.Security;

/// <summary>
/// Creates and persists the self-signed TLS certificate used by the broadcaster.
/// The certificate is generated once and stored as a PFX so its fingerprint stays
/// stable across restarts — required for viewer-side Trust-On-First-Use to work
/// (audit D2).
/// </summary>
public static class SelfSignedCertificateProvider
{
    /// <summary>
    /// Loads the certificate from <paramref name="pfxPath"/>, generating and
    /// persisting a new self-signed RSA-2048 certificate when the file is missing
    /// or unreadable.
    /// </summary>
    public static X509Certificate2 LoadOrCreate(string pfxPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pfxPath);

        try
        {
            if (File.Exists(pfxPath))
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, "");
                if (existing.HasPrivateKey)
                {
                    return existing;
                }
            }
        }
        catch (CryptographicException)
        {
            // Corrupt or foreign PFX: fall through and regenerate.
        }

        var directory = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=VMax LAN Streaming", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // serverAuth

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));

        var pfx = cert.Export(X509ContentType.Pkcs12);
        File.WriteAllBytes(pfxPath, pfx);

        return X509CertificateLoader.LoadPkcs12FromFile(pfxPath, "");
    }

    /// <summary>
    /// Computes the TOFU fingerprint (SHA-256 of the DER encoding, hex) used to
    /// identify a server certificate.
    /// </summary>
    public static string Fingerprint(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexString(SHA256.HashData(certificate.RawData));
    }
}
