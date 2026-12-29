using System;
using System.Threading;
using System.Threading.Tasks;

namespace Cooldown.Desktop.IPC;

public interface ILockIpcClient
{
    Task<CommandResponse<LockCreateResponse>> CreateLockAsync(LockCreateRequest request, CancellationToken cancellationToken = default);

    Task<CommandResponse<LockCancelResponse>> CancelLockAsync(LockCancelRequest request, CancellationToken cancellationToken = default);

    Task<CommandResponse<LockStateResponse>> GetLockStateAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the apps blocked by the active lock. During a hard lock the service only adds apps.
    /// </summary>
    Task<CommandResponse<UpdateBlockedAppsResponse>> UpdateBlockedAppsAsync(UpdateBlockedAppsRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts the emergency unlock wait and returns the seconds left. The service enforces the wait.
    /// </summary>
    Task<CommandResponse<EmergencyUnlockRequestResponse>> RequestEmergencyUnlockAsync(CancellationToken cancellationToken = default);

    Task<CommandResponse<EmergencyUnlockConfirmResponse>> ConfirmEmergencyUnlockAsync(string reason, CancellationToken cancellationToken = default);

    Task<CommandResponse<StatsResponse>> GetStatsAsync(CancellationToken cancellationToken = default);

    Task AbortEmergencyUnlockAsync(CancellationToken cancellationToken = default);
}
