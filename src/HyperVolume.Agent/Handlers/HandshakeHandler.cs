using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Tells the calling VM which pool it belongs to and which managed disks it has, or why it is refused.
/// Everything is keyed on the caller VM ID from the socket, never on anything in the request.
/// </summary>
public sealed class HandshakeHandler(
    IVhdRootState vhdRoot,
    IVolumeInventory inventory,
    PoolFolders poolFolders,
    HostIdentity host,
    IClusterConfigState clusterConfig,
    IHostSyncState hostSync)
{
    /// <summary>
    /// The handshake for an authorised caller (<see cref="CallerContext.AuthorisedPool"/> set by the dispatcher). Fails
    /// closed: an unauthorised context gets an error and no host, pool or disk details.
    /// </summary>
    public AgentResponse Handle(HandshakeRequest request, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (caller.AuthorisedPool is null)
        {
            return new ErrorResponse { Code = ErrorCode.InternalError, Message = "The request was not authorised." };
        }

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
                return Refused(refused, caller);

            case PoolAssigned { Pool: var changed } when !caller.IsAuthorisedFor(changed.Name):
                return new ErrorResponse { Code = ErrorCode.NotReady, Message = "This VM's pool assignment changed during the request; retry." };

            case PoolAssigned { Pool: var pool }:
                // First use of the pool: create its folder (only while the VHDX root is available). Once seen, a
                // keep-alive handshake doesn't stat the CSV again.
                poolFolders.EnsureSeen(pool);
                var usage = snapshot.Pools.GetValueOrDefault(pool.Name) ?? PoolUsage.Empty(pool.Name);
                var details = new PoolDetails(pool.Name, pool.QuotaGB, ToGB(usage.VirtualBytes));

                // Only the caller's own disks, and only from its own pool.
                var disks = snapshot.AttachedTo(caller.VmId)
                    .Where(x => x.Volume.Pool == pool.Name)
                    .Select(x => new AttachedDisk(
                        x.Volume.Pool,
                        x.Volume.Name,
                        x.Attachment.ControllerNumber,
                        x.Attachment.ControllerLocation,
                        x.Attachment.ControllerVmbusId,
                        VolumeFiles.FileNameOf(x.Attachment.Path),
                        x.Attachment.InCheckpointChain))
                    .OrderBy(d => d.ControllerNumber)
                    .ThenBy(d => d.ControllerLocation)
                    .ToList();
                // Every HyperVolume disk on the caller takes a slot, whatever its pool.
                var managed = snapshot.AttachedTo(caller.VmId).Count();
                return Response(caller, inventoryReady: true, details, disks) with
                {
                    ScsiControllerCount = vm.Scsi?.ControllerCount,
                    ScsiFreeSlots = vm.Scsi?.FreeSlots,
                    ManagedAttachedCount = managed,
                    MaxManagedVolumes = vm.Scsi is { } scsi ? managed + scsi.FreeSlots : null,
                    Warnings = [.. Warnings(vm), .. HostWarnings(snapshot), .. SyncWarnings(hostSync.Current)],
                };

            default:
                return Response(caller, inventoryReady: false, pool: null, []);
        }
    }

    /// <summary>
    /// The refusal for a VM without a pool. Reads nothing: built only from <paramref name="refused"/>. It is answered
    /// before any key check, so it says no more than necessary: the reason code, but no host name and no pool or tag
    /// details (<see cref="RefusalMessage"/>); the reconciler logs the details for the administrator.
    /// </summary>
    public HandshakeRefusedResponse Refused(PoolRefused refused, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(refused);
        ArgumentNullException.ThrowIfNull(caller);
        return new HandshakeRefusedResponse
        {
            AgentVersion = AgentInfo.Version,
            CallerVmId = caller.VmId,
            Reason = refused.Reason,
            Message = RefusalMessage,
        };
    }

    /// <summary>What a refused VM is told (handshake or any other request): nothing about pools, tags or the host.</summary>
    public const string RefusalMessage =
        "This VM is not assigned to a HyperVolume pool, so its requests are refused (see 'reason'). An administrator can find the details in the agent log on its Hyper-V host.";

    private HandshakeResponse Response(CallerContext caller, bool inventoryReady, PoolDetails? pool, IReadOnlyList<AttachedDisk> disks) => new()
    {
        AgentVersion = AgentInfo.Version,
        HostName = host.HostName,
        CallerVmId = caller.VmId,
        InventoryReady = inventoryReady,
        Pool = pool,
        AttachedDisks = disks,
        Warnings = SyncWarnings(hostSync.Current),
        StorageId = vhdRoot.StorageId,
        ClusterConfig = clusterConfig.Current.ToProtocol(),
    };

    /// <summary>
    /// Other live hosts on a different cluster.json or a different storage ID (from their <c>_hosts</c> files). The
    /// messages are generic: other hosts' names, hashes and storage IDs are for the agent log (<see cref="HostStatusService"/>
    /// logs them), never for a VM.
    /// </summary>
    internal static IReadOnlyList<HandshakeWarning> SyncWarnings(HostSyncFindings findings)
    {
        var warnings = new List<HandshakeWarning>();
        if (findings.OutOfSync.Count > 0)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.ConfigOutOfSync, ConfigOutOfSyncMessage));
        }

        if (findings.StorageIdMismatches.Count > 0)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.StorageIdMismatch, StorageIdMismatchMessage));
        }

        return warnings;
    }

    /// <summary>This host can't list its VMs: the inventory is the last good one, republished by hold-only cycles.</summary>
    internal static IReadOnlyList<HandshakeWarning> HostWarnings(VolumeInventorySnapshot snapshot) =>
        snapshot.HyperVUnavailableSince is null ? [] : [new HandshakeWarning(HandshakeWarningCode.HyperVUnavailable, HyperVUnavailableMessage)];

    public const string HyperVUnavailableMessage =
        "Hyper-V on this VM's host isn't answering, so volumes can't be attached or detached here until it does. The agent keeps holding this host's volumes meanwhile. An administrator should check the agent log on the Hyper-V host (and restart the Hyper-V Virtual Machine Management service if it is stuck).";

    public const string ConfigOutOfSyncMessage =
        "Another Hyper-V host using this storage applied different HyperVolume cluster settings (cluster.json). An administrator should check the agent log on this VM's Hyper-V host, which names the hosts.";

    public const string StorageIdMismatchMessage =
        "Another Hyper-V host reports a different storage ID for this HyperVolume storage: hosts may be looking at different copies of it. An administrator should check the agent log on this VM's Hyper-V host, which names the hosts.";

    /// <summary>Checkpoint conditions on the calling VM, from the latest inventory.</summary>
    internal static IReadOnlyList<HandshakeWarning> Warnings(VmSnapshot vm)
    {
        var warnings = new List<HandshakeWarning>();
        if (vm.Checkpoints is not { } checkpoints)
        {
            AddStopActionWarning(vm, warnings);
            return warnings;
        }

        if (checkpoints.Type != CheckpointType.Disabled)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.CheckpointsEnabled,
                $"VM {vm.VmName}'s checkpoint type is {checkpoints.Type}. A checkpoint (including a backup's recovery checkpoint) chains HyperVolume disks and blocks volume operations until merged. On the host: Set-VM -Name '{vm.VmName}' -CheckpointType Disabled"));
        }

        if (checkpoints.Count > 0)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.HasCheckpoints,
                $"VM {vm.VmName} has {checkpoints.Count} checkpoint(s); attaching volumes is refused until they are merged or deleted."));
        }

        AddStopActionWarning(vm, warnings);
        return warnings;
    }

    /// <summary>The VM's automatic stop action is Save (B4 (b)): a host shutdown saves it with its volumes' state in memory.</summary>
    private static void AddStopActionWarning(VmSnapshot vm, List<HandshakeWarning> warnings)
    {
        if (vm.StopAction == VmAutomaticStopAction.Save)
        {
            warnings.Add(new HandshakeWarning(HandshakeWarningCode.VmAutomaticStopSaves,
                $"VM {vm.VmName}'s automatic stop action is Save: a host shutdown saves it with its volumes' state in memory, and its volumes stay held until it is resumed or turned off. Node VMs should shut down cleanly. Hyper-V changes the stop action only while the VM is off: drain this node, shut the VM down, run Set-VM -Name '{vm.VmName}' -AutomaticStopAction ShutDown on the host, then start it and uncordon the node."));
        }
    }

    private static double ToGB(long bytes) => Math.Round(bytes / (double)PoolQuota.BytesPerGB, 2);
}
