namespace Cooldown.Service.Engine;

public interface IBlockingEngine
{
    Task StartAsync();

    /// <summary>
    /// Brings enforcement in line with the current lock and clears expired locks.
    /// </summary>
    Task PulseAsync(CancellationToken cancellationToken);
}
