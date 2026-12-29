using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Cooldown.Service.IPC.Protocol;
using Cooldown.Service.Options;
using Cooldown.Service.State;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cooldown.Service.IPC;

/// <summary>
/// Named pipe server for the IPC contract (see docs/IPC-Contract-v0.1.md).
/// Transport is newline-delimited UTF-8 JSON. Each client gets its own pipe instance,
/// so a client that disconnects or hangs never blocks the next one.
/// </summary>
public sealed class NamedPipeServer : INamedPipeServer
{
    private const int MaxClients = 8;

    private readonly ILogger<NamedPipeServer> _logger;
    private readonly ILockStateManager _lockStateManager;
    private readonly EmergencyUnlock _emergencyUnlock;
    private readonly StatsRecorder _stats;
    private readonly string _pipeName;
    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private readonly ConcurrentDictionary<Guid, Client> _clients = new();
    private readonly DateTimeOffset _serviceStart = DateTimeOffset.UtcNow;

    public NamedPipeServer(ILogger<NamedPipeServer> logger, ILockStateManager lockStateManager, EmergencyUnlock emergencyUnlock, StatsRecorder stats, IOptions<ServiceOptions> options)
    {
        _logger = logger;
        _lockStateManager = lockStateManager;
        _emergencyUnlock = emergencyUnlock;
        _stats = stats;
        _pipeName = options.Value.PipeName;
        _lockStateManager.LockChanged += (state, reason) => _ = BroadcastAsync("Lock.StateChanged", new LockStateChangedEventPayload
        {
            HasActiveLock = state != null,
            Lock = state == null ? null : BuildLockSnapshot(state, DateTimeOffset.UtcNow),
            Reason = reason
        });
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(MaxClients, MaxClients);
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            var slotTaken = false;
            try
            {
                await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
                slotTaken = true;
                pipe = CreatePipe();
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                _ = ServeAsync(pipe, slots, cancellationToken);
                pipe = null;
                slotTaken = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not accept a pipe client; retrying.");
                await Task.Delay(1000, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                pipe?.Dispose();
                if (slotTaken)
                {
                    slots.Release();
                }
            }
        }
    }

    public async Task BroadcastAsync(string eventName, object payload)
    {
        var envelope = new MessageEnvelope
        {
            ProtocolVersion = 1,
            MessageType = "Event",
            Command = eventName,
            TimestampUtc = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.SerializeToElement(payload, _serializerOptions)
        };

        await Task.WhenAll(_clients.Values.Select(client => SendAsync(client, envelope))).ConfigureAwait(false);
    }

    private NamedPipeServerStream CreatePipe()
    {
        const PipeOptions pipeOptions = PipeOptions.Asynchronous | PipeOptions.WriteThrough;
        if (!OperatingSystem.IsWindows())
        {
            return new NamedPipeServerStream(_pipeName, PipeDirection.InOut, MaxClients, PipeTransmissionMode.Byte, pipeOptions);
        }

        // The service runs as SYSTEM, whose default pipe permissions only let normal users read.
        // Signed-in users get read/write; only the service account and administrators get full control.
        var security = new PipeSecurity();
        void Allow(SecurityIdentifier sid, PipeAccessRights rights) =>
            security.AddAccessRule(new PipeAccessRule(sid, rights, AccessControlType.Allow));

        using var identity = WindowsIdentity.GetCurrent();
        Allow(identity.User!, PipeAccessRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite);

        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, MaxClients, PipeTransmissionMode.Byte, pipeOptions, 0, 0, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, SemaphoreSlim slots, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid();
        try
        {
            using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var client = new Client(pipe);
            _clients[id] = client;
            _logger.LogInformation("Desktop client connected.");

            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                MessageEnvelope? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<MessageEnvelope>(line, _serializerOptions);
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex, "Ignoring an unreadable IPC message.");
                    continue;
                }

                if (envelope != null && string.Equals(envelope.MessageType, "Command", StringComparison.OrdinalIgnoreCase))
                {
                    await SendAsync(client, await HandleCommandAsync(envelope, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Service is stopping.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Pipe closed.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error while serving a pipe client.");
        }
        finally
        {
            _clients.TryRemove(id, out _);
            await pipe.DisposeAsync().ConfigureAwait(false);
            try
            {
                slots.Release();
            }
            catch (ObjectDisposedException)
            {
                // The accept loop has already ended.
            }

            _logger.LogInformation("Desktop client disconnected.");
        }
    }

    private async Task<MessageEnvelope> HandleCommandAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        object payload;
        try
        {
            payload = await DispatchCommandAsync(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (HardLockActiveException ex)
        {
            payload = CommandResponse.FromError("HardLockActive", ex.Message);
        }
        catch (JsonException)
        {
            payload = CommandResponse.FromError("InvalidArguments", "Invalid payload.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Error handling command {Command}.", envelope.Command);
            payload = CommandResponse.FromError("InternalError", "Service failed to process the command.");
        }

        return new MessageEnvelope
        {
            ProtocolVersion = envelope.ProtocolVersion,
            MessageType = "Response",
            Command = envelope.Command,
            CorrelationId = envelope.CorrelationId,
            TimestampUtc = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.SerializeToElement(payload, _serializerOptions)
        };
    }

    private async Task SendAsync(Client client, MessageEnvelope envelope)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, _serializerOptions) + "\n");
        await client.SendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // A client that stops reading must not stall the service.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.Pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not send {Command}; dropping the client.", envelope.Command);
            await client.Pipe.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    private async Task<object> DispatchCommandAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        return envelope.Command switch
        {
            "Service.Ping" => BuildPingResponse(),
            "Lock.GetState" => await HandleLockGetStateAsync(cancellationToken).ConfigureAwait(false),
            "Lock.Cancel" => await HandleLockCancelAsync(cancellationToken).ConfigureAwait(false),
            "Lock.Create" => await HandleLockCreateAsync(envelope.Payload, cancellationToken).ConfigureAwait(false),
            "Apps.UpdateBlocked" => await HandleUpdateBlockedAsync(envelope.Payload, cancellationToken).ConfigureAwait(false),
            "EmergencyUnlock.Request" => await HandleEmergencyRequestAsync(cancellationToken).ConfigureAwait(false),
            "EmergencyUnlock.Confirm" => await HandleEmergencyConfirmAsync(envelope.Payload, cancellationToken).ConfigureAwait(false),
            "EmergencyUnlock.Abort" => HandleEmergencyAbort(),
            "Stats.Get" => new CommandResponse { Success = true, Result = await _stats.GetAsync(cancellationToken).ConfigureAwait(false) },
            _ => CommandResponse.FromError("NotImplemented", "Command not implemented in this phase.")
        };
    }

    private async Task<object> HandleEmergencyRequestAsync(CancellationToken cancellationToken)
    {
        var secondsLeft = await _emergencyUnlock.RequestAsync(cancellationToken).ConfigureAwait(false);
        return secondsLeft == null
            ? CommandResponse.FromError("NoActiveLock", "No lock is active.")
            : new CommandResponse { Success = true, Result = new { secondsLeft } };
    }

    private async Task<object> HandleEmergencyConfirmAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        var reason = payload.ValueKind == JsonValueKind.Object
            ? payload.Deserialize<EmergencyUnlockConfirmRequest>(_serializerOptions)?.Reason
            : null;
        return await _emergencyUnlock.ConfirmAsync(reason, cancellationToken).ConfigureAwait(false) switch
        {
            EmergencyUnlockResult.Unlocked => new CommandResponse { Success = true, Result = new { unlocked = true } },
            EmergencyUnlockResult.TooEarly => CommandResponse.FromError("TooEarly", "The waiting time is not over yet."),
            EmergencyUnlockResult.ReasonRequired => CommandResponse.FromError("ReasonRequired",
                $"Write a reason of {EmergencyUnlock.MinReasonLength} to {EmergencyUnlock.MaxReasonLength} characters."),
            _ => CommandResponse.FromError("NotRequested", "Start the emergency unlock again.")
        };
    }

    private object HandleEmergencyAbort()
    {
        _emergencyUnlock.Abort();
        return new CommandResponse { Success = true, Result = new { aborted = true } };
    }

    private object BuildPingResponse()
    {
        var uptimeSeconds = (int)(DateTimeOffset.UtcNow - _serviceStart).TotalSeconds;
        _logger.LogInformation("Responding to Service.Ping (uptimeSeconds={UptimeSeconds}).", uptimeSeconds);
        return new CommandResponse
        {
            Success = true,
            Result = new
            {
                serviceVersion = GetType().Assembly.GetName().Version?.ToString() ?? "0.0.0",
                uptimeSeconds,
                protocolVersion = 1
            }
        };
    }

    private async Task<object> HandleLockGetStateAsync(CancellationToken cancellationToken)
    {
        var current = await _lockStateManager.GetCurrentLockAsync(cancellationToken).ConfigureAwait(false);
        if (current == null)
        {
            _logger.LogInformation("Lock.GetState: no active lock.");
            return new CommandResponse
            {
                Success = true,
                Result = new { hasActiveLock = false }
            };
        }

        var now = DateTimeOffset.UtcNow;
        var remaining = current.ExpiresAt - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        _logger.LogInformation("Lock.GetState: active lock type={Type}, remainingSeconds={Remaining}.", current.Type, (int)remaining.TotalSeconds);
        return new CommandResponse
        {
            Success = true,
            Result = new
            {
                hasActiveLock = true,
                @lock = BuildLockSnapshot(current, now)
            }
        };
    }

    private async Task<object> HandleLockCancelAsync(CancellationToken cancellationToken)
    {
        var canceled = await _lockStateManager.CancelLockAsync(cancellationToken).ConfigureAwait(false);
        return new CommandResponse
        {
            Success = true,
            Result = canceled == null
                ? (object)new { canceled = false, reason = "NoActiveLock" }
                : new { canceled = true, previousLockId = canceled.Id }
        };
    }

    private async Task<object> HandleUpdateBlockedAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            payload.Deserialize<UpdateBlockedAppsRequest>(_serializerOptions)?.BlockedApps is not { } apps)
        {
            return CommandResponse.FromError("InvalidArguments", "blockedApps is required.");
        }

        var updated = await _lockStateManager.UpdateBlockedAppsAsync(apps, cancellationToken).ConfigureAwait(false);
        return new CommandResponse
        {
            Success = true,
            Result = new { updated = updated != null, blockedApps = updated?.BlockedApps ?? Array.Empty<string>() }
        };
    }

    private async Task<object> HandleLockCreateAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        LockCreateRequest? request;
        try
        {
            request = payload.Deserialize<LockCreateRequest>(_serializerOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Lock.Create: invalid payload.");
            return CommandResponse.FromError("InvalidArguments", "Invalid payload for Lock.Create.");
        }

        if (request == null || request.DurationSeconds <= 0)
        {
            return CommandResponse.FromError("InvalidArguments", "DurationSeconds must be positive.");
        }

        if (!Enum.TryParse<LockType>(request.Type, ignoreCase: true, out var lockType) || !Enum.IsDefined(lockType))
        {
            return CommandResponse.FromError("InvalidArguments", "Invalid lock type.");
        }

        var duration = TimeSpan.FromSeconds(request.DurationSeconds);
        _logger.LogInformation("Received Lock.Create (type={Type}, durationSeconds={Duration}).", lockType, request.DurationSeconds);

        var lockState = await _lockStateManager.StartLockAsync(new LockParameters
        {
            Type = lockType,
            Duration = duration,
            BlockedApps = request.BlockedApps ?? Array.Empty<string>()
        }, cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var remaining = lockState.ExpiresAt - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        _logger.LogInformation("Lock.Create succeeded (type={Type}, expiresAt={ExpiresAt}).", lockState.Type, lockState.ExpiresAt);
        return new CommandResponse
        {
            Success = true,
            Result = new
            {
                lockId = lockState.Id,
                type = lockState.Type.ToString(),
                startedAtUtc = lockState.StartedAt,
                expiresAtUtc = lockState.ExpiresAt,
                durationSeconds = (int)lockState.Duration.TotalSeconds,
                remainingSeconds = (int)remaining.TotalSeconds,
                blockedApps = lockState.BlockedApps
            }
        };
    }

    private static LockStateSnapshot BuildLockSnapshot(LockState current, DateTimeOffset now)
    {
        var remaining = current.ExpiresAt - now;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        return new LockStateSnapshot
        {
            LockId = current.Id,
            Type = current.Type.ToString(),
            StartedAtUtc = current.StartedAt,
            ExpiresAtUtc = current.ExpiresAt,
            DurationSeconds = (int)current.Duration.TotalSeconds,
            RemainingSeconds = (int)remaining.TotalSeconds,
            BlockedApps = current.BlockedApps
        };
    }

    private sealed record Client(NamedPipeServerStream Pipe)
    {
        public SemaphoreSlim SendLock { get; } = new(1, 1);
    }
}
