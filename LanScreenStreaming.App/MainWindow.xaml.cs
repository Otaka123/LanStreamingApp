using System.Windows;
using LanScreenStreaming.App.ViewModels;
using LanScreenStreaming.App.Views;
using Microsoft.Extensions.DependencyInjection;

namespace LanScreenStreaming.App;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private static MainWindow? _instance;
    private readonly MainViewModel? _mainViewModel;
    private readonly BroadcastViewModel? _broadcastViewModel;
    private readonly ReceiveViewModel? _receiveViewModel;
    private readonly SettingsViewModel? _settingsViewModel;
    private readonly LogViewModel? _logViewModel;

    // Parameterless constructor for XAML
    public MainWindow()
    {
        InitializeComponent();
        
        // This constructor is only for XAML, actual initialization happens in Initialize
    }

    // Constructor with DI parameters
    public MainWindow(MainViewModel mainViewModel, BroadcastViewModel broadcastViewModel, 
                     ReceiveViewModel receiveViewModel, SettingsViewModel settingsViewModel,
                     LogViewModel logViewModel)
    {
        InitializeComponent();
        
        _mainViewModel = mainViewModel;
        _broadcastViewModel = broadcastViewModel;
        _receiveViewModel = receiveViewModel;
        _settingsViewModel = settingsViewModel;
        _logViewModel = logViewModel;

        DataContext = _mainViewModel;
        
        System.Diagnostics.Debug.WriteLine("MainWindow: Constructor completed, showing initial view...");
        
        // Show initial view based on saved mode
        ShowBroadcastView();
        
        System.Diagnostics.Debug.WriteLine("MainWindow: Initial view shown successfully");
    }

    // Initialize method to be called from App.xaml.cs
    public static void Initialize(MainViewModel mainViewModel, BroadcastViewModel broadcastViewModel, 
                                 ReceiveViewModel receiveViewModel, SettingsViewModel settingsViewModel,
                                 LogViewModel logViewModel)
    {
        _instance = new MainWindow(mainViewModel, broadcastViewModel, receiveViewModel, 
                                   settingsViewModel, logViewModel);
    }

    public static MainWindow? Instance => _instance;

    private void ShowBroadcastView()
    {
        var view = new BroadcastView();
        view.DataContext = _broadcastViewModel;
        ContentArea.Content = view;
        
        UpdateActiveNav("Broadcast");
        StatusText.Text = _broadcastViewModel?.StatusMessage ?? "Ready";
    }

    private void ShowReceiveView()
    {
        var view = new ReceiveView();
        view.DataContext = _receiveViewModel;
        ContentArea.Content = view;
        
        UpdateActiveNav("Receive");
        StatusText.Text = _receiveViewModel?.StatusMessage ?? "Ready";
    }

    private void ShowSettingsView()
    {
        var view = new SettingsView();
        view.DataContext = _settingsViewModel;
        ContentArea.Content = view;
        
        UpdateActiveNav("Settings");
        StatusText.Text = "Settings";
    }

    private void ShowLogView()
    {
        var view = new LogView();
        view.DataContext = _logViewModel;
        ContentArea.Content = view;
        
        UpdateActiveNav("Logs");
        StatusText.Text = "Application Logs";
    }

    private void OnBroadcastModeClick(object sender, RoutedEventArgs e)
    {
        ShowBroadcastView();
    }

    private void OnReceiveModeClick(object sender, RoutedEventArgs e)
    {
        ShowReceiveView();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        ShowSettingsView();
    }

    private void OnLogsClick(object sender, RoutedEventArgs e)
    {
        ShowLogView();
    }

    /// <summary>
    /// Cancels all running operations before the window closes so the application
    /// shuts down promptly instead of freezing on background tasks.
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        _broadcastViewModel?.Shutdown();
        _receiveViewModel?.Shutdown();

        base.OnClosing(e);
    }

    private void UpdateActiveNav(string activeTab)
    {
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var accentSoft = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
        var neutral = (System.Windows.Media.Brush)FindResource("NeutralBrush");
        var transparent = System.Windows.Media.Brushes.Transparent;
        var onAccent = System.Windows.Media.Brushes.White;
        var onNeutral = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
        var cardBorder = (System.Windows.Media.Brush)FindResource("CardBorderBrush");

        // Mode switcher pills
        BroadcastModeButton.Background = activeTab == "Broadcast" ? accent : transparent;
        BroadcastModeButton.Foreground = activeTab == "Broadcast" ? onAccent : onNeutral;

        ReceiveModeButton.Background = activeTab == "Receive" ? accent : transparent;
        ReceiveModeButton.Foreground = activeTab == "Receive" ? onAccent : onNeutral;

        // Utility nav buttons
        SettingsNavButton.Background = activeTab == "Settings" ? accentSoft : neutral;
        SettingsNavButton.Foreground = activeTab == "Settings" ? accent : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        SettingsNavButton.BorderBrush = activeTab == "Settings" ? accent : cardBorder;

        LogsNavButton.Background = activeTab == "Logs" ? accentSoft : neutral;
        LogsNavButton.Foreground = activeTab == "Logs" ? accent : (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        LogsNavButton.BorderBrush = activeTab == "Logs" ? accent : cardBorder;
    }
}