using System.IO;
using System.Reflection;
using Cooldown.Desktop.Services;

namespace Cooldown.Desktop.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly DesktopSettingsService _service;
    private readonly IAutoStart _autoStart;
    private DesktopSettings _settings;
    private string? _error;

    public SettingsViewModel(DesktopSettingsService service, IAutoStart autoStart)
    {
        _service = service;
        _autoStart = autoStart;
        _settings = service.Load();
    }

    public IReadOnlyList<int> DurationChoices { get; } = new[] { 5, 15, 30, 60, 120, 240 };

    public string Version { get; } = "Version " + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "unknown");

    public bool StartWithWindows
    {
        get => _autoStart.IsEnabled;
        set => Try(() => _autoStart.IsEnabled = value, nameof(StartWithWindows));
    }

    public bool CloseToTray
    {
        get => _settings.CloseToTray;
        set => Save(_settings with { CloseToTray = value }, nameof(CloseToTray));
    }

    public bool ShowNotifications
    {
        get => _settings.ShowNotifications;
        set => Save(_settings with { ShowNotifications = value }, nameof(ShowNotifications));
    }

    public int DefaultDurationMinutes
    {
        get => _settings.DefaultDurationMinutes;
        set => Save(_settings with { DefaultDurationMinutes = value }, nameof(DefaultDurationMinutes));
    }

    public bool HasSeenWelcome
    {
        get => _settings.HasSeenWelcome;
        set => Save(_settings with { HasSeenWelcome = value }, nameof(HasSeenWelcome));
    }

    public string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    private void Save(DesktopSettings settings, string property) => Try(() =>
    {
        _service.Save(settings);
        _settings = settings;
    }, property);

    private void Try(Action action, string property)
    {
        try
        {
            action();
            Error = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Error = $"The setting could not be saved: {ex.Message}";
        }

        OnPropertyChanged(property);
    }
}
