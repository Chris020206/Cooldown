using Cooldown.Persistence;
using Microsoft.Extensions.Logging;

namespace Cooldown.Service.State;

/// <summary>
/// Records history for the statistics. A failure is only logged, because statistics must never get in the way of a lock.
/// </summary>
public sealed class StatsRecorder
{
    /// <summary>
    /// Closing a launcher ends several processes at once, which the user sees as one app.
    /// </summary>
    private static readonly TimeSpan Burst = TimeSpan.FromSeconds(10);

    private readonly IStatsRepository _repository;
    private readonly ILogger<StatsRecorder> _logger;
    private readonly object _burstLock = new();
    private DateTimeOffset _lastClosed;

    public StatsRecorder(IStatsRepository repository, ILogger<StatsRecorder> logger)
    {
        _repository = repository;
        _logger = logger;
    }

    public Task LockStartedAsync(LockState state) => TryAsync(async () =>
    {
        // A replaced lock ends where the new one starts.
        await _repository.EndLockAsync(state.StartedAt).ConfigureAwait(false);
        await _repository.AddLockAsync(state.StartedAt, state.ExpiresAt).ConfigureAwait(false);
    });

    public Task LockEndedAsync() => TryAsync(() => _repository.EndLockAsync(DateTimeOffset.UtcNow));

    public Task AppClosedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_burstLock)
        {
            var isSameBurst = now - _lastClosed < Burst;
            _lastClosed = now;
            if (isSameBurst)
            {
                return Task.CompletedTask;
            }
        }

        return TryAsync(() => _repository.AddClosedAppAsync(now));
    }

    public async Task<object> GetAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var midnight = new DateTimeOffset(DateTime.Today);
        return new
        {
            today = await _repository.GetAsync(midnight, now, cancellationToken).ConfigureAwait(false),
            week = await _repository.GetAsync(new DateTimeOffset(DateTime.Today.AddDays(-6)), now, cancellationToken).ConfigureAwait(false),
            total = await _repository.GetAsync(DateTimeOffset.UnixEpoch, now, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record statistics.");
        }
    }
}
