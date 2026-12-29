using System.ComponentModel;
using System.Windows;
using Cooldown.Desktop.ViewModels;

namespace Cooldown.Desktop.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private AccountWindow? _accountWindow;
    private WelcomeWindow? _welcomeWindow;
    private bool _exiting;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.Account.ShowRequested += (_, _) => ShowAccount();
        Activated += (_, _) => _ = viewModel.RefreshStatsAsync();
        // After a start in the tray, the introduction waits until the window is opened.
        IsVisibleChanged += (_, _) => Dispatcher.InvokeAsync(ShowWelcomeOnce);
    }

    private void ShowWelcomeOnce()
    {
        if (!IsVisible || _welcomeWindow != null || _viewModel.Settings.HasSeenWelcome)
        {
            return;
        }

        _welcomeWindow = new WelcomeWindow(_viewModel) { Owner = this };
        _welcomeWindow.Closed += (_, _) => _viewModel.Settings.HasSeenWelcome = true;
        _welcomeWindow.Show();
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
