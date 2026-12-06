using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.O2cb;

public sealed record FormatSucceeded(string Uuid);

public sealed record FormatStageFailed(StageExit Exit, string Reason);

public union ClaimedFormatResult(FormatSucceeded, FormatStageFailed);

/// <summary>
/// The first format under a claim (plan 07 D7), shared by NodeStage (data volumes) and bring-up (the heartbeat volume):
/// blank checks on an O_EXCL fd → the signature decision → (wipe our own) → <c>renew {uuid}</c> → mkfs with renewals
/// every minute → checked flush → <c>done {uuid}</c>; a failed mkfs → checked flush → <c>abandon afterFailedMkfs</c>
/// (a failed flush: no abandon, the claim expires); a foreign signature → <c>abandon</c> + refuse. Never <c>-F</c>,
/// never over a signature that isn't ours.
/// </summary>
public sealed class ClaimedFormat(
    ISharedAgentClient agent, IDeviceInspector inspector, IOcfs2Operations operations, TimeProvider time, ILogger<ClaimedFormat> logger, TimeSpan? renewEvery = null)
{
    public static readonly TimeSpan DefaultRenewEvery = TimeSpan.FromSeconds(60);

    private readonly TimeSpan _renewEvery = renewEvery ?? DefaultRenewEvery;

    public async Task<ClaimedFormatResult> RunAsync(
        SharedVolumeRef volume, string storageId, SharedFormatClaim claim, string devicePath, long deviceSize, int slots, string clusterName, CancellationToken cancellationToken)
    {
        // The UUID this claim formats with: the one already recorded for it (the same claimant after a restart), else a
        // new one. The previous claim's UUID counts only when the agent sends it (that claim expired or was abandoned
        // after a failed mkfs).
        var generation = claim.Generation;
        var uuid = claim.Uuid ?? ClaimUuids.For(storageId, volume.Display, generation);
        var previous = claim.PreviousUuid;

        SignatureDecision decision;
        switch ((await inspector.InspectAsync(devicePath, deviceSize, Ocfs2Driver.FsType, cancellationToken).ConfigureAwait(false)).Value)
        {
            case DeviceBusy:
                return new FormatStageFailed(StageExit.Busy, $"device {devicePath} is in use (another process or a previous container's mkfs holds it)");
            case DeviceInspected inspected:
                using (inspected)
                {
                    var found = BlkidExport.Parse(inspected.Inputs.Blkid.Stdout).Value is BlkidProbe probe && probe.Values.TryGetValue("UUID", out var u) ? u : null;
                    decision = Ocfs2StageRules.Signature(FormatRules.Decide(inspected.Inputs), found, uuid, previous);
                }

                break;
            default:
                throw new InvalidOperationException();
        }

        switch (decision.Value)
        {
            case AbandonForeign foreign:
                var abandon = await agent.FormatAsync(volume, generation, SharedFormatAction.Abandon, null, afterFailedMkfs: false, storageId, CancellationToken.None).ConfigureAwait(false);
                if (!Ocfs2ErrorMapping.TryGet(abandon, out _, out var abandonFailure))
                {
                    logger.LogWarning("Volume {Volume}: abandoning the claim failed: {Failure}", volume.Display, Ocfs2ErrorMapping.Describe(abandonFailure));
                }

                return new FormatStageFailed(foreign.Exit, foreign.Reason);
            case RetryLater retry:
                return new FormatStageFailed(retry.Exit, retry.Reason);
            case WipeOwnAndFormat wipe:
                logger.LogWarning("Volume {Volume} on {Device}: {Reason}", volume.Display, devicePath, wipe.Reason);
                if ((await operations.WipeAsync(devicePath, cancellationToken).ConfigureAwait(false)).Value is OpFailed wipeFailed)
                {
                    return new FormatStageFailed(StageExit.DeviceUnreadable, $"wipefs -a {devicePath} failed: {wipeFailed.Reason}");
                }

                break;
        }

        // Record the intended UUID before mkfs: recovery compares signatures against it.
        var renew = await agent.FormatAsync(volume, generation, SharedFormatAction.Renew, uuid, afterFailedMkfs: false, storageId, cancellationToken).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(renew, out _, out var renewFailure))
        {
            return new FormatStageFailed(StageExit.ClaimLost, $"the format claim couldn't be renewed before mkfs: {Ocfs2ErrorMapping.Describe(renewFailure)}");
        }

        OpResult formatted;
        using (var renewals = new CancellationTokenSource())
        {
            var ticker = RenewWhileFormattingAsync(volume, storageId, generation, uuid, renewals.Token);
            try
            {
                formatted = await operations.FormatAsync(devicePath, volume.IsHeartbeat, slots, clusterName, uuid, Label(volume), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // The renewals stop whatever FormatAsync did (threw included) before the source is disposed.
                await renewals.CancelAsync().ConfigureAwait(false);
                await ticker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        if (formatted.Value is OpFailed failed)
        {
            if (failed.ShuttingDown)
            {
                return new FormatStageFailed(StageExit.ShuttingDown, failed.Reason);
            }

            if ((await inspector.FlushBuffersAsync(devicePath, CancellationToken.None).ConfigureAwait(false)).Value is FlushFailed flushFailed)
            {
                return new FormatStageFailed(StageExit.MkfsFailed,
                    $"mkfs.ocfs2 failed: {failed.Reason}; the flush afterwards failed too ({flushFailed.Reason}), so the claim isn't abandoned: it expires");
            }

            var afterMkfs = await agent.FormatAsync(volume, generation, SharedFormatAction.Abandon, null, afterFailedMkfs: true, storageId, CancellationToken.None).ConfigureAwait(false);
            if (!Ocfs2ErrorMapping.TryGet(afterMkfs, out _, out var afterFailure))
            {
                logger.LogWarning("Volume {Volume}: abandoning the claim after the failed mkfs failed: {Failure}", volume.Display, Ocfs2ErrorMapping.Describe(afterFailure));
            }

            return new FormatStageFailed(StageExit.MkfsFailed, $"mkfs.ocfs2 failed: {failed.Reason}");
        }

        if ((await inspector.FlushBuffersAsync(devicePath, CancellationToken.None).ConfigureAwait(false)).Value is FlushFailed notFlushed)
        {
            return new FormatStageFailed(StageExit.FlushFailed, $"mkfs.ocfs2 finished but the flush failed ({notFlushed.Reason}): not reporting done; the claim expires and a later stage formats again");
        }

        var done = await agent.FormatAsync(volume, generation, SharedFormatAction.Done, uuid, afterFailedMkfs: false, storageId, CancellationToken.None).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(done, out var reply, out var doneFailure))
        {
            return new FormatStageFailed(StageExit.ClaimLost, $"mkfs.ocfs2 finished but 'done' wasn't recorded: {Ocfs2ErrorMapping.Describe(doneFailure)}");
        }

        logger.LogInformation("Volume {Volume} formatted as OCFS2 on {Device} (UUID {Uuid})", volume.Display, devicePath, reply.FsUuid ?? uuid);
        return new FormatSucceeded(reply.FsUuid ?? uuid);
    }

    private async Task RenewWhileFormattingAsync(SharedVolumeRef volume, string storageId, long generation, string uuid, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(_renewEvery, time, cancellationToken).ConfigureAwait(false);
            var renewed = await agent.FormatAsync(volume, generation, SharedFormatAction.Renew, uuid, afterFailedMkfs: false, storageId, cancellationToken).ConfigureAwait(false);
            if (!Ocfs2ErrorMapping.TryGet(renewed, out _, out var failure))
            {
                logger.LogWarning("Volume {Volume}: renewing the format claim during mkfs failed: {Failure}", volume.Display, Ocfs2ErrorMapping.Describe(failure));
            }
        }
    }

    /// <summary>The OCFS2 label: at most 63 bytes; the volume name's tail.</summary>
    public static string Label(SharedVolumeRef volume) => volume.IsHeartbeat ? "o2hb" : volume.Name!.Length <= 63 ? volume.Name : volume.Name[^63..];
}
