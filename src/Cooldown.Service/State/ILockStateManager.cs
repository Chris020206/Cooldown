namespace Cooldown.Service.State;

public interface ILockStateManager
{
    /// <summary>
    /// Raised after the lock changed. The state is null when no lock is active.
    /// The reason is one of "Created", "Updated", "Canceled", "Expired", "EmergencyUnlocked" or "Rehydrated".
    /// </summary>
    event Action<LockState?, string>? LockChanged;

    /// <summary>
    /// Returns the currently active lock, or null if none (or if it has expired).
    /// </summary>
    Task<LockState?> GetCurrentLockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a lock. A soft lock can be replaced freely. An active hard lock can only be extended:
    /// the new lock must also be hard and end no earlier, and already blocked apps stay blocked.
    /// </summary>
    /// <exception cref="HardLockActiveException">The new lock would weaken an active hard lock.</exception>
    Task<LockState> StartLockAsync(LockParameters parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the blocked apps of the active lock. During a hard lock apps can only be added.
    /// Returns the resulting lock, or null when no lock is active.
    /// </summary>
    Task<LockState?> UpdateBlockedAppsAsync(IReadOnlyCollection<string> blockedApps, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels the active soft lock and returns it, or returns null when no lock is active.
    /// </summary>
    /// <exception cref="HardLockActiveException">A hard lock is active.</exception>
    Task<LockState?> CancelLockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends any lock, including a hard one. Only <see cref="EmergencyUnlock"/> may call this.
    /// </summary>
    Task EmergencyUnlockAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores a persisted lock after a service or computer restart.
    /// </summary>
    Task RestoreAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears the lock if its end time has passed.
    /// </summary>
    Task ExpireIfDueAsync(CancellationToken cancellationToken = default);
}

public sealed class HardLockActiveException : InvalidOperationException
{
    public HardLockActiveException()
        : base("A hard lock is active. It can be extended, but not canceled or weakened.")
    {
    }
}
