using System.IO;
using System.Text.Json;
using LanScreenStreaming.Core.Security;

namespace LanScreenStreaming.App.Security;

/// <summary>
/// File-backed <see cref="ITlsTrustStore"/> persisting trusted broadcaster
/// certificate fingerprints as JSON under the per-user application data folder.
/// </summary>
public sealed class FileTlsTrustStore : ITlsTrustStore
{
    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, string>? _entries;

    public FileTlsTrustStore(string filePath)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
    }

    /// <inheritdoc />
    public string? GetTrustedFingerprint(string endpointKey)
    {
        lock (_gate)
        {
            var entries = Load();
            return entries.TryGetValue(endpointKey, out var fingerprint) ? fingerprint : null;
        }
    }

    /// <inheritdoc />
    public void TrustFingerprint(string endpointKey, string fingerprint)
    {
        lock (_gate)
        {
            var entries = Load();
            entries[endpointKey] = fingerprint;
            Save(entries);
        }
    }

    private Dictionary<string, string> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }

        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                _entries = JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                    ?? new Dictionary<string, string>();
                return _entries;
            }
        }
        catch (Exception)
        {
            // Corrupt store: start fresh rather than failing every connection.
        }

        _entries = new Dictionary<string, string>();
        return _entries;
    }

    private void Save(Dictionary<string, string> entries)
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_filePath, json);
        }
        catch (Exception)
        {
            // Persistence failure only means TOFU restarts next launch; the
            // in-memory entry still protects this session.
        }
    }
}
