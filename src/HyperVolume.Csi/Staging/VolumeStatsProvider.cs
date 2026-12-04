using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

public union VolumeStatsOutcome(FilesystemUsage, CsiStatus);

public sealed record VolumeHealthReport(IReadOnlyList<VolumeHealthEntry> Entries);

public union VolumeHealthOutcome(VolumeHealthReport, CsiStatus);

/// <summary>
/// NodeGetVolumeStats and NodeGetVolumeHealth (design §5, M2). Both only read: no lock, no agent call.
/// <list type="bullet">
/// <item>Stats: empty ID or path → <c>InvalidArgument</c>; malformed ID, a path that doesn't exist or isn't a mount point
/// (host view) → <c>NotFound</c>; else <c>statvfs</c> → bytes and inodes (<c>EIO</c>, a shut-down filesystem → <c>Internal</c>).</item>
/// <item>Health: empty ID → <c>InvalidArgument</c>; malformed → <c>NotFound</c>; the device from the publish or staging path's
/// mount when given, else from the readiness loop's <b>cached</b> handshake (VMBus ID + LUN → locator); facts →
/// <see cref="VolumeHealthRules"/>. Nothing known about the volume here → no entries (unknown is never adverse).</item>
/// </list>
/// </summary>
public sealed class VolumeStatsProvider(
    IMounter mounter, IVolumeHealthProbe probe, IBlockDeviceLocator locator, AgentHandshakeCache handshakes, ILogger<VolumeStatsProvider> logger)
{
    public async Task<VolumeStatsOutcome> GetStatsAsync(string volumeId, string volumePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id is missing");
        }

        if (string.IsNullOrEmpty(volumePath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_path is missing");
        }

        if (VolumeIds.Parse(volumeId).Value is not ParsedVolumeId)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't a volume this driver could have created");
        }

        if (!Path.IsPathRooted(volumePath) || !Directory.Exists(volumePath))
        {
            return new CsiStatus(StatusCode.NotFound, $"volume_path {volumePath} doesn't exist");
        }

        switch ((await mounter.IsMountPointAsync(volumePath, cancellationToken).ConfigureAwait(false)).Value)
        {
            case MountPoint:
                break;
            case NotAMountPoint:
                return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't mounted at {volumePath}");
            case MountTableUnavailable unavailable:
                return new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
        }

        return probe.Stat(volumePath).Value switch
        {
            FilesystemUsage usage => usage,
            FilesystemStatFailed { IsIoError: true } => new CsiStatus(StatusCode.Internal, $"the filesystem at {volumePath} returns I/O errors (see NodeGetVolumeHealth and the node's kernel log)"),
            FilesystemStatFailed failed => new CsiStatus(StatusCode.Internal, $"statvfs({volumePath}) failed: {failed.Reason}"),
            _ => throw new InvalidOperationException(),
        };
    }

    public async Task<VolumeHealthOutcome> GetHealthAsync(string volumeId, string publishPath, string stagingPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id is missing");
        }

        if (VolumeIds.Parse(volumeId).Value is not ParsedVolumeId volume)
        {
            return new CsiStatus(StatusCode.NotFound, $"volume {volumeId} isn't a volume this driver could have created");
        }

        if ((await mounter.ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value is not MountTable table)
        {
            return new CsiStatus(StatusCode.Unavailable, "the host mount table can't be read");
        }

        var cached = handshakes.Current;
        var disk = cached?.AttachedDisks.FirstOrDefault(d => d.Name == volume.Name);

        // The device: a given path's mount first (what the pod uses), else where the cached handshake places the volume.
        var mounts = new[] { publishPath, stagingPath }
            .Where(p => !string.IsNullOrEmpty(p) && Path.IsPathRooted(p))
            .Select(p => (Path: p, Mount: table.TopAt(HostPaths.Resolve(p))))
            .Where(m => m.Mount is { Device: not null })
            .ToList();
        DeviceNumber? device = mounts.Count > 0 ? mounts[0].Mount!.Device : null;
        bool? deviceExists = null;
        if (device is { } number)
        {
            deviceExists = probe.DeviceExists(number);
        }
        else if (disk is { ControllerVmbusId: { } vmbus, InCheckpointChain: false } && locator.Locate(vmbus, disk.ControllerLocation).Value is BlockDevice located)
        {
            device = located.Number;
            deviceExists = true;
        }

        var ioError = mounts.Any(m => probe.Stat(m.Path).Value is FilesystemStatFailed { IsIoError: true });
        var deviceMounts = device is { } d ? table.Of(d) : [];
        var facts = new VolumeHealthFacts(
            DeviceExists: deviceExists,
            FilesystemIoError: ioError,
            AllMountsReadOnly: deviceMounts.Count == 0 ? null : deviceMounts.All(m => !NodeExpandRules.IsReadWrite(new DeviceMount(m.Target, m.Options))),
            InCheckpointChain: disk?.InCheckpointChain == true,
            VolumeStorageId: volume.StorageId,
            NodeStorageId: device is null && disk is null ? null : cached?.StorageId?.ToString("D"));
        var entries = VolumeHealthRules.Evaluate(facts);
        if (entries.Count > 0)
        {
            logger.LogWarning("Volume {VolumeId} health: {Conditions}", volumeId, string.Join("; ", entries.Select(e => $"{e.Status} {e.Reason}")));
        }

        return new VolumeHealthReport(entries);
    }
}
