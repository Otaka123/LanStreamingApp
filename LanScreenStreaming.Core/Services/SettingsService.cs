using System.Text.Json;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Media;
using LanScreenStreaming.Core.Models;

namespace LanScreenStreaming.Core.Services;

/// <summary>
/// Service for persisting and loading application settings.
/// Implements Requirement 22
/// </summary>
public class SettingsService
{
    private readonly ILogger<SettingsService> _logger;
    private readonly string _settingsFilePath;
    private AppSettings? _cachedSettings;

    public SettingsService(ILogger<SettingsService> logger)
    {
        _logger = logger;

        // Store settings in LocalApplicationData
        var appDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LanScreenStreaming"
        );

        Directory.CreateDirectory(appDataFolder);
        _settingsFilePath = Path.Combine(appDataFolder, "settings.json");

        _logger.LogInformation("SettingsService initialized. Settings path: {Path}", _settingsFilePath);
    }

    /// <summary>
    /// Loads settings from disk. If the file doesn't exist or is invalid, returns default settings.
    /// </summary>
    public async Task<AppSettings> LoadSettingsAsync()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                _logger.LogInformation("Settings file not found, creating default settings");
                return CreateDefaultSettings();
            }

            var json = await File.ReadAllTextAsync(_settingsFilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json);

            if (settings == null)
            {
                _logger.LogWarning("Failed to deserialize settings, using defaults");
                return CreateDefaultSettings();
            }

            _cachedSettings = settings;
            _logger.LogInformation("Settings loaded successfully");
            return settings;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading settings, using defaults");
            return CreateDefaultSettings();
        }
    }

    /// <summary>
    /// Saves settings to disk.
    /// </summary>
    public async Task SaveSettingsAsync(AppSettings settings)
    {
        try
        {
            var options = new JsonSerializerOptions
            {
                WriteIndented = true
            };

            var json = JsonSerializer.Serialize(settings, options);
            await File.WriteAllTextAsync(_settingsFilePath, json);

            _cachedSettings = settings;
            _logger.LogInformation("Settings saved successfully");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error saving settings");
            throw;
        }
    }

    /// <summary>
    /// Resets settings to factory defaults.
    /// </summary>
    public async Task ResetToDefaultsAsync()
    {
        _logger.LogInformation("Resetting settings to defaults");
        var defaults = CreateDefaultSettings();
        await SaveSettingsAsync(defaults);
    }

    /// <summary>
    /// Gets the currently cached settings without loading from disk.
    /// </summary>
    public AppSettings? GetCachedSettings() => _cachedSettings;

    /// <summary>
    /// Creates default application settings.
    /// </summary>
    private AppSettings CreateDefaultSettings()
    {
        return new AppSettings
        {
            LastMode = ApplicationMode.Broadcast,
            Window = new WindowSettings
            {
                Width = 1280,
                Height = 720,
                Maximized = false,
                Left = 100,
                Top = 100
            },
            Broadcast = new BroadcastSettings
            {
                Port = 9876,
                NetworkInterfaceId = string.Empty,
                MonitorDeviceName = string.Empty,
                Pin = string.Empty,
                RequirePin = false,
                Encoding = new EncodingSettings
                {
                    Bitrate = StreamingQualityProfile.Balanced.BitrateBps,
                    Framerate = StreamingQualityProfile.Balanced.Framerate,
                    Width = StreamingQualityProfile.Balanced.Width,
                    Height = StreamingQualityProfile.Balanced.Height,
                    UseHardwareEncoding = true
                },
                Transport = TransportMode.Rtp,
                MaxClients = 5,
                QualityPreset = StreamingQualityPreset.Balanced
            },
            Receive = new ReceiveSettings
            {
                LastBroadcasterIp = string.Empty,
                LastBroadcasterPort = 9876,
                AutoReconnect = true,
                UseHardwareDecoding = true
            },
            Logging = new LogSettings
            {
                MinimumLevel = Models.LogLevel.Information,
                EnableFileLogging = true,
                RetainedFileDays = 7
            }
        };
    }
}
