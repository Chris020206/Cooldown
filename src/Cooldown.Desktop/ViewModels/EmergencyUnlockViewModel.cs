using Cooldown.Desktop.Commands;
using Cooldown.Desktop.IPC;

namespace Cooldown.Desktop.ViewModels;

/// <summary>
/// Drives the emergency unlock panel. The countdown is only a display; the service enforces the wait.
/// </summary>
public sealed class EmergencyUnlockViewModel : ObservableObject
{
    private readonly ILockIpcClient _client;
    private bool _isAvailable;
    private bool _isPending;
    private DateTimeOffset _readyAt;
    private int _secondsLeft;
    private string _reason = string.Empty;
    private string? _error;

    public EmergencyUnlockViewModel(ILockIpcClient client)
    {
        _client = client;
        RequestCommand = new AsyncRelayCommand(_ => RequestAsync());
        ConfirmCommand = new AsyncRelayCommand(_ => ConfirmAsync(), _ => IsPending && SecondsLeft == 0 && Reason.Trim().Length >= 10);
        AbortCommand = new AsyncRelayCommand(_ => AbortAsync());
    }

    public AsyncRelayCommand RequestCommand { get; }

    public AsyncRelayCommand ConfirmCommand { get; }

    public AsyncRelayCommand AbortCommand { get; }

    /// <summary>
    /// True during a hard lock. Soft locks can simply be canceled.
    /// </summary>
    public bool IsAvailable
    {
        get => _isAvailable;
        set
        {
            SetProperty(ref _isAvailable, value);
            if (!value)
            {
                Reset();
            }

            OnPropertyChanged(nameof(CanRequest));
        }
    }

    public bool IsPending
    {
        get => _isPending;
        private set
        {
            SetProperty(ref _isPending, value);
            OnPropertyChanged(nameof(CanRequest));
            ConfirmCommand.RaiseCanExecuteChanged();
        }
    }

    public bool CanRequest => IsAvailable && !IsPending;

    public int SecondsLeft
    {
        get => _secondsLeft;
        private set
        {
            SetProperty(ref _secondsLeft, value);
            OnPropertyChanged(nameof(Prompt));
            ConfirmCommand.RaiseCanExecuteChanged();
        }
    }

    public string Prompt => SecondsLeft > 0
        ? $"Take a breath. You can unlock in {SecondsLeft} s."
        : "You can unlock now. Do you still want to?";

    public string Reason
    {
        get => _reason;
        set
        {
            SetProperty(ref _reason, value);
            ConfirmCommand.RaiseCanExecuteChanged();
        }
    }

    public string? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    public void Tick()
    {
        if (IsPending)
        {
            SecondsLeft = Math.Max(0, (int)Math.Ceiling((_readyAt - DateTimeOffset.UtcNow).TotalSeconds));
        }
    }

    private async Task RequestAsync()
    {
        Error = null;
        var response = await _client.RequestEmergencyUnlockAsync();
        if (response.Result == null)
        {
            Error = response.Error?.Message;
            return;
        }

        _readyAt = DateTimeOffset.UtcNow.AddSeconds(response.Result.SecondsLeft);
        SecondsLeft = response.Result.SecondsLeft;
        IsPending = true;
    }

    private async Task ConfirmAsync()
    {
        var response = await _client.ConfirmEmergencyUnlockAsync(Reason);
        if (response.Success)
        {
            Reset();
            return;
        }

        if (response.Error?.Code == "NotRequested")
        {
            // The request has expired; the user has to wait again.
            IsPending = false;
        }

        Error = response.Error?.Message;
    }

    private async Task AbortAsync()
    {
        Reset();
        await _client.AbortEmergencyUnlockAsync();
    }

    private void Reset()
    {
        IsPending = false;
        SecondsLeft = 0;
        Reason = string.Empty;
        Error = null;
    }
}
