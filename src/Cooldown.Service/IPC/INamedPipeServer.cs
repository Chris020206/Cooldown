namespace Cooldown.Service.IPC;

public interface INamedPipeServer
{
    /// <summary>
    /// Accepts and serves clients until canceled.
    /// </summary>
    Task RunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sends an event to every connected client. Never throws; safe to call with no clients.
    /// </summary>
    Task BroadcastAsync(string eventName, object payload);
}
