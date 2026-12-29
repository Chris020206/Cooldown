using System.Windows;
using Cooldown.Desktop.ViewModels;

namespace Cooldown.Desktop.Views;

/// <summary>
/// Explains the app once, the first time the main window is shown.
/// </summary>
public partial class WelcomeWindow : Window
{
    public WelcomeWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void OnGetStarted(object sender, RoutedEventArgs e) => Close();
}
