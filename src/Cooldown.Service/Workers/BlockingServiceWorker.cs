using Cooldown.Persistence;
using Cooldown.Service.Engine;
using Cooldown.Service.IPC;
using Cooldown.Service.Options;
using Cooldown.Service.State;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cooldown.Service.Workers;

public sealed class BlockingServiceWorker : BackgroundService
{
    private readonly ILogger<BlockingServiceWorker> _logger;
    private readonly SqliteDatabaseInitializer _databaseInitializer;
    private readonly ILockStateManager _lockStateManager;
    private readonly IBlockingEngine _blockingEngine;
    private readonly INamedPipeServer _namedPipeServer;
    private readonly ServiceOptions _options;

    public BlockingServiceWorker(
        ILogger<BlockingServiceWorker> logger,
        SqliteDatabaseInitializer databaseInitializer,
        ILockStateManager lockStateManager,
        IBlockingEngine blockingEngine,
        INamedPipeServer namedPipeServer,
        IOptions<ServiceOptions> options)
    {
        _logger = logger;
        _databaseInitializer = databaseInitializer;
        _lockStateManager = lockStateManager;
        _blockingEngine = blockingEngine;
        _namedPipeServer = namedPipeServer;
        _options = options.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Same startup path for the console and the Windows service: a saved lock is enforced before clients connect.
        await _databaseInitializer.InitDatabaseAsync(stoppingToken).ConfigureAwait(false);
        await _blockingEngine.StartAsync().ConfigureAwait(false);
        await _lockStateManager.RestoreAsync(stoppingToken).ConfigureAwait(false);

        var pipeTask = _namedPipeServer.RunAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _options.HeartbeatIntervalSeconds)));
        try
        {
            do
            {
                try
                {
                    await _blockingEngine.PulseAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Unexpected error in the service loop.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Service is stopping.
        }

        await pipeTask.ConfigureAwait(false);
    }
}
