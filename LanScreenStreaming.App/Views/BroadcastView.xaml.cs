using System.Windows;
using System.Windows.Controls;
using LanScreenStreaming.App.ViewModels;

namespace LanScreenStreaming.App.Views;

public partial class BroadcastView
{
    public BroadcastView()
    {
        InitializeComponent();
    }

    /// <summary>
    /// Opens the time-out duration menu on a left click (a ContextMenu normally
    /// only opens on right click).
    /// </summary>
    private void TimeoutButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }
}
