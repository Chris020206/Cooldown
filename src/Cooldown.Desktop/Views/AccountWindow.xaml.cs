using System.Windows;
using Cooldown.Desktop.ViewModels;

namespace Cooldown.Desktop.Views;

public partial class AccountWindow : Window
{
    private readonly AccountViewModel _viewModel;

    public AccountWindow(AccountViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        PasswordInput.Password = viewModel.Password;
        viewModel.PasswordCleared += OnPasswordCleared;
        Closed += (_, _) => viewModel.PasswordCleared -= OnPasswordCleared;
        Loaded += (_, _) => EmailBox.Focus();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e) => _viewModel.Password = PasswordInput.Password;

    private void OnPasswordCleared(object? sender, EventArgs e) => PasswordInput.Clear();
}
