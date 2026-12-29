using System.Text.Json.Serialization;

namespace Cooldown.Desktop.IPC;

public sealed class LockCreateRequest
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty; // "Soft" | "Hard"

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}

public sealed class LockCreateResponse
{
    [JsonPropertyName("lockId")]
    public string? LockId { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }

    [JsonPropertyName("expiresAtUtc")]
    public DateTimeOffset ExpiresAtUtc { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("remainingSeconds")]
    public int RemainingSeconds { get; set; }

    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}

public sealed class LockCancelRequest
{
}

public sealed class LockCancelResponse
{
    [JsonPropertyName("canceled")]
    public bool Canceled { get; set; }

    [JsonPropertyName("previousLockId")]
    public string? PreviousLockId { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class LockStateResponse
{
    [JsonPropertyName("hasActiveLock")]
    public bool HasActiveLock { get; set; }

    [JsonPropertyName("lock")]
    public LockStateDto? Lock { get; set; }
}

public sealed class LockStateDto
{
    [JsonPropertyName("lockId")]
    public string? LockId { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("startedAtUtc")]
    public DateTimeOffset StartedAtUtc { get; set; }

    [JsonPropertyName("expiresAtUtc")]
    public DateTimeOffset ExpiresAtUtc { get; set; }

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("remainingSeconds")]
    public int RemainingSeconds { get; set; }

    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}

public sealed class LockStateChangedEventPayload
{
    [JsonPropertyName("hasActiveLock")]
    public bool HasActiveLock { get; set; }

    [JsonPropertyName("lock")]
    public LockStateDto? Lock { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class EmergencyUnlockRequestResponse
{
    [JsonPropertyName("secondsLeft")]
    public int SecondsLeft { get; set; }
}

public sealed class EmergencyUnlockConfirmRequest
{
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

public sealed class EmergencyUnlockConfirmResponse
{
    [JsonPropertyName("unlocked")]
    public bool Unlocked { get; set; }
}

public sealed class UpdateBlockedAppsRequest
{
    [JsonPropertyName("blockedApps")]
    public string[] BlockedApps { get; set; } = Array.Empty<string>();
}

public sealed class UpdateBlockedAppsResponse
{
    /// <summary>
    /// False when no lock is active; the list is then sent with the next lock instead.
    /// </summary>
    [JsonPropertyName("updated")]
    public bool Updated { get; set; }

    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}

public sealed class AppBlockedEventPayload
{
    [JsonPropertyName("processName")]
    public string ProcessName { get; set; } = string.Empty;

    [JsonPropertyName("terminated")]
    public bool Terminated { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;
}

public sealed class StatsResponse
{
    [JsonPropertyName("today")]
    public StatsDto Today { get; set; } = new();

    /// <summary>
    /// Today and the six days before it.
    /// </summary>
    [JsonPropertyName("week")]
    public StatsDto Week { get; set; } = new();

    [JsonPropertyName("total")]
    public StatsDto Total { get; set; } = new();
}

public sealed class StatsDto
{
    [JsonPropertyName("locks")]
    public int Locks { get; set; }

    [JsonPropertyName("lockedSeconds")]
    public long LockedSeconds { get; set; }

    [JsonPropertyName("appsClosed")]
    public int AppsClosed { get; set; }
}
