using System.ComponentModel;
using System.Windows;
using Cooldown.Desktop.ViewModels;

namespace Cooldown.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private AccountWindow? _accountWindow;
    private bool _exiting;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.Account.ShowRequested += (_, _) => ShowAccount();
    }

    private void ShowAccount()
    {
        if (_accountWindow == null)
        {
            _accountWindow = new AccountWindow(_viewModel.Account) { Owner = this };
            _accountWindow.Closed += (_, _) => _accountWindow = null;
            _accountWindow.Show();
        }

        _accountWindow.Activate();
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    public void Exit()
    {
        _exiting = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_exiting && _viewModel.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
        }
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        await _viewModel.DisposeAsync();
    }
}
