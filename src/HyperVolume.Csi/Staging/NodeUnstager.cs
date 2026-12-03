using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>
/// NodeUnstageVolume (design §7 steps 1–6): drives <see cref="NodeUnstageRules.Next"/> against the real observers and
/// actions (<c>getVolume</c>, the host mount view, the locator with its targeted rescan, the <c>O_EXCL</c> busy check,
/// flush + <c>device/delete</c> with the major:minor re-check, <c>detachVolume</c>) under the same operation table and
/// flock as NodeStage. The rules decide every step; this class only performs them and records what happened.
/// </summary>
public sealed class NodeUnstager(
    IAgentClient agent,
    IBlockDeviceLocator locator,
    IDeviceInspector inspector,
    IMounter mounter,
    DeviceTeardown teardown,
    VolumeOperations operations,
    TimeProvider time,
    ILogger<NodeUnstager> logger,
    DeviceWaitOptions? afterRescan = null)
{
    public const string Operation = "NodeUnstage";

    /// <summary>After the targeted rescan the kernel may take a moment to create the block device: look a little longer.</summary>
    public static DeviceWaitOptions DefaultAfterRescan { get; } = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250));

    /// <summary>A step loop that doesn't finish within this many steps is a rules bug: answer Internal rather than spin.</summary>
    private const int MaxSteps = 32;

    private readonly DeviceWaitOptions _afterRescan = afterRescan ?? DefaultAfterRescan;

    public async Task<CsiStatus> UnstageAsync(string volumeId, string stagingPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "volume_id is missing");
        }

        if (string.IsNullOrEmpty(stagingPath) || !Path.IsPathRooted(stagingPath))
        {
            return new CsiStatus(StatusCode.InvalidArgument, "staging_target_path is missing or not absolute");
        }

        var parsed = VolumeIds.Parse(volumeId).Value as ParsedVolumeId;
        var key = new VolumeOperationKey(Operation, stagingPath);
        var result = await operations.RunAsync(volumeId, key, () => RunAsync(volumeId, parsed, stagingPath), cancellationToken).ConfigureAwait(false);
        return result.Value switch
        {
            CsiStatus status => status,
            VolumeOperationAborted aborted => new CsiStatus(StatusCode.Aborted, aborted.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    private async Task<CsiStatus> RunAsync(string volumeId, ParsedVolumeId? volume, string stagingPath)
    {
        var ct = CancellationToken.None;
        var facts = new UnstageFacts { IdMalformed = volume is null };
        BlockDevice? device = null;
        for (var steps = 0; steps < MaxSteps; steps++)
        {
            switch (NodeUnstageRules.Next(facts).Value)
            {
                case UnstageFinish finish:
                    Log(volumeId, stagingPath, finish.Status);
                    return finish.Status;

                case UnstageObserve { What: UnstageObservation.GetVolume }:
                    facts = facts with { Volume = await agent.GetVolumeAsync(volume!.Name, volume.StorageId, ct).ConfigureAwait(false) };
                    break;

                case UnstageObserve { What: UnstageObservation.StagingMount }:
                    switch ((await mounter.ObserveStagingAsync(stagingPath, ct).ConfigureAwait(false)).Value)
                    {
                        case StagingObservation observed:
                            facts = facts with { Staging = observed };
                            break;
                        case MountTableUnavailable unavailable:
                            var status = new CsiStatus(StatusCode.Unavailable, $"the host mount table can't be read: {unavailable.Reason}");
                            Log(volumeId, stagingPath, status);
                            return status;
                    }

                    break;

                case UnstageObserve { What: UnstageObservation.LocateDevice }:
                {
                    var (vmbus, lun) = Placement(facts);
                    var located = facts.Rescanned
                        ? await locator.WaitForDeviceAsync(vmbus, lun, _afterRescan, time, ct).ConfigureAwait(false)
                        : locator.Locate(vmbus, lun);
                    switch (located.Value)
                    {
                        case BlockDevice found:
                            device = found;
                            facts = facts.WithLocation(found.ToRuleLocation());
                            break;
                        case DeviceNotLocated missing:
                            logger.LogInformation("NodeUnstage {VolumeId}: device not found ({Reason})", volumeId, missing.Reason);
                            facts = facts.WithLocation(missing.ToRuleLocation());
                            break;
                    }

                    break;
                }

                case UnstageObserve { What: UnstageObservation.BusyCheck }:
                    facts = facts with { BusyCheckPassed = inspector.CheckBusy(device!.DevicePath).Passed() };
                    break;

                case UnstagePerform { Action: UnstageAction.UnmountStaging }:
                    facts = (await mounter.UnmountAsync(stagingPath, ct).ConfigureAwait(false)).Value is MountFailed unmountFailed
                        ? facts with { ActionFailed = new UnstageActionFailure(UnstageAction.UnmountStaging, $"unmounting {stagingPath} failed: {unmountFailed.Reason}") }
                        : facts with { StagingUnmounted = true };
                    break;

                case UnstagePerform { Action: UnstageAction.Rescan }:
                {
                    var (vmbus, lun) = Placement(facts);
                    logger.LogInformation("NodeUnstage {VolumeId}: device for LUN {Lun} not found; rescanning it once", volumeId, lun);
                    facts = locator.Rescan(vmbus, lun).Value is RescanFailed rescanFailed
                        ? facts with { ActionFailed = new UnstageActionFailure(UnstageAction.Rescan, $"the targeted rescan failed: {rescanFailed.Reason}") }
                        : facts with { Rescanned = true };
                    break;
                }

                case UnstagePerform { Action: UnstageAction.FlushAndDeleteDevice }:
                    facts = await teardown.FlushAndDeleteAsync(device!, ct).ConfigureAwait(false) is { } problem
                        ? facts with { ActionFailed = new UnstageActionFailure(UnstageAction.FlushAndDeleteDevice, problem) }
                        : facts with { DeviceDeleted = true };
                    break;

                case UnstagePerform { Action: UnstageAction.Detach }:
                    facts = facts with { Detach = await agent.DetachVolumeAsync(volume!.Name, volume.StorageId, ct).ConfigureAwait(false) };
                    break;

                default:
                    throw new InvalidOperationException("An unstage step with no value.");
            }
        }

        var stuck = new CsiStatus(StatusCode.Internal, "NodeUnstage didn't finish (a bug in its rules); nothing more was done");
        Log(volumeId, stagingPath, stuck);
        return stuck;
    }

    /// <summary>The VMBus ID + LUN from <c>getVolume</c> (the rules only ask to locate when it gave both).</summary>
    private static (Guid VmbusId, int Lun) Placement(UnstageFacts facts)
    {
        ErrorMapping.TryGetReply(facts.Volume!.Value, out VolumeInfoResponse info, out _);
        return (info.ControllerVmbusId!.Value, info.ControllerLocation!.Value);
    }

    private void Log(string volumeId, string stagingPath, CsiStatus status)
    {
        if (status.IsOk)
        {
            logger.LogInformation("Unstaged volume {VolumeId} from {StagingPath}", volumeId, stagingPath);
        }
        else
        {
            logger.LogWarning("NodeUnstage {VolumeId} at {StagingPath}: {Code} {Message}", volumeId, stagingPath, status.Code, status.Message);
        }
    }
}
