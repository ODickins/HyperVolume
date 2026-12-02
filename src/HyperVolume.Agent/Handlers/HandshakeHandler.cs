using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Tells the calling VM which pool it belongs to and which managed disks it has, or why it is refused.
/// Everything is keyed on the caller VM ID from the socket, never on anything in the request.
/// </summary>
public sealed class HandshakeHandler(IVhdRootState vhdRoot, IVolumeInventory inventory, PoolFolders poolFolders, HostIdentity host)
{
    public AgentResponse Handle(HandshakeRequest request, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        var snapshot = inventory.Current;
        var vm = snapshot?.Vms.GetValueOrDefault(caller.VmId);
        if (snapshot is null || vm is null)
        {
            // No inventory yet, or the VM is newer than the last reconcile: its pool isn't known yet.
            return Response(caller, inventoryReady: false, pool: null, []);
        }

        switch (vm.Assignment.Value)
        {
            case PoolRefused refused:
                return new HandshakeRefusedResponse
                {
                    AgentVersion = AgentInfo.Version,
                    HostName = host.HostName,
                    CallerVmId = caller.VmId,
                    Reason = refused.Reason,
                    Message = refused.Message,
                };

            case PoolAssigned { Pool: var pool }:
                // First use of the pool: create its folder (only while the VHDX root is available).
                poolFolders.Ensure(pool);
                var usage = snapshot.Pools.GetValueOrDefault(pool.Name) ?? PoolUsage.Empty(pool.Name);
                var details = new PoolDetails(
                    pool.Name,
                    poolFolders.PathFor(pool),
                    pool.IsDefault,
                    pool.QuotaGB,
                    ToGB(usage.VirtualBytes),
                    ToGB(usage.FileBytes));

                // Only the caller's own disks, and only from its own pool.
                var disks = snapshot.AttachedTo(caller.VmId)
                    .Where(x => x.Volume.Pool == pool.Name)
                    .Select(x => new AttachedDisk(x.Volume.Pool, x.Volume.Name, x.Attachment.Path, x.Attachment.ControllerNumber, x.Attachment.ControllerLocation, x.Attachment.ControllerVmbusId))
                    .OrderBy(d => d.ControllerNumber)
                    .ThenBy(d => d.ControllerLocation)
                    .ToList();
                return Response(caller, inventoryReady: true, details, disks);

            default:
                return Response(caller, inventoryReady: false, pool: null, []);
        }
    }

    private HandshakeResponse Response(CallerContext caller, bool inventoryReady, PoolDetails? pool, IReadOnlyList<AttachedDisk> disks) => new()
    {
        AgentVersion = AgentInfo.Version,
        HostName = host.HostName,
        HostFqdn = host.HostFqdn,
        CallerVmId = caller.VmId,
        VhdRootAvailable = vhdRoot.IsAvailable,
        InventoryReady = inventoryReady,
        Pool = pool,
        AttachedDisks = disks,
    };

    private static double ToGB(long bytes) => Math.Round(bytes / (double)PoolQuota.BytesPerGB, 2);
}
