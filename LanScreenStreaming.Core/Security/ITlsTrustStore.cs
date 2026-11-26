namespace LanScreenStreaming.Core.Security;

/// <summary>
/// Trust-On-First-Use store for TLS server certificates. The viewer remembers the
/// SHA-256 fingerprint of each broadcaster's certificate the first time it
/// connects and rejects the connection if the fingerprint ever changes, which
/// detects man-in-the-middle attacks on the LAN without requiring a CA (audit D2).
/// </summary>
public interface ITlsTrustStore
{
    /// <summary>
    /// Returns the trusted fingerprint for an endpoint key (e.g. "host:port"),
    /// or null when the endpoint has never been seen.
    /// </summary>
    string? GetTrustedFingerprint(string endpointKey);

    /// <summary>
    /// Records a fingerprint as trusted for an endpoint key.
    /// </summary>
    void TrustFingerprint(string endpointKey, string fingerprint);
}
