using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Cooldown.Desktop.IPC;

/// <summary>
/// Named pipe client per docs/IPC-Contract-v0.1.md. One background loop owns the connection:
/// it connects, reads responses and events, and reconnects when the service restarts.
/// </summary>
public sealed class NamedPipeClient : INamedPipeClient
{
    public const string DefaultPipeName = "Cooldown.Service.IPC";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(10);

    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _pipeName;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<MessageEnvelope>> _pending = new();
    private readonly CancellationTokenSource _disposed = new();
    private volatile NamedPipeClientStream? _stream;
    private Task? _loop;

    public NamedPipeClient(string pipeName = DefaultPipeName)
    {
        _pipeName = pipeName;
    }

    public event Action<bool>? ConnectionChanged;

    public event Action<LockStateChangedEventPayload>? LockStateChanged;

    public event Action<AppBlockedEventPayload>? AppBlocked;

    public bool IsConnected => _stream != null;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_disposed.Token));

    public async Task<CommandResponse<TResponse>> SendCommandAsync<TRequest, TResponse>(
        string command,
        TRequest requestPayload,
        CancellationToken cancellationToken = default)
    {
        var stream = _stream;
        if (stream == null)
        {
            return Unavailable<TResponse>("The Cooldown service is not running.");
        }

        var correlationId = Guid.NewGuid().ToString("N");
        var pending = new TaskCompletionSource<MessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = pending;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ResponseTimeout);

            var line = JsonSerializer.Serialize(new MessageEnvelope
            {
                ProtocolVersion = 1,
                MessageType = "Command",
                Command = command,
                CorrelationId = correlationId,
                TimestampUtc = DateTimeOffset.UtcNow,
                Payload = JsonSerializer.SerializeToElement(requestPayload, _serializerOptions)
            }, _serializerOptions) + "\n";

            await _writeLock.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(line), timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            // The connection may have dropped before this request was registered; do not wait for a reply that cannot come.
            if (!ReferenceEquals(stream, _stream))
            {
                return Unavailable<TResponse>("The connection to the Cooldown service was lost.");
            }

            var response = await pending.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return response.Payload.Deserialize<CommandResponse<TResponse>>(_serializerOptions)
                ?? Error<TResponse>("InvalidPayload", "The service sent an empty response.");
        }
        catch (OperationCanceledException)
        {
            return Unavailable<TResponse>("The Cooldown service did not respond in time.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            return Unavailable<TResponse>("The connection to the Cooldown service was lost.");
        }
        catch (JsonException)
        {
            return Error<TResponse>("InvalidPayload", "The service response could not be read.");
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed.IsCancellationRequested)
        {
            return;
        }

        _disposed.Cancel();
        if (_loop != null)
        {
            await _loop.ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var stream = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                await stream.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken).ConfigureAwait(false);
                await ReadUntilDisconnectedAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Not running yet, restarting, or access denied: keep trying.
                Debug.WriteLine($"NamedPipeClient: {ex.GetType().Name}: {ex.Message}");
            }

            try
            {
                await Task.Delay(ReconnectDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReadUntilDisconnectedAsync(NamedPipeClientStream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        _stream = stream;
        try
        {
            Raise(() => ConnectionChanged?.Invoke(true));
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                HandleLine(line);
            }
        }
        finally
        {
            _stream = null;
            foreach (var request in _pending.Values)
            {
                request.TrySetException(new IOException("Pipe disconnected."));
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                Raise(() => ConnectionChanged?.Invoke(false));
            }
        }
    }

    private void HandleLine(string line)
    {
        try
        {
            var envelope = JsonSerializer.Deserialize<MessageEnvelope>(line, _serializerOptions);
            if (envelope == null)
            {
                return;
            }

            if (envelope.MessageType == "Response")
            {
                if (envelope.CorrelationId != null && _pending.TryGetValue(envelope.CorrelationId, out var pending))
                {
                    pending.TrySetResult(envelope);
                }
            }
            else if (envelope.Command == "Lock.StateChanged")
            {
                var payload = envelope.Payload.Deserialize<LockStateChangedEventPayload>(_serializerOptions);
                Raise(() => LockStateChanged?.Invoke(payload!));
            }
            else if (envelope.Command == "Apps.BlockEvent")
            {
                var payload = envelope.Payload.Deserialize<AppBlockedEventPayload>(_serializerOptions);
                Raise(() => AppBlocked?.Invoke(payload!));
            }
        }
        catch (JsonException ex)
        {
            Debug.WriteLine($"NamedPipeClient: ignoring unreadable message ({ex.Message}).");
        }
    }

    /// <summary>
    /// A failing subscriber must not take down the connection.
    /// </summary>
    private static void Raise(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"NamedPipeClient: event handler failed ({ex.Message}).");
        }
    }

    private static CommandResponse<T> Unavailable<T>(string message) => Error<T>("Unavailable", message);

    private static CommandResponse<T> Error<T>(string code, string message) => new()
    {
        Success = false,
        Error = new ErrorPayload { Code = code, Message = message }
    };
}
