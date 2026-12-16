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
/// lock isn't held is a candidate; candidates are confirmed by a fresh <c>handshake</c> taken after the mount and lock
/// were looked at, and only those it still lists as attached are logged at Warning with the runbook, counted
/// (<see cref="CsiMetrics"/>) and raised as a Node event. The confirmation exists because the cached handshake can be
/// up to 30 s old: a volume unstaged and detached since then is no longer mounted or locked, yet still listed (a false
/// orphan right after a pod was deleted, on a real cluster, 2026-12-16). Never unstages or detaches anything.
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

        // Confirm with a handshake taken now, after the mounts and locks were looked at.
        if ((await agent.HandshakeAsync(cancellationToken).ConfigureAwait(false)).Value is not HandshakeResponse { InventoryReady: true, StorageId: { } freshStorage } fresh)
        {
            logger.LogDebug("Orphan check skipped: the confirming handshake failed; {Count} candidate(s) are checked again next time", candidates.Count);
            return null;
        }

        var stillAttached = freshStorage == storageGuid
            ? fresh.AttachedDisks.Where(d => AgentNames.IsValid(d.Name)).Select(d => VolumeIds.Format(storageId, d.Name)).ToHashSet(StringComparer.Ordinal)
            : [];
        var orphans = new List<string>();
        foreach (var (volumeId, facts) in candidates)
        {
            if (!OrphanRules.IsOrphan(facts with { StillAttached = stillAttached.Contains(volumeId) }))
            {
                logger.LogDebug("Orphan check: volume {VolumeId} was detached since the cached handshake; not an orphan", volumeId);
                continue;
            }

            var disk = fresh.AttachedDisks.First(d => AgentNames.IsValid(d.Name) && VolumeIds.Format(storageId, d.Name) == volumeId);
            orphans.Add(volumeId);
            metrics.OrphansReported.Add(1);
            events?.Report(NodeEventReasons.OrphanedVolume, volumeId,
                $"HyperVolume: volume {volumeId} is attached to this node (SCSI {disk.ControllerNumber}:{disk.ControllerLocation}) but nothing uses it: not mounted and not locked. Probably a stage kubelet forgot. Runbook 'Orphaned volume': confirm no pod uses it, then unstage it by hand and detach it on the host.");
            logger.LogWarning(
                "Volume {VolumeId} is attached to this VM (SCSI {Controller}:{Location}) but nothing uses it: not mounted and not locked. Probably a stage kubelet forgot (pod deleted while kubelet was down), or a disk attached on the host by hand. Runbook: confirm no pod uses it, then unstage it by hand (umount, blockdev --flushbufs, echo 1 > device/delete) and detach it on the host; nothing is done automatically",
                volumeId, disk.ControllerNumber, disk.ControllerLocation);
        }

        metrics.SetOrphans(orphans.Count);
        logger.LogDebug("Orphan check: {Attached} attached, {Orphans} orphaned", fresh.AttachedDisks.Count, orphans.Count);
        return orphans;
    }
}
