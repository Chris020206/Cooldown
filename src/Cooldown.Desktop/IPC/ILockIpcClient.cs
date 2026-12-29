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
}
