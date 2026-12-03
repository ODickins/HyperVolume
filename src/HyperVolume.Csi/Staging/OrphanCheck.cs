using System.Diagnostics.Metrics;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using HyperVolume.Csi.Services;
using k8s;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>The Node's <c>status.volumesInUse</c> (kubelet's unique volume names).</summary>
public sealed record VolumesInUse(IReadOnlySet<string> Names);

/// <summary>Not running in a Kubernetes pod (no service account): the orphan check can't run.</summary>
public sealed record NotInCluster(string Reason);

/// <summary>The Node couldn't be read this time.</summary>
public sealed record NodeLookupFailed(string Reason);

public union NodeVolumesResult(VolumesInUse, NotInCluster, NodeLookupFailed);

/// <summary>Reads this node's <c>status.volumesInUse</c>. A seam: tests fake the Kubernetes API.</summary>
public interface INodeVolumesSource
{
    Task<NodeVolumesResult> GetVolumesInUseAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="INodeVolumesSource"/> through the official KubernetesClient with the in-cluster config (the pod's service
/// account; RBAC <c>nodes get</c>, already in the node ServiceAccount's union, design §8). <c>NODE_NAME</c> comes from
/// the downward API (<c>--node-name</c> / <c>NODE_NAME</c>).
/// </summary>
public sealed class KubernetesNodeVolumes(string? nodeName) : INodeVolumesSource, IDisposable
{
    private readonly Lock _gate = new();
    private Kubernetes? _client;

    public async Task<NodeVolumesResult> GetVolumesInUseAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(nodeName))
        {
            return new NotInCluster("no node name (set NODE_NAME from the downward API, or --node-name)");
        }

        if (!KubernetesClientConfiguration.IsInCluster())
        {
            return new NotInCluster("not running in a Kubernetes pod (no service account token)");
        }

        try
        {
            var node = await Client().CoreV1.ReadNodeAsync(nodeName, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new VolumesInUse((node.Status?.VolumesInUse ?? []).ToHashSet(StringComparer.Ordinal));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new NodeLookupFailed($"reading Node {nodeName} failed: {ex.Message}");
        }
    }

    private Kubernetes Client()
    {
        lock (_gate)
        {
            return _client ??= new Kubernetes(KubernetesClientConfiguration.InClusterConfig());
        }
    }

    public void Dispose() => _client?.Dispose();
}

/// <summary>
/// The driver's metrics (System.Diagnostics.Metrics, meter <c>HyperVolume.Csi</c>). Nothing exports them yet: the
/// <c>/metrics</c> endpoint is M2 (Stage 10); a dotnet-counters / OpenTelemetry listener can read them meanwhile.
/// </summary>
public sealed class CsiMetrics : IDisposable
{
    public const string MeterName = "HyperVolume.Csi";

    private readonly Meter _meter = new(MeterName);
    private long _orphans;

    public CsiMetrics()
    {
        OrphansReported = _meter.CreateCounter<long>("hypervolume.csi.orphan_volumes.reported", description: "Orphaned volumes reported (one per volume per check)");
        _meter.CreateObservableGauge("hypervolume.csi.orphan_volumes", () => Interlocked.Read(ref _orphans), description: "Orphaned volumes found by the last check");
    }

    public Counter<long> OrphansReported { get; }

    public long CurrentOrphans => Interlocked.Read(ref _orphans);

    public void SetOrphans(long count) => Interlocked.Exchange(ref _orphans, count);

    public void Dispose() => _meter.Dispose();
}

/// <summary>Timing of the orphan check: after <see cref="InitialDelay"/>, then every <see cref="Interval"/>.</summary>
public sealed record OrphanCheckOptions(TimeSpan InitialDelay, TimeSpan Interval)
{
    public static OrphanCheckOptions Default { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
}

/// <summary>
/// Node mode: the orphan report (design §7 "forgotten uncertain stages", §12; report only, owner decision). From the
/// readiness loop's cached handshake, every volume attached to this VM whose device isn't mounted anywhere, whose
/// lock isn't held and that the Node's <c>status.volumesInUse</c> doesn't list is logged at Warning with the runbook
/// and counted (<see cref="CsiMetrics"/>). Never unstages or detaches anything. Outside a cluster it logs once that it is
/// disabled.
/// </summary>
public sealed class OrphanCheck(
    AgentHandshakeCache handshakes,
    INodeVolumesSource nodeVolumes,
    IBlockDeviceLocator locator,
    IMounter mounter,
    VolumeLocks locks,
    VolumeOperations operations,
    CsiMetrics metrics,
    OrphanCheckOptions options,
    TimeProvider time,
    ILogger<OrphanCheck> logger) : BackgroundService
{
    private bool _lookupFailing;

    /// <summary>Whether the check gave up for good (not in a cluster).</summary>
    public bool Disabled { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(options.InitialDelay, time, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
                if (Disabled)
                {
                    return;
                }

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

        IReadOnlySet<string> inUse;
        switch ((await nodeVolumes.GetVolumesInUseAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VolumesInUse found:
                inUse = found.Names;
                if (_lookupFailing)
                {
                    logger.LogInformation("Orphan check: the Node can be read again");
                    _lookupFailing = false;
                }

                break;
            case NotInCluster notInCluster:
                Disabled = true;
                logger.LogInformation("Orphan check disabled: {Reason}", notInCluster.Reason);
                return null;
            case NodeLookupFailed failed:
                if (!_lookupFailing)
                {
                    logger.LogWarning("Orphan check skipped: {Reason} (needs RBAC nodes get); retrying every {Interval}", failed.Reason, options.Interval);
                    _lookupFailing = true;
                }

                return null;
            default:
                throw new InvalidOperationException();
        }

        MountTable? table = (await mounter.ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value as MountTable;
        var storageId = storageGuid.ToString("D");
        var orphans = new List<string>();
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

            var facts = new OrphanFacts(
                mounted,
                operations.IsRunning(volumeId) || locks.IsHeld(volumeId),
                inUse.Contains(OrphanRules.VolumesInUseName(PluginInfo.Name, volumeId)));
            if (OrphanRules.IsOrphan(facts))
            {
                orphans.Add(volumeId);
                metrics.OrphansReported.Add(1);
                logger.LogWarning(
                    "Volume {VolumeId} is attached to this VM (SCSI {Controller}:{Location}) but nothing uses it: not mounted, not locked, not in the Node's volumesInUse. Probably a stage kubelet forgot (pod deleted while kubelet was down). Runbook: confirm no pod uses it, then unstage it by hand (umount, blockdev --flushbufs, echo 1 > device/delete) and detach it on the host; nothing is done automatically",
                    volumeId, disk.ControllerNumber, disk.ControllerLocation);
            }
        }

        metrics.SetOrphans(orphans.Count);
        logger.LogDebug("Orphan check: {Attached} attached, {Orphans} orphaned", current.AttachedDisks.Count, orphans.Count);
        return orphans;
    }
}
