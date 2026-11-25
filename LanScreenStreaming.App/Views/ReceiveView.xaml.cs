using System.Windows;
using LanScreenStreaming.App.ViewModels;

namespace LanScreenStreaming.App.Views;

public partial class ReceiveView
{
    private ReceiveViewModel? _viewModel;

    public ReceiveView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is ReceiveViewModel viewModel)
        {
            _viewModel = viewModel;
            _viewModel.PropertyChanged += (s, args) =>
            {
                if (args.PropertyName == nameof(ReceiveViewModel.IsFullscreen))
                {
                    UpdateFullscreen();
                }
            };
        }
    }

    private void UpdateFullscreen()
    {
        if (_viewModel == null) return;

        var window = Window.GetWindow(this);
        if (window == null) return;

        if (_viewModel.IsFullscreen)
        {
            window.WindowState = WindowState.Maximized;
            window.WindowStyle = WindowStyle.None;
        }
        else
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = WindowStyle.SingleBorderWindow;
        }
    }

    private void OnPinPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ReceiveViewModel viewModel && sender is System.Windows.Controls.PasswordBox passwordBox)
        {
            viewModel.Pin = passwordBox.Password;
        }
    }
}
