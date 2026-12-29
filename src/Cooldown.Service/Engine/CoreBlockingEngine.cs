using Cooldown.Blocker.Core;
using Cooldown.Service.IPC;
using Cooldown.Service.State;
using Microsoft.Extensions.Logging;
using CoreLockType = Cooldown.Blocker.Core.LockType;
using LockState = Cooldown.Service.State.LockState;

namespace Cooldown.Service.Engine;

/// <summary>
/// Enforces the service's lock with Cooldown.Blocker.Core. The lock's own app list is used, so
/// closing the desktop app or editing its configuration does not affect an active lock.
/// </summary>
public sealed class CoreBlockingEngine : IBlockingEngine, IAsyncDisposable
{
    private readonly ILockStateManager _lockStateManager;
    private readonly INamedPipeServer _pipeServer;
    private readonly StatsRecorder _stats;
    private readonly ILogger<CoreBlockingEngine> _logger;
    private readonly BlockerEngine _engine;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private LockState? _applied;

    public CoreBlockingEngine(ILockStateManager lockStateManager, INamedPipeServer pipeServer, StatsRecorder stats, ILogger<CoreBlockingEngine> logger, ILogger<BlockerEngine> engineLogger)
    {
        _lockStateManager = lockStateManager;
        _pipeServer = pipeServer;
        _stats = stats;
        _logger = logger;
        _engine = new BlockerEngine(new BlockerConfig(), engineLogger);
        _engine.ProcessBlocked += OnProcessBlocked;
        _lockStateManager.LockChanged += OnLockChanged;
    }

    public Task StartAsync() => _engine.StartAsync();

    public async Task PulseAsync(CancellationToken cancellationToken)
    {
        await _lockStateManager.ExpireIfDueAsync(cancellationToken).ConfigureAwait(false);
        await SyncAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _lockStateManager.LockChanged -= OnLockChanged;
        _engine.ProcessBlocked -= OnProcessBlocked;
        await _engine.DisposeAsync().ConfigureAwait(false);
    }

    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await _lockStateManager.GetCurrentLockAsync(cancellationToken).ConfigureAwait(false);
            if (Equals(current, _applied))
            {
                return;
            }

            if (current == null)
            {
                _engine.ClearServiceLock();
            }
            else
            {
                _engine.UpdateConfig(new BlockerConfig
                {
                    Apps = current.BlockedApps.Select(app => new BlockableApp(app)).ToList()
                });
                _engine.ApplyServiceLock(
                    current.Type == State.LockType.Hard ? CoreLockType.Hard : CoreLockType.Soft,
                    current.StartedAt,
                    current.ExpiresAt);
            }

            _applied = current;
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private void OnLockChanged(LockState? state, string reason)
    {
        // Closing running apps can take seconds, so do not hold up the caller. A failure is retried by the next pulse.
        _ = Task.Run(async () =>
        {
            try
            {
                await SyncAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to apply the lock.");
            }
        });
    }

    private void OnProcessBlocked(object? sender, ProcessBlockedEventArgs e)
    {
        if (e.Result.Status == ProcessTerminationStatus.AlreadyExited)
        {
            return;
        }

        _ = ReportAsync(e);
    }

    private async Task ReportAsync(ProcessBlockedEventArgs e)
    {
        var terminated = e.Result.Status == ProcessTerminationStatus.Terminated;
        if (terminated)
        {
            // Before the event, because the desktop app then asks for new statistics.
            await _stats.AppClosedAsync().ConfigureAwait(false);
        }

        await _pipeServer.BroadcastAsync("Apps.BlockEvent", new
        {
            processName = e.ProcessName,
            terminated,
            message = e.Result.Message
        }).ConfigureAwait(false);
    }
}
