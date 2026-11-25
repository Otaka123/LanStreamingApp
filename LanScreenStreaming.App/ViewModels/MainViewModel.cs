using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using LanScreenStreaming.Core.Models;
using LanScreenStreaming.Core.Services;

namespace LanScreenStreaming.App.ViewModels;

/// <summary>
/// Main ViewModel for mode switching between Broadcast and Receive.
/// Implements Requirements 1.2-1.5
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly BroadcastViewModel _broadcastViewModel;
    private readonly ReceiveViewModel _receiveViewModel;
    private readonly SettingsService _settingsService;
    private readonly ILogger<MainViewModel> _logger;

    [ObservableProperty]
    private ApplicationMode _currentMode = ApplicationMode.Broadcast;

    [ObservableProperty]
    private object? _currentView;

    [ObservableProperty]
    private string _version = "1.0.0";

    public MainViewModel(
        BroadcastViewModel broadcastViewModel,
        ReceiveViewModel receiveViewModel,
        SettingsService settingsService,
        ILogger<MainViewModel> logger)
    {
        _broadcastViewModel = broadcastViewModel ?? throw new ArgumentNullException(nameof(broadcastViewModel));
        _receiveViewModel = receiveViewModel ?? throw new ArgumentNullException(nameof(receiveViewModel));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Initialize
        _ = InitializeAsync();
    }

    /// <summary>
    /// Initializes the view model with saved mode.
    /// </summary>
    private async Task InitializeAsync()
    {
        try
        {
            var settings = await _settingsService.LoadSettingsAsync();
            CurrentMode = settings.LastMode;
            UpdateCurrentView();

            _logger.LogInformation("MainViewModel initialized with mode: {Mode}", CurrentMode);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize MainViewModel");
        }
    }

    /// <summary>
    /// Updates the current view based on the selected mode.
    /// </summary>
    partial void OnCurrentModeChanged(ApplicationMode value)
    {
        UpdateCurrentView();
        _ = SaveModeAsync(value);
    }

    /// <summary>
    /// Updates the current view.
    /// </summary>
    private void UpdateCurrentView()
    {
        CurrentView = CurrentMode switch
        {
            ApplicationMode.Broadcast => _broadcastViewModel,
            ApplicationMode.Receive => _receiveViewModel,
            _ => _broadcastViewModel
        };

        _logger.LogInformation("Switched to {Mode} mode", CurrentMode);
    }

    /// <summary>
    /// Saves the current mode to settings.
    /// </summary>
    private async Task SaveModeAsync(ApplicationMode mode)
    {
        try
        {
            var settings = await _settingsService.LoadSettingsAsync();
            settings.LastMode = mode;
            await _settingsService.SaveSettingsAsync(settings);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save mode");
        }
    }

    /// <summary>
    /// Switches to Broadcast mode.
    /// </summary>
    [RelayCommand]
    private void SwitchToBroadcast()
    {
        // Stop any active receive connection
        if (_receiveViewModel.IsConnected)
        {
            _ = _receiveViewModel.DisconnectCommand.ExecuteAsync(null);
        }

        CurrentMode = ApplicationMode.Broadcast;
    }

    /// <summary>
    /// Switches to Receive mode.
    /// </summary>
    [RelayCommand]
    private void SwitchToReceive()
    {
        // Stop any active broadcast
        if (_broadcastViewModel.IsBroadcasting)
        {
            _ = _broadcastViewModel.StopBroadcastCommand.ExecuteAsync(null);
        }

        CurrentMode = ApplicationMode.Receive;
    }
}
