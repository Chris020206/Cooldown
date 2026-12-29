using System.Diagnostics;
using Cooldown.Persistence;
using Cooldown.Service.Options;
using Microsoft.Extensions.Options;

namespace Cooldown.Service.State;

/// <summary>
/// The safety valve for hard locks: ask, wait, give a reason, and the unlock is logged as a relapse.
/// The wait is enforced here, not in the desktop app, and does not depend on the system clock.
/// </summary>
public sealed class EmergencyUnlock
{
    public const int MinReasonLength = 10;
    public const int MaxReasonLength = 500;

    /// <summary>
    /// How long the unlock stays available after the wait, so an old request cannot be used on impulse later.
    /// </summary>
    private static readonly TimeSpan ConfirmWindow = TimeSpan.FromMinutes(5);

    private readonly ILockStateManager _lockStateManager;
    private readonly IRelapseEventRepository _relapses;
    private readonly TimeSpan _wait;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Stopwatch? _pending;

    public EmergencyUnlock(ILockStateManager lockStateManager, IRelapseEventRepository relapses, IOptions<ServiceOptions> options)
    {
        _lockStateManager = lockStateManager;
        _relapses = relapses;
        _wait = TimeSpan.FromSeconds(Math.Max(0, options.Value.EmergencyUnlockWaitSeconds));

        // A request belongs to the lock it was made for.
        _lockStateManager.LockChanged += (_, reason) =>
        {
            if (reason != "Updated")
            {
                _pending = null;
            }
        };
    }

    /// <summary>
    /// Starts the wait, or continues one already running. Returns the seconds left, or null when no lock is active.
    /// </summary>
    public async Task<int?> RequestAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await _lockStateManager.GetCurrentLockAsync(cancellationToken).ConfigureAwait(false) == null)
            {
                return null;
            }

            var pending = _pending;
            if (pending == null || pending.Elapsed > _wait + ConfirmWindow)
            {
                _pending = pending = Stopwatch.StartNew();
            }

            return SecondsLeft(pending);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Abort() => _pending = null;

    public async Task<EmergencyUnlockResult> ConfirmAsync(string? reason, CancellationToken cancellationToken)
    {
        reason = reason?.Trim() ?? string.Empty;
        if (reason.Length is < MinReasonLength or > MaxReasonLength)
        {
            return EmergencyUnlockResult.ReasonRequired;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var pending = _pending;
            if (pending == null || pending.Elapsed > _wait + ConfirmWindow)
            {
                return EmergencyUnlockResult.NotRequested;
            }

            if (pending.Elapsed < _wait)
            {
                return EmergencyUnlockResult.TooEarly;
            }

            if (await _lockStateManager.GetCurrentLockAsync(cancellationToken).ConfigureAwait(false) is not { } current)
            {
                return EmergencyUnlockResult.NotRequested;
            }

            var now = DateTimeOffset.UtcNow;
            await _relapses.AddAsync(
                new RelapseEvent(now, current.Type.ToString(), Math.Max(0, (int)(current.ExpiresAt - now).TotalSeconds), reason),
                cancellationToken).ConfigureAwait(false);
            await _lockStateManager.EmergencyUnlockAsync(cancellationToken).ConfigureAwait(false);
            return EmergencyUnlockResult.Unlocked;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int SecondsLeft(Stopwatch pending) => Math.Max(0, (int)Math.Ceiling((_wait - pending.Elapsed).TotalSeconds));
}

public enum EmergencyUnlockResult
{
    Unlocked,
    NotRequested,
    TooEarly,
    ReasonRequired
}
