using System.Security.Cryptography.X509Certificates;
using LanScreenStreaming.Core.Security;

namespace LanScreenStreaming.Tests;

/// <summary>
/// Helpers for TLS-enabled integration tests: a throwaway self-signed certificate
/// per call so tests never share state.
/// </summary>
internal static class TestCertificates
{
    public static X509Certificate2 Create()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vmax-test-{Guid.NewGuid():N}.pfx");
        return SelfSignedCertificateProvider.LoadOrCreate(path);
    }
}
