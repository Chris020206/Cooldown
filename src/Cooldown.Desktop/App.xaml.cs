using System.Diagnostics;
using System.Threading;
using System.Windows;
using Cooldown.Desktop.IPC;
using Cooldown.Desktop.Services;
using Cooldown.Desktop.ViewModels;
using Cooldown.Desktop.Views;

namespace Cooldown.Desktop;

public partial class App : System.Windows.Application
{
    private const string ShowEventName = @"Local\Cooldown.Desktop.Show";
    private EventWaitHandle? _showRequested;
    private TrayIconService? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // One instance per user session: a second start just brings the first one forward.
        _showRequested = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out var isFirst);
        if (!isFirst)
        {
            _showRequested.Set();
            Shutdown();
            return;
        }

        var settings = new SettingsViewModel(new DesktopSettingsService(), new RegistryAutoStart());
        var account = new AccountViewModel(AccountServer.CreateClient(), OpenInBrowser);
        var viewModel = new MainViewModel(new BlockerConfigService(), settings, account, new DialogConfirmationService(), new NamedPipeClient(), Dispatcher);
        var window = new MainWindow(viewModel);
        MainWindow = window;

        _tray = new TrayIconService(window.ShowFromTray, window.Exit);
        viewModel.ToastRequested += (_, toast) => _tray.Show(toast.Title, toast.Message);
        viewModel.LockStatus.PropertyChanged += (_, _) => _tray.SetStatus(
            viewModel.LockStatus.IsActive ? $"Cooldown.gg: locked until {viewModel.LockStatus.EndsAt}" : "Cooldown.gg");

        ThreadPool.RegisterWaitForSingleObject(
            _showRequested, (_, _) => Dispatcher.InvokeAsync(window.ShowFromTray), null, Timeout.Infinite, executeOnlyOnce: false);

        if (!e.Args.Contains(RegistryAutoStart.MinimizedSwitch))
        {
            window.Show();
        }

        _ = InitializeAsync(viewModel);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        base.OnExit(e);
    }

    private static void OpenInBrowser(Uri url) =>
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    private static async Task InitializeAsync(MainViewModel viewModel)
    {
        try
        {
            await viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            viewModel.ErrorMessage = $"Cooldown could not start correctly: {ex.Message}";
        }
    }
}
