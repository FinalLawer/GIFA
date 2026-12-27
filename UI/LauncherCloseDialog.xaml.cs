using System.Windows;
using Gifa.Core;

namespace Gifa.UI;

public partial class LauncherCloseDialog : Window
{
    internal LauncherCloseDialog(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Loaded += (_, _) => CancelButton.Focus();
    }

    internal LauncherCloseAction Choice { get; private set; }
    internal bool Remember => RememberChoice.IsChecked == true;

    private void ExitClicked(object sender, RoutedEventArgs args) => Choose(LauncherCloseAction.Exit);
    private void HideClicked(object sender, RoutedEventArgs args) => Choose(LauncherCloseAction.HideToTray);

    private void Choose(LauncherCloseAction action)
    {
        Choice = action;
        DialogResult = true;
    }
}
