using Cooldown.Persistence;
using Microsoft.Extensions.Logging;

namespace Cooldown.Service.State;

/// <summary>
/// Owns the lock rules. Every change is written to SQLite before it takes effect,
/// so an accepted lock always survives a restart.
/// </summary>
public sealed class SqliteLockStateManager : ILockStateManager
{
    private readonly ILockStateRepository _repository;
    private readonly ILogger<SqliteLockStateManager> _logger;
    private readonly StatsRecorder _stats;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LockState? _current;

    public SqliteLockStateManager(ILockStateRepository repository, StatsRecorder stats, ILogger<SqliteLockStateManager> logger)
    {
        _repository = repository;
        _stats = stats;
        _logger = logger;
    }

    public event Action<LockState?, string>? LockChanged;

    public Task<LockState?> GetCurrentLockAsync(CancellationToken cancellationToken = default) =>
        RunAsync(() => Task.FromResult((Active(), (string?)null)), cancellationToken);

    public async Task<LockState> StartLockAsync(LockParameters parameters, CancellationToken cancellationToken = default)
    {
        if (parameters.Duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(parameters), "Duration must be positive.");
        }

        var started = await RunAsync(async () =>
        {
            var now = DateTimeOffset.UtcNow;
            var next = new LockState
            {
                Type = parameters.Type,
                StartedAt = now,
                ExpiresAt = now.Add(parameters.Duration),
                Duration = parameters.Duration,
                BlockedApps = Clean(parameters.BlockedApps)
            };

            if (Active() is { Type: LockType.Hard } hard)
            {
                if (next.Type != LockType.Hard || next.ExpiresAt < hard.ExpiresAt)
                {
                    throw new HardLockActiveException();
                }

                next = next with { BlockedApps = Clean(hard.BlockedApps.Concat(next.BlockedApps)) };
            }

            await StoreAsync(next, cancellationToken).ConfigureAwait(false);
            await _stats.LockStartedAsync(next).ConfigureAwait(false);
            _logger.LogInformation("Started {Type} lock for {Duration} with {BlockedApps} blocked apps.", next.Type, next.Duration, next.BlockedApps.Count);
            return (next, "Created");
        }, cancellationToken).ConfigureAwait(false);

        return started!;
    }

    public Task<LockState?> UpdateBlockedAppsAsync(IReadOnlyCollection<string> blockedApps, CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            if (Active() is not { } current)
            {
                return (null, null);
            }

            var apps = current.Type == LockType.Hard ? current.BlockedApps.Concat(blockedApps) : blockedApps;
            var next = current with { BlockedApps = Clean(apps) };
            await StoreAsync(next, cancellationToken).ConfigureAwait(false);
            return (next, "Updated");
        }, cancellationToken);

    public async Task<LockState?> CancelLockAsync(CancellationToken cancellationToken = default)
    {
        LockState? canceled = null;
        await RunAsync(async () =>
        {
            canceled = Active();
            if (canceled == null)
            {
                return (null, null);
            }

            if (canceled.Type == LockType.Hard)
            {
                throw new HardLockActiveException();
            }

            await ClearAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Canceled {Type} lock.", canceled.Type);
            return (null, "Canceled");
        }, cancellationToken).ConfigureAwait(false);
        return canceled;
    }

    public Task EmergencyUnlockAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            await ClearAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogWarning("Lock ended by emergency unlock.");
            return (null, "EmergencyUnlocked");
        }, cancellationToken);

    public Task RestoreAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            var record = await _repository.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (record is not { IsActive: true })
            {
                return (null, null);
            }

            if (record.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            {
                await ClearAsync(cancellationToken).ConfigureAwait(false);
                return (null, null);
            }

            _current = new LockState
            {
                Type = Enum.TryParse<LockType>(record.LockType, true, out var type) ? type : LockType.Soft,
                StartedAt = record.StartedAtUtc,
                ExpiresAt = record.ExpiresAtUtc,
                Duration = TimeSpan.FromSeconds(record.DurationSeconds),
                BlockedApps = Clean(record.BlockedApps)
            };
            _logger.LogInformation("Restored {Type} lock that ends at {ExpiresAt}.", _current.Type, _current.ExpiresAt);
            return (_current, "Rehydrated");
        }, cancellationToken);

    public Task ExpireIfDueAsync(CancellationToken cancellationToken = default) =>
        RunAsync(async () =>
        {
            if (_current == null || Active() != null)
            {
                return (null, null);
            }

            await ClearAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Lock expired.");
            return (null, "Expired");
        }, cancellationToken);

    /// <summary>
    /// Runs a change under the gate and raises LockChanged afterwards when a reason is returned.
    /// </summary>
    private async Task<LockState?> RunAsync(Func<Task<(LockState? State, string? Reason)>> action, CancellationToken cancellationToken)
    {
        (LockState? State, string? Reason) result;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            result = await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        if (result.Reason != null)
        {
            LockChanged?.Invoke(result.State, result.Reason);
        }

        return result.State;
    }

    private LockState? Active() => _current?.IsActive(DateTimeOffset.UtcNow) == true ? _current : null;

    private async Task StoreAsync(LockState state, CancellationToken cancellationToken)
    {
        await _repository.SaveAsync(new LockStateRecord
        {
            IsActive = true,
            LockType = state.Type.ToString(),
            DurationSeconds = (int)state.Duration.TotalSeconds,
            StartedAtUtc = state.StartedAt,
            ExpiresAtUtc = state.ExpiresAt,
            BlockedApps = state.BlockedApps.ToArray(),
            LastUpdatedUtc = DateTimeOffset.UtcNow
        }, cancellationToken).ConfigureAwait(false);
        _current = state;
    }

    private async Task ClearAsync(CancellationToken cancellationToken)
    {
        await _repository.ClearAsync(cancellationToken).ConfigureAwait(false);
        _current = null;
        await _stats.LockEndedAsync().ConfigureAwait(false);
    }

    private static string[] Clean(IEnumerable<string>? apps) =>
        (apps ?? Array.Empty<string>())
            .Where(app => !string.IsNullOrWhiteSpace(app))
            .Select(app => app.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
