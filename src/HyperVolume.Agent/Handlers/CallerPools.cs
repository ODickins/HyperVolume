using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>The caller's pool, how it was assigned (tag, pattern or default) and its folder (which exists).</summary>
public sealed record CallerPool(Guid VmId, PoolInfo Pool, PoolSource Source, string PoolPath);

public union CallerPoolResult(CallerPool, ErrorResponse);

/// <summary>
/// The prelude every pool-scoped request shares: the caller's pool from the inventory (by the socket's VM ID only),
/// then the VHDX root available, then the request's <c>expectedStorageId</c> (if any) against the root's storage ID,
/// then the pool folder ensured. Unknown caller → <c>notReady</c>; refused → <c>poolRefused</c>; root down →
/// <c>vhdRootUnavailable</c>; another storage ID → <c>storageIdMismatch</c> (nothing created).
/// </summary>
public sealed class CallerPools(IVolumeInventory inventory, IVhdRootState vhdRoot, PoolFolders poolFolders, LeaseHoldState? holdState = null)
{
    public CallerPoolResult Resolve(CallerContext caller, string? expectedStorageId = null)
    {
        PoolInfo pool;
        PoolSource source;
        switch (inventory.Current?.Vms.GetValueOrDefault(caller.VmId)?.Assignment.Value)
        {
            case null:
                return Error(ErrorCode.NotReady, Auth.RequestAuthoriser.NotInInventory(holdState));
            case PoolRefused:
                // As from the authoriser: the reason's details (tags, pool names) are for the agent log only.
                return Error(ErrorCode.PoolRefused, HandshakeHandler.RefusalMessage);
            case PoolAssigned assigned when !caller.IsAuthorisedFor(assigned.Pool.Name):
                return Error(ErrorCode.NotReady, "This VM's pool assignment changed during the request; retry.");
            case PoolAssigned assigned:
                pool = assigned.Pool;
                source = assigned.Source;
                break;
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool assignment.");
        }

        if (vhdRoot.RequireAvailable().Value is VhdRootUnavailable unavailable)
        {
            return unavailable.ToProtocolError().ToResponse();
        }

        // Before the pool folder is ensured: a request meant for another root must not create anything on this one.
        if (StorageIdCheck.Check(expectedStorageId, vhdRoot.StorageId) is { } mismatch)
        {
            return mismatch;
        }

        return poolFolders.Ensure(pool).Value switch
        {
            PoolFolderReady ready => new CallerPool(caller.VmId, pool, source, ready.Path),
            // The reason names paths: PoolFolders logs it, the VM gets the generic root message.
            PoolFolderUnavailable => Error(ErrorCode.VhdRootUnavailable, VhdRootUnavailable.WireMessage),
            _ => Error(ErrorCode.InternalError, "Unexpected pool folder result."),
        };
    }

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}
