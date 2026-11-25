using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Models;
using LanScreenStreaming.Core.Services;
using LogLevel = LanScreenStreaming.Core.Models.LogLevel;

namespace LanScreenStreaming.App.ViewModels;

/// <summary>
/// ViewModel for application settings management.
/// Implements Requirements 22.1-22.5
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsService _settingsService;
    private readonly ILogger<SettingsViewModel> _logger;

    [ObservableProperty]
    private ApplicationMode _lastMode = ApplicationMode.Broadcast;

    [ObservableProperty]
    private int _port = 9876;

    [ObservableProperty]
    private string _pin = string.Empty;

    [ObservableProperty]
    private bool _requirePin = false;

    [ObservableProperty]
    private int _bitrate = 5000; // Mbps

    [ObservableProperty]
    private int _framerate = 30;

    [ObservableProperty]
    private int _width = 1920;

    [ObservableProperty]
    private int _height = 1080;

    [ObservableProperty]
    private bool _useHardwareEncoding = true;

    [ObservableProperty]
    private bool _useHardwareDecoding = true;

    [ObservableProperty]
    private bool _autoReconnect = true;

    [ObservableProperty]
    private string _selectedLogLevel = "Information";

    [ObservableProperty]
    private bool _enableFileLogging = true;

    [ObservableProperty]
    private int _retainedFileDays = 7;

    [ObservableProperty]
    private int _broadcastPort = 9876;

    [ObservableProperty]
    private int _broadcastBitrate = 5000;

    [ObservableProperty]
    private int _broadcastFramerate = 30;

    [ObservableProperty]
    private int _reconnectDelay = 5;

    [ObservableProperty]
    private bool _rememberWindowSize = true;

    [ObservableProperty]
    private bool _rememberWindowPosition = true;

    [ObservableProperty]
    private int _maxLogSize = 100;

    public ObservableCollection<string> LogLevels { get; } = new ObservableCollection<string>
    {
        "Debug",
        "Information",
        "Warning",
        "Error",
        "Fatal"
    };

    [ObservableProperty]
    private string _statusMessage = "Settings loaded";

    public SettingsViewModel(SettingsService settingsService, ILogger<SettingsViewModel> logger)
    {
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Initialize
        _ = InitializeAsync();
    }

    /// <summary>
    /// Initializes the view model with current settings.
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            var settings = await _settingsService.LoadSettingsAsync();

            LastMode = settings.LastMode;

            if (settings.Broadcast != null)
            {
                Port = settings.Broadcast.Port;
                Pin = settings.Broadcast.Pin ?? string.Empty;
                RequirePin = settings.Broadcast.RequirePin;

                if (settings.Broadcast.Encoding != null)
                {
                    Bitrate = (int)(settings.Broadcast.Encoding.Bitrate / 1_000_000);
                    Framerate = settings.Broadcast.Encoding.Framerate;
                    Width = settings.Broadcast.Encoding.Width ?? 1920;
                    Height = settings.Broadcast.Encoding.Height ?? 1080;
                    UseHardwareEncoding = settings.Broadcast.Encoding.UseHardwareEncoding;
                }
            }

            if (settings.Receive != null)
            {
                UseHardwareDecoding = settings.Receive.UseHardwareDecoding;
                AutoReconnect = settings.Receive.AutoReconnect;
            }

            if (settings.Logging != null)
            {
                SelectedLogLevel = settings.Logging.MinimumLevel.ToString();
                EnableFileLogging = settings.Logging.EnableFileLogging;
                RetainedFileDays = settings.Logging.RetainedFileDays;
            }

            _logger.LogInformation("SettingsViewModel initialized");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize SettingsViewModel");
            StatusMessage = "Failed to load settings";
        }
    }

    /// <summary>
    /// Saves the current settings.
    /// </summary>
    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        try
        {
            StatusMessage = "Saving settings...";

            var settings = await _settingsService.LoadSettingsAsync();

            settings.LastMode = LastMode;

            if (settings.Broadcast != null)
            {
                settings.Broadcast.Port = Port;
                settings.Broadcast.Pin = Pin;
                settings.Broadcast.RequirePin = RequirePin;

                if (settings.Broadcast.Encoding != null)
                {
                    settings.Broadcast.Encoding.Bitrate = Bitrate * 1_000_000;
                    settings.Broadcast.Encoding.Framerate = Framerate;
                    settings.Broadcast.Encoding.Width = Width;
                    settings.Broadcast.Encoding.Height = Height;
                    settings.Broadcast.Encoding.UseHardwareEncoding = UseHardwareEncoding;
                }
            }

            if (settings.Receive != null)
            {
                settings.Receive.UseHardwareDecoding = UseHardwareDecoding;
                settings.Receive.AutoReconnect = AutoReconnect;
            }

            if (settings.Logging != null)
            {
                if (Enum.TryParse<LogLevel>(SelectedLogLevel, out var logLevel))
                {
                    settings.Logging.MinimumLevel = logLevel;
                }
                settings.Logging.EnableFileLogging = EnableFileLogging;
                settings.Logging.RetainedFileDays = RetainedFileDays;
            }

            await _settingsService.SaveSettingsAsync(settings);

            StatusMessage = "Settings saved successfully";
            _logger.LogInformation("Settings saved");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save settings");
            StatusMessage = $"Failed to save settings: {ex.Message}";
        }
    }

    /// <summary>
    /// Resets settings to factory defaults.
    /// </summary>
    [RelayCommand]
    private async Task ResetToDefaultsAsync()
    {
        try
        {
            StatusMessage = "Resetting to defaults...";

            await _settingsService.ResetToDefaultsAsync();

            // Reload settings
            await InitializeAsync();

            StatusMessage = "Settings reset to defaults";
            _logger.LogInformation("Settings reset to defaults");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reset settings");
            StatusMessage = $"Failed to reset settings: {ex.Message}";
        }
    }
}
