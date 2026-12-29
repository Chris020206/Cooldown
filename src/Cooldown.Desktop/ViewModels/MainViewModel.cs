using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using Cooldown.Blocker.Core;
using Cooldown.Desktop.Commands;
using Cooldown.Desktop.IPC;
using Cooldown.Desktop.Services;

namespace Cooldown.Desktop.ViewModels;

public class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int ActivityLogLimit = 50;
    private const int MaxDurationMinutes = 7 * 24 * 60;
    private readonly BlockerConfigService _configService;
    private readonly IConfirmationService _confirmation;
    private readonly INamedPipeClient _ipcClient;
    private readonly ILockIpcClient _lockIpcClient;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _saveLock = new(1, 1);
    private BlockerConfig? _config;
    private LockState? _activeLock;
    private int _selectedDuration;
    private int _customDurationMinutes = 45;
    private bool _useCustomDuration;
    private LockType _selectedLockType = LockType.Soft;
    private string _newAppName = string.Empty;
    private string _statusMessage = "Loading...";
    private string _serviceStatus = "Service not connected";
    private string? _errorMessage;
    private bool _isServiceConnected;
    private DateTimeOffset _lastToast;
    private DateTimeOffset _lastStats;

    public event EventHandler<ToastNotificationEventArgs>? ToastRequested;

    public MainViewModel(BlockerConfigService configService, SettingsViewModel settings, AccountViewModel account, IConfirmationService confirmation, INamedPipeClient ipcClient, Dispatcher dispatcher)
    {
        _configService = configService;
        _confirmation = confirmation;
        Settings = settings;
        Account = account;
        _ipcClient = ipcClient;
        _lockIpcClient = new LockIpcClient(_ipcClient);
        _dispatcher = dispatcher;
        PresetDurations = new ObservableCollection<int>(new[] { 5, 15, 30, 60, 120, 240 });
        _selectedDuration = PresetDurations.Contains(settings.DefaultDurationMinutes) ? settings.DefaultDurationMinutes : PresetDurations.First();

        LockStatus = new LockStatusViewModel();
        Emergency = new EmergencyUnlockViewModel(_lockIpcClient);
        BlockedApps = new ObservableCollection<BlockedAppViewModel>();
        ActivityLog = new ObservableCollection<ProcessEventViewModel>();

        _timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (_, _) =>
        {
            UpdateRemainingTime();
            Emergency.Tick();
            if (DateTimeOffset.Now - _lastStats > TimeSpan.FromMinutes(1))
            {
                _ = RefreshStatsAsync();
            }
        };

        CreateLockCommand = new AsyncRelayCommand(_ => CreateLockAsync(), _ => IsServiceConnected);
        CancelLockCommand = new AsyncRelayCommand(_ => CancelLockAsync(), _ => LockStatus.CanCancel);
        AddBlockedAppCommand = new AsyncRelayCommand(_ => AddBlockedAppAsync());
        RemoveBlockedAppCommand = new AsyncRelayCommand(app => RemoveBlockedAppAsync(app as BlockedAppViewModel));

        LockStatus.PropertyChanged += (_, _) => CancelLockCommand.RaiseCanExecuteChanged();
    }

    public ObservableCollection<int> PresetDurations { get; }

    public IEnumerable<LockType> LockTypes { get; } = Enum.GetValues<LockType>();

    public LockStatusViewModel LockStatus { get; }

    public ObservableCollection<BlockedAppViewModel> BlockedApps { get; }

    public ObservableCollection<ProcessEventViewModel> ActivityLog { get; }

    public AsyncRelayCommand CreateLockCommand { get; }

    public AsyncRelayCommand CancelLockCommand { get; }

    public AsyncRelayCommand AddBlockedAppCommand { get; }

    public AsyncRelayCommand RemoveBlockedAppCommand { get; }

    public SettingsViewModel Settings { get; }

    public EmergencyUnlockViewModel Emergency { get; }

    public AccountViewModel Account { get; }

    public StatsViewModel Stats { get; } = new();

    /// <summary>
    /// True while the custom field decides the duration; the presets are then disabled.
    /// </summary>
    public bool UseCustomDuration
    {
        get => _useCustomDuration;
        set => SetProperty(ref _useCustomDuration, value);
    }

    public int SelectedDuration
    {
        get => _selectedDuration;
        set => SetProperty(ref _selectedDuration, value);
    }

    public int CustomDurationMinutes
    {
        get => _customDurationMinutes;
        set => SetProperty(ref _customDurationMinutes, value);
    }

    public LockType SelectedLockType
    {
        get => _selectedLockType;
        set => SetProperty(ref _selectedLockType, value);
    }

    public string NewAppName
    {
        get => _newAppName;
        set => SetProperty(ref _newAppName, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    public string ServiceStatus
    {
        get => _serviceStatus;
        set => SetProperty(ref _serviceStatus, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public bool IsServiceConnected
    {
        get => _isServiceConnected;
        private set
        {
            if (_isServiceConnected != value)
            {
                _isServiceConnected = value;
                OnPropertyChanged();
                CreateLockCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public async Task InitializeAsync()
    {
        StatusMessage = "Loading configuration";
        _config = await _configService.LoadAsync();
        PopulateBlockedApps(_config);

        _ipcClient.ConnectionChanged += OnConnectionChanged;
        _ipcClient.LockStateChanged += OnServiceLockStateChanged;
        _ipcClient.AppBlocked += OnAppBlocked;
        StatusMessage = "Connecting to the Cooldown service";
        ServiceStatus = "Service not connected";
        _ipcClient.Start();
        Account.Start();
    }

    private void OnConnectionChanged(bool connected)
    {
        _ = _dispatcher.InvokeAsync(async () =>
        {
            IsServiceConnected = connected;
            if (!connected)
            {
                // The lock, if any, is owned by the service and still applies; only this view is out of touch.
                LockStatus.CanCancel = false;
                StatusMessage = "Reconnecting to the Cooldown service";
                ServiceStatus = "Service not connected";
                return;
            }

            StatusMessage = "Ready";
            ErrorMessage = null;
            await RefreshLockStateAsync();
            await RefreshStatsAsync();
            ServiceStatus = "Service connected";
        });
    }

    private void PopulateBlockedApps(BlockerConfig config)
    {
        BlockedApps.Clear();
        foreach (var app in config.Apps.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase))
        {
            var vm = new BlockedAppViewModel(app.Name, app.Enabled);
            vm.PropertyChanged += OnBlockedAppPropertyChanged;
            BlockedApps.Add(vm);
        }
    }

    private async Task CreateLockAsync()
    {
        ErrorMessage = null;

        if (!Account.CanStartLocks)
        {
            ErrorMessage = Account.IsSignedIn
                ? "Your trial or subscription has ended, or Cooldown has been offline for too long."
                : "Sign in or create an account to start a lock.";
            Account.Show();
            return;
        }

        var minutes = UseCustomDuration ? CustomDurationMinutes : SelectedDuration;
        if (minutes is < 1 or > MaxDurationMinutes)
        {
            ErrorMessage = $"Choose a duration between 1 and {MaxDurationMinutes} minutes.";
            return;
        }

        if (!BlockedApps.Any(a => a.Enabled))
        {
            ErrorMessage = "Select at least one app to block.";
            return;
        }

        if (!ConfirmLock(minutes))
        {
            return;
        }

        var response = await _lockIpcClient.CreateLockAsync(new LockCreateRequest
        {
            Type = SelectedLockType.ToString(),
            DurationSeconds = minutes * 60,
            BlockedApps = GetEnabledApps()
        });

        if (response.Success && response.Result != null)
        {
            StatusMessage = $"{SelectedLockType} lock active";
            ErrorMessage = null;
            await RefreshLockStateAsync();
        }
        else
        {
            var err = response.Error;
            ErrorMessage = err?.Message ?? "The lock could not be created.";
            StatusMessage = "Failed to create lock";
        }
    }

    /// <summary>
    /// Asks before anything the user cannot easily undo: replacing an active lock or starting a hard one.
    /// </summary>
    private bool ConfirmLock(int minutes)
    {
        var isHard = SelectedLockType == LockType.Hard;
        var duration = FormatDuration(TimeSpan.FromMinutes(minutes));
        if (_activeLock != null)
        {
            return _confirmation.Confirm(
                "Replace the active lock?",
                $"A {_activeLock.Type.ToString().ToLowerInvariant()} lock is active until {FormatTime(_activeLock.EndTime)}. " +
                $"The new {SelectedLockType.ToString().ToLowerInvariant()} lock will last {duration} from now." +
                (isHard ? " It cannot be canceled." : string.Empty),
                "Replace lock");
        }

        return !isHard || _confirmation.Confirm(
            "Start a hard lock?",
            $"The selected apps will be blocked for {duration}. A hard lock cannot be canceled, only ended with the emergency unlock.",
            "Start hard lock");
    }

    private async Task CancelLockAsync()
    {
        var response = await _lockIpcClient.CancelLockAsync(new LockCancelRequest());
        if (response.Success && response.Result != null && response.Result.Canceled)
        {
            StatusMessage = "Lock canceled";
            ErrorMessage = null;
            await RefreshLockStateAsync();
        }
        else
        {
            var err = response.Error;
            ErrorMessage = err?.Message ?? "There is no lock to cancel.";
            StatusMessage = "Unable to cancel lock";
            await RefreshLockStateAsync();
        }
    }

    private async Task AddBlockedAppAsync()
    {
        ErrorMessage = null;
        var trimmed = (NewAppName ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            ErrorMessage = "Enter a process name.";
            return;
        }

        if (BlockedApps.Any(app => string.Equals(app.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            ErrorMessage = "Process already listed.";
            return;
        }

        var vm = new BlockedAppViewModel(trimmed, true);
        vm.PropertyChanged += OnBlockedAppPropertyChanged;
        InsertBlockedApp(vm);
        NewAppName = string.Empty;
        await SaveConfigurationAsync();
    }

    private async Task RemoveBlockedAppAsync(BlockedAppViewModel? app)
    {
        if (app == null)
        {
            return;
        }

        app.PropertyChanged -= OnBlockedAppPropertyChanged;
        BlockedApps.Remove(app);
        await SaveConfigurationAsync();
    }

    public async Task RefreshStatsAsync()
    {
        if (!IsServiceConnected)
        {
            return;
        }

        _lastStats = DateTimeOffset.Now;
        var response = await _lockIpcClient.GetStatsAsync();
        if (response.Success && response.Result != null)
        {
            Stats.Show(response.Result);
        }
    }

    private async Task RefreshLockStateAsync()
    {
        var response = await _lockIpcClient.GetLockStateAsync();
        if (response.Success && response.Result != null)
        {
            if (!response.Result.HasActiveLock || response.Result.Lock == null)
            {
                ClearLockDisplay();
                return;
            }

            ApplyLockState(response.Result.Lock);
        }
        else
        {
            var err = response.Error;
            ErrorMessage = err?.Message ?? "The lock state could not be read.";
        }
    }

    private async Task SaveConfigurationAsync()
    {
        if (_config == null)
        {
            return;
        }

        await _saveLock.WaitAsync();
        try
        {
            _config.Apps = BlockedApps
                .Select(app => new BlockableApp(app.Name, app.Enabled))
                .ToList();

            await _configService.SaveAsync(_config);

            StatusMessage = "Changes saved";
            if (IsServiceConnected && _activeLock != null)
            {
                await UpdateActiveLockAsync();
            }
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private async Task UpdateActiveLockAsync()
    {
        var enabled = GetEnabledApps();
        var response = await _lockIpcClient.UpdateBlockedAppsAsync(new UpdateBlockedAppsRequest { BlockedApps = enabled });
        if (!response.Success)
        {
            ErrorMessage = response.Error?.Message ?? "The active lock could not be updated.";
        }
        else if (response.Result?.BlockedApps?.Except(enabled, StringComparer.OrdinalIgnoreCase).Any() == true)
        {
            StatusMessage = "Saved. Removed apps stay blocked until the hard lock ends.";
        }
    }

    /// <summary>
    /// The selected apps plus the process names they resolve to, so custom definitions in the
    /// user's configuration file are enforced by the service too.
    /// </summary>
    private string[] GetEnabledApps()
    {
        var names = BlockedApps.Where(a => a.Enabled).Select(a => a.Name);
        return names.Concat(_config?.EffectiveProcessNames ?? Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void ApplyLockState(LockStateDto dto)
    {
        _activeLock = new LockState
        {
            IsActive = true,
            Type = Enum.TryParse<LockType>(dto.Type, true, out var parsed) ? parsed : LockType.Soft,
            StartTime = dto.StartedAtUtc,
            EndTime = dto.ExpiresAtUtc,
            DurationMinutes = dto.DurationSeconds / 60
        };

        LockStatus.IsActive = true;
        LockStatus.LockType = _activeLock.Type.ToString();
        LockStatus.CanCancel = _activeLock.Type == LockType.Soft;
        LockStatus.EndsAt = FormatTime(dto.ExpiresAtUtc);
        Emergency.IsAvailable = _activeLock.Type == LockType.Hard;
        UpdateRemainingTime();
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    private void ClearLockDisplay()
    {
        _activeLock = null;
        LockStatus.IsActive = false;
        LockStatus.LockType = "None";
        LockStatus.Remaining = "--";
        LockStatus.EndsAt = "--";
        LockStatus.CanCancel = false;
        Emergency.IsAvailable = false;
        _timer.Stop();
    }

    private void OnBlockedAppPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        _ = SaveConfigurationAsync();
    }

    private void InsertBlockedApp(BlockedAppViewModel app)
    {
        var index = 0;
        while (index < BlockedApps.Count &&
               string.Compare(BlockedApps[index].Name, app.Name, StringComparison.OrdinalIgnoreCase) < 0)
        {
            index++;
        }

        BlockedApps.Insert(index, app);
    }

    private void OnServiceLockStateChanged(LockStateChangedEventPayload payload)
    {
        _ = _dispatcher.InvokeAsync(() =>
        {
            var message = payload.Reason switch
            {
                "Created" when payload.Lock != null => $"{payload.Lock.Type} lock started, ends {FormatTime(payload.Lock.ExpiresAtUtc)}",
                "Canceled" => "Lock canceled",
                "Expired" => $"Lock ended at {DateTime.Now:t}",
                "EmergencyUnlocked" => "Emergency unlock used",
                _ => null
            };

            if (payload.Lock is { } active)
            {
                ApplyLockState(active);
            }
            else
            {
                ClearLockDisplay();
            }

            _ = RefreshStatsAsync();
            if (message != null)
            {
                StatusMessage = message;
                AddActivity("Lock", message);
                if (payload.Reason == "Expired")
                {
                    Notify("Your lock has ended.");
                }
            }
        });
    }

    private void UpdateRemainingTime()
    {
        if (_activeLock != null)
        {
            var remaining = _activeLock.EndTime - DateTimeOffset.Now;
            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            LockStatus.Remaining = remaining.TotalHours >= 1
                ? $"{(int)remaining.TotalHours}h {remaining.Minutes:D2}m {remaining.Seconds:D2}s"
                : $"{remaining.Minutes:D2}m {remaining.Seconds:D2}s";
        }
        else
        {
            LockStatus.Remaining = "--";
            _timer.Stop();
        }
    }

    private void OnAppBlocked(AppBlockedEventPayload payload)
    {
        _ = _dispatcher.InvokeAsync(() =>
        {
            AddActivity(payload.ProcessName, payload.Message);
            _ = RefreshStatsAsync();

            // One notification per burst: closing a launcher usually ends several processes at once.
            if (payload.Terminated &&
                DateTimeOffset.Now - _lastToast > TimeSpan.FromSeconds(10))
            {
                _lastToast = DateTimeOffset.Now;
                Notify($"{payload.ProcessName} was closed because a lock is active.");
            }
        });
    }

    private void AddActivity(string title, string message)
    {
        ActivityLog.Insert(0, new ProcessEventViewModel
        {
            Timestamp = DateTimeOffset.Now,
            ProcessName = title,
            Message = message
        });

        while (ActivityLog.Count > ActivityLogLimit)
        {
            ActivityLog.RemoveAt(ActivityLog.Count - 1);
        }
    }

    private void Notify(string message)
    {
        if (Settings.ShowNotifications)
        {
            ToastRequested?.Invoke(this, new ToastNotificationEventArgs("Cooldown.gg", message));
        }
    }

    private static string FormatTime(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("t") : local.ToString("ddd t");
    }

    private static string FormatDuration(TimeSpan duration)
    {
        var hours = (int)duration.TotalHours;
        var parts = new List<string>();
        if (hours > 0)
        {
            parts.Add(hours == 1 ? "1 hour" : $"{hours} hours");
        }

        if (duration.Minutes > 0)
        {
            parts.Add(duration.Minutes == 1 ? "1 minute" : $"{duration.Minutes} minutes");
        }

        return string.Join(" ", parts);
    }

    public async ValueTask DisposeAsync()
    {
        _timer.Stop();
        Account.Dispose();
        _ipcClient.ConnectionChanged -= OnConnectionChanged;
        _ipcClient.LockStateChanged -= OnServiceLockStateChanged;
        _ipcClient.AppBlocked -= OnAppBlocked;
        foreach (var app in BlockedApps)
        {
            app.PropertyChanged -= OnBlockedAppPropertyChanged;
        }

        await _ipcClient.DisposeAsync();
        _saveLock.Dispose();
    }
}
