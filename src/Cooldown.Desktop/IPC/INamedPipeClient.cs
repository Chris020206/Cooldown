using System;
using System.Threading;
using System.Threading.Tasks;

namespace Cooldown.Desktop.IPC;

public interface INamedPipeClient : IAsyncDisposable
{
    bool IsConnected { get; }

    /// <summary>
    /// Starts connecting in the background and keeps reconnecting until disposed. Returns immediately.
    /// </summary>
    void Start();

    /// <summary>
    /// Sends a command. Returns an "Unavailable" error instead of throwing or waiting when the service cannot be reached.
    /// </summary>
    Task<CommandResponse<TResponse>> SendCommandAsync<TRequest, TResponse>(
        string command,
        TRequest requestPayload,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Raised when the connection to the service is established (true) or lost (false).
    /// </summary>
    event Action<bool>? ConnectionChanged;

    event Action<LockStateChangedEventPayload>? LockStateChanged;

    event Action<AppBlockedEventPayload>? AppBlocked;
}
