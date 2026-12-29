using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Cooldown.Blocker.Core;
using Cooldown.Desktop.IPC;
using Cooldown.Desktop.Services;
using Cooldown.Desktop.ViewModels;
using Cooldown.Desktop.Views;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Cooldown.Desktop.Tests;

/// <summary>
/// Opens the real window against the real service. Set COOLDOWN_SCREENSHOTS to a folder to save what it looks like.
/// </summary>
public sealed class MainWindowTests
{
    [Fact]
    public void HardLock_IsConfirmed_ThenEndedByEmergencyUnlock() => Run(async app =>
    {
        app.Screenshot("1-ready");

        app.ViewModel.SelectedLockType = LockType.Hard;
        app.Confirmation.Answer = false;
        app.ViewModel.CreateLockCommand.Execute(null);
        await Task.Delay(300);
        Assert.Single(app.Confirmation.Asked);
        Assert.False(app.ViewModel.LockStatus.IsActive);

        app.Confirmation.Answer = true;
        app.ViewModel.CreateLockCommand.Execute(null);
        await app.UntilAsync(() => app.ViewModel.LockStatus.IsActive);
        Assert.False(app.ViewModel.CancelLockCommand.CanExecute(null));

        var emergency = app.ViewModel.Emergency;
        emergency.RequestCommand.Execute(null);
        await app.UntilAsync(() => emergency.IsPending);
        emergency.Reason = "My team needs me for a work call";
        Assert.False(emergency.ConfirmCommand.CanExecute(null));
        app.Screenshot("2-emergency");

        await app.UntilAsync(() => emergency.ConfirmCommand.CanExecute(null));
        emergency.ConfirmCommand.Execute(null);
        await app.UntilAsync(() => !app.ViewModel.LockStatus.IsActive);
        await app.UntilAsync(() => app.ViewModel.ActivityLog.Any(a => a.Message == "Emergency unlock used"));
        Assert.False(emergency.IsPending);
    });

    [Fact]
    public void SoftLock_UsesCustomDuration_AsksBeforeReplacing_AndLogsCancel() => Run(async app =>
    {
        app.ViewModel.UseCustomDuration = true;
        app.ViewModel.CustomDurationMinutes = 90;
        app.ViewModel.CreateLockCommand.Execute(null);
        await app.UntilAsync(() => app.ViewModel.LockStatus.IsActive && app.ViewModel.CreateLockCommand.CanExecute(null));
        Assert.Empty(app.Confirmation.Asked);
        Assert.StartsWith("1h 29m", app.ViewModel.LockStatus.Remaining.Replace("1h 30m", "1h 29m"));

        app.ViewModel.UseCustomDuration = false;
        app.ViewModel.SelectedDuration = 15;
        app.Confirmation.Answer = false;
        app.ViewModel.CreateLockCommand.Execute(null);
        await Task.Delay(300);
        Assert.Equal("Replace the active lock?", Assert.Single(app.Confirmation.Asked));
        Assert.StartsWith("1h", app.ViewModel.LockStatus.Remaining);
        app.Screenshot("3-soft");

        app.ViewModel.CancelLockCommand.Execute(null);
        await app.UntilAsync(() => app.ViewModel.ActivityLog.Any(a => a.Message == "Lock canceled"));
        Assert.False(app.ViewModel.LockStatus.IsActive);
        Assert.Contains(app.ViewModel.ActivityLog, a => a.Message.StartsWith("Soft lock started"));
    });

    [Fact]
    public void Closing_HidesToTray_UntilExit() => Run(async app =>
    {
        app.Window.Close();
        Assert.False(app.Window.IsVisible);
        app.Window.ShowFromTray();
        Assert.True(app.Window.IsVisible);

        app.ViewModel.Settings.CloseToTray = false;
        var closed = false;
        app.Window.Closed += (_, _) => closed = true;
        app.Window.Close();
        Assert.True(closed);
        await Task.CompletedTask;
    });

    [Fact]
    public void Settings_AreRemembered() => Run(async app =>
    {
        app.ViewModel.Settings.DefaultDurationMinutes = 120;
        app.ViewModel.Settings.ShowNotifications = false;
        app.ViewModel.Settings.StartWithWindows = true;

        var reloaded = new SettingsViewModel(new DesktopSettingsService(app.Directory), app.AutoStart);
        Assert.Equal(120, reloaded.DefaultDurationMinutes);
        Assert.False(reloaded.ShowNotifications);
        Assert.True(reloaded.StartWithWindows);
        await Task.CompletedTask;
    });

    [Fact]
    public void ConfirmDialog_AndTrayIcon_CanBeCreated() => Run(async app =>
    {
        using var tray = new TrayIconService(() => { }, () => { });
        tray.SetStatus(new string('x', 200));
        var dialog = new ConfirmDialog("Start a hard lock?", "The selected apps will be blocked for 2 hours. A hard lock cannot be canceled, only ended with the emergency unlock.", "Start hard lock")
        {
            Owner = app.Window
        };
        dialog.Show();
        await Task.Delay(300);
        app.Screenshot("4-confirm", dialog);
        dialog.Close();
    });

    private static void Run(Func<TestApp, Task> test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try
                {
                    var app = new TestApp();
                    try
                    {
                        await app.StartAsync();
                        await test(app);
                    }
                    finally
                    {
                        await app.StopAsync();
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The window test did not finish.");
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    private sealed class TestApp
    {
        private readonly IHost _service;

        public TestApp()
        {
            Directory = System.IO.Directory.CreateTempSubdirectory("cooldown-ui-").FullName;
            var pipeName = "cooldown-ui-" + Guid.NewGuid().ToString("N");
            _service = Cooldown.Service.Program.CreateHostBuilder(Array.Empty<string>())
                .ConfigureAppConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Service:PipeName"] = pipeName,
                    ["Service:DatabasePath"] = Path.Combine(Directory, "service.db"),
                    ["Service:EmergencyUnlockWaitSeconds"] = "3"
                }))
                .Build();
            ViewModel = new MainViewModel(
                new BlockerConfigService(Directory),
                new SettingsViewModel(new DesktopSettingsService(Directory), AutoStart),
                Confirmation,
                new NamedPipeClient(pipeName),
                Dispatcher.CurrentDispatcher);
            Window = new MainWindow(ViewModel);
        }

        public string Directory { get; }

        public FakeAutoStart AutoStart { get; } = new();

        public FakeConfirmation Confirmation { get; } = new();

        public MainViewModel ViewModel { get; }

        public MainWindow Window { get; }

        public async Task StartAsync()
        {
            // Harmless names, so the tests never close a real program on a developer's computer.
            await new BlockerConfigService(Directory).SaveAsync(new BlockerConfig
            {
                Apps = { new("cooldown-test-game"), new("cooldown-test-launcher"), new("cooldown-test-chat", false) }
            });
            await _service.StartAsync();
            Window.Show();
            await ViewModel.InitializeAsync();
            await UntilAsync(() => ViewModel.IsServiceConnected && ViewModel.ServiceStatus == "Service connected");
        }

        public async Task StopAsync()
        {
            Window.Exit();
            await ViewModel.DisposeAsync();
            await _service.StopAsync();
            await ((IAsyncDisposable)_service).DisposeAsync();
        }

        public async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, $"Condition was not met in time. Status: {ViewModel.StatusMessage} Error: {ViewModel.ErrorMessage}");
                await Task.Delay(50);
            }
        }

        public void Screenshot(string name, Window? window = null)
        {
            var folder = Environment.GetEnvironmentVariable("COOLDOWN_SCREENSHOTS");
            if (string.IsNullOrEmpty(folder))
            {
                return;
            }

            window ??= Window;
            window.UpdateLayout();
            var content = (FrameworkElement)window.Content;
            var width = content.ActualWidth + content.Margin.Left + content.Margin.Right;
            var height = content.ActualHeight + content.Margin.Top + content.Margin.Bottom;
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
                context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
            }

            var bitmap = new RenderTargetBitmap((int)(width * 1.5), (int)(height * 1.5), 144, 144, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            System.IO.Directory.CreateDirectory(folder);
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(file);
        }
    }

    private sealed class FakeAutoStart : IAutoStart
    {
        public bool IsEnabled { get; set; }
    }

    private sealed class FakeConfirmation : IConfirmationService
    {
        public bool Answer { get; set; } = true;

        public List<string> Asked { get; } = new();

        public bool Confirm(string title, string message, string confirmText)
        {
            Asked.Add(title);
            return Answer;
        }
    }
}
