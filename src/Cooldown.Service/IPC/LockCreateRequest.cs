using System.Text.Json.Serialization;
using Cooldown.Service.State;

namespace Cooldown.Service.IPC;

public sealed class LockCreateRequest
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("durationSeconds")]
    public int DurationSeconds { get; set; }

    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}

public sealed class EmergencyUnlockConfirmRequest
{
    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class UpdateBlockedAppsRequest
{
    [JsonPropertyName("blockedApps")]
    public string[]? BlockedApps { get; set; }
}
