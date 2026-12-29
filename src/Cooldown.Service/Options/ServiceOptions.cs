namespace Cooldown.Service.Options;

public sealed class ServiceOptions
{
    public const string DefaultPipeName = "Cooldown.Service.IPC";

    /// <summary>
    /// How often the worker checks for lock expiry and re-syncs enforcement.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 1;

    /// <summary>
    /// Name of the pipe the desktop app connects to. Only overridden by tests.
    /// </summary>
    public string PipeName { get; set; } = DefaultPipeName;

    /// <summary>
    /// Seconds the user must wait before an emergency unlock can be confirmed.
    /// </summary>
    public int EmergencyUnlockWaitSeconds { get; set; } = 60;

    /// <summary>
    /// Database file. Defaults to %ProgramData%\CooldownGG\service.db when empty.
    /// </summary>
    public string? DatabasePath { get; set; }
}
