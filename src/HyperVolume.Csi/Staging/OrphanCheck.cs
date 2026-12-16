using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>Timing of the orphan check: after <see cref="InitialDelay"/>, then every <see cref="Interval"/>.</summary>
public sealed record OrphanCheckOptions(TimeSpan InitialDelay, TimeSpan Interval)
{
    public static OrphanCheckOptions Default { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
}

/// <summary>
/// Node mode: the orphan report (design §7 "forgotten uncertain stages", §12; report only, owner decision). From the
/// readiness loop's cached handshake, every volume attached to this VM whose device isn't mounted anywhere and whose
/// lock isn't held is a candidate; each candidate is confirmed with <c>getVolume</c> asked after its mount and lock were
/// looked at (the agent answers <c>attachedToCaller</c> from a live VM listing), and only those still attached are
/// logged at Warning with the runbook, counted (<see cref="CsiMetrics"/>) and raised as a Node event. The confirmation
/// exists because the cached handshake can be up to 30 s old, and the agent's handshake itself up to its reconciler
/// interval (its attachedDisks come from the inventory): a volume unstaged and detached since then is no longer mounted
/// or locked, yet still listed (false orphans right after a pod was deleted, MicroK8s, rc.8 and rc.9, 2026-12-16).
/// A candidate the agent can't answer for skips the cycle (nothing reported, the gauge keeps its value). Never unstages
/// or detaches anything.
/// </summary>
public sealed class OrphanCheck(
    AgentHandshakeCache handshakes,
    IAgentClient agent,
    IBlockDeviceLocator locator,
    IMounter mounter,
    VolumeLocks locks,
    VolumeOperations operations,
    CsiMetrics metrics,
    OrphanCheckOptions options,
    TimeProvider time,
    ILogger<OrphanCheck> logger,
    NodeEvents? events = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(options.InitialDelay, time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(options.Interval, time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>One check. Returns the orphaned volume IDs, or null when the check couldn't run.</summary>
    public async Task<IReadOnlyList<string>?> RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!handshakes.IsReady || handshakes.Current is not { StorageId: { } storageGuid } current)
        {
            logger.LogDebug("Orphan check skipped: the agent isn't ready");
            return null;
        }

        MountTable? table = (await mounter.ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value as MountTable;
        var storageId = storageGuid.ToString("D");
        var candidates = new List<(string VolumeId, OrphanFacts Facts)>();
        foreach (var disk in current.AttachedDisks)
        {
            if (!AgentNames.IsValid(disk.Name) || disk.Name.Length > VolumeIds.MaxNameLength)
            {
                continue;
            }

            var volumeId = VolumeIds.Format(storageId, disk.Name);
            bool? mounted = null;
            if (table is not null && disk.ControllerVmbusId is { } vmbus)
            {
                mounted = locator.Locate(vmbus, disk.ControllerLocation).Value is BlockDevice device && table.Of(device.Number).Count > 0;
            }

            var facts = new OrphanFacts(mounted, operations.IsRunning(volumeId) || locks.IsHeld(volumeId), StillAttached: null);
            if (OrphanRules.IsCandidate(facts))
            {
                candidates.Add((volumeId, facts));
            }
        }

        if (candidates.Count == 0)
        {
            metrics.SetOrphans(0);
            logger.LogDebug("Orphan check: {Attached} attached, none orphaned", current.AttachedDisks.Count);
            return [];
        }

        // Confirm each candidate with getVolume, asked now, after its mount and lock were looked at: the agent answers
        // attachedToCaller from a live VM listing. A handshake won't do: its attachedDisks come from the agent's
        // inventory, refreshed every Reconciler:IntervalSeconds (10 s), and still listed a volume detached 7 s earlier
        // (rc.9 on MicroK8s, 2026-12-16).
        var confirmed = new List<(string VolumeId, AttachedDisk Disk, OrphanFacts Facts)>();
        foreach (var (volumeId, facts) in candidates)
        {
            var disk = current.AttachedDisks.First(d => VolumeIds.Format(storageId, d.Name) == volumeId);
            var result = await agent.GetVolumeAsync(disk.Name, storageId, cancellationToken).ConfigureAwait(false);
            bool stillAttached;
            switch (result.Value)
            {
                case VolumeInfoResponse info:
                    stillAttached = info.AttachedToCaller;
                    break;
                case AgentError { Code: ErrorCode.NotFound }:
                    stillAttached = false;
                    break;
                default:
                    logger.LogDebug("Orphan check skipped: volume {VolumeId} couldn't be confirmed ({Result}); checked again next time", volumeId, result.Value?.GetType().Name);
                    return null;
            }

            if (!OrphanRules.IsOrphan(facts with { StillAttached = stillAttached }))
            {
                logger.LogDebug("Orphan check: volume {VolumeId} is no longer attached to this VM; not an orphan", volumeId);
                continue;
            }

            confirmed.Add((volumeId, disk, facts));
        }

        var orphans = new List<string>();
        foreach (var (volumeId, disk, _) in confirmed)
        {
            orphans.Add(volumeId);
            metrics.OrphansReported.Add(1);
            events?.Report(NodeEventReasons.OrphanedVolume, volumeId,
                $"HyperVolume: volume {volumeId} is attached to this node (SCSI {disk.ControllerNumber}:{disk.ControllerLocation}) but nothing uses it: not mounted and not locked. Probably a stage kubelet forgot. Runbook 'Orphaned volume': confirm no pod uses it, then unstage it by hand and detach it on the host.");
            logger.LogWarning(
                "Volume {VolumeId} is attached to this VM (SCSI {Controller}:{Location}) but nothing uses it: not mounted and not locked. Probably a stage kubelet forgot (pod deleted while kubelet was down), or a disk attached on the host by hand. Runbook: confirm no pod uses it, then unstage it by hand (umount, blockdev --flushbufs, echo 1 > device/delete) and detach it on the host; nothing is done automatically",
                volumeId, disk.ControllerNumber, disk.ControllerLocation);
        }

        metrics.SetOrphans(orphans.Count);
        logger.LogDebug("Orphan check: {Attached} attached, {Orphans} orphaned", current.AttachedDisks.Count, orphans.Count);
        return orphans;
    }
}
