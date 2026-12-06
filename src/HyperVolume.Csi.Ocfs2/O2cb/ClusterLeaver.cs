using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.Rules;

namespace HyperVolume.Csi.Ocfs2.O2cb;

public sealed record LeftCluster(string Detail);

public sealed record StayedInCluster(string Reason);

public sealed record LeaveRefused(string Reason);

public union LeaveOutcome(LeftCluster, StayedInCluster, LeaveRefused);

/// <summary>
/// Leaving the OCFS2 cluster (plan 07 D11a), decided without the Kubernetes API: refuse while any OCFS2 volume is
/// mounted in any mount namespace → stop the heartbeat region and unregister in configfs (rmdir region, nodes, cluster:
/// no cluster.conf needed) → remove the shutdown unit and script (skipped while the host shuts down: the unit runs
/// itself) → detach the heartbeat volume through the agent (if it can't be reached the disk stays attached, harmlessly).
/// A failed rmdir (EBUSY: a DLM domain still uses the region) refuses the leave; nothing is ever forced. The caller holds
/// the node lock.
/// </summary>
public sealed class ClusterLeaver(
    IMountScanner scanner, IConfigfs configfs, INodeHost host, ISharedAgentClient agent, IOcfs2Events? events, ILogger<ClusterLeaver> logger)
{
    /// <param name="clusterName">The cluster record's name; null = unknown.</param>
    /// <param name="singleClusterFallback">
    /// With the name unknown: true (<c>--mode leave</c>, an administrator's command) tears down the single cluster in
    /// configfs (none or several → nothing); false (the shutdown leave) refuses, since the cluster there may be foreign.
    /// </param>
    public async Task<LeaveOutcome> LeaveAsync(string? clusterName, string? storageId, CancellationToken cancellationToken, bool singleClusterFallback = true)
    {
        if (LeaveRules.Decide(scanner.Scan()).Value is StayInCluster stay)
        {
            logger.LogInformation("Not leaving the OCFS2 cluster: {Reason}", stay.Reason);
            return new StayedInCluster(stay.Reason);
        }

        if (clusterName is null && !singleClusterFallback)
        {
            const string unknown = "this process never read the cluster record, so it doesn't know which OCFS2 cluster is its own: nothing torn down, the heartbeat volume stays attached";
            logger.LogWarning("Not leaving the OCFS2 cluster: {Reason}", unknown);
            return new LeaveRefused(unknown);
        }

        var snapshot = configfs.Read();
        if (clusterName is null)
        {
            if (snapshot.Clusters.Count > 1)
            {
                var names = string.Join(", ", snapshot.Clusters.Select(c => c.Name));
                events?.Report(Ocfs2EventReasons.Leave, $"OCFS2 leave refused: the cluster name isn't known and configfs holds several clusters ({names})");
                return new LeaveRefused($"the cluster name isn't known and configfs holds several clusters ({names}); nothing torn down");
            }

            clusterName = snapshot.Clusters.FirstOrDefault()?.Name ?? "(none)";
        }

        if (snapshot.Clusters.FirstOrDefault(c => c.Name != clusterName) is { } foreign)
        {
            logger.LogWarning("The kernel runs OCFS2 cluster {Foreign}, not {Ours}: left alone", foreign.Name, clusterName);
        }

        if (snapshot.Clusters.FirstOrDefault(c => c.Name == clusterName) is { } ours)
        {
            foreach (var path in LeaveRules.TeardownOrder(ours))
            {
                if (configfs.Rmdir(path).Value is ConfigfsFailed failed)
                {
                    var reason = failed.IsBusy
                        ? $"{failed.Reason}: the kernel still uses it (an OCFS2 mount surviving in another namespace?); leave refused, nothing forced"
                        : $"{failed.Reason}; leave refused";
                    events?.Report(Ocfs2EventReasons.Leave, "OCFS2 leave refused: " + reason);
                    return new LeaveRefused(reason);
                }
            }
        }

        // Re-check: never detach the heartbeat disk while any region of ours is still active.
        var after = configfs.Read();
        var regionActive = after.Clusters.Any(c => c.HasActiveRegion); // any cluster's region: never detach while one runs

        if (await host.IsSystemStoppingAsync(cancellationToken).ConfigureAwait(false))
        {
            logger.LogInformation("The host is shutting down: the shutdown unit stays (it runs itself)");
        }
        else if ((await host.RemoveShutdownUnitAsync(cancellationToken).ConfigureAwait(false)).Value is HostStepFailed unit)
        {
            logger.LogWarning("The OCFS2 shutdown unit couldn't be removed: {Reason} (a left-behind unit is a no-op without OCFS2 mounts; runbook)", unit.Reason);
        }

        string detail;
        if (regionActive)
        {
            detail = "a heartbeat region is still active: the heartbeat volume stays attached";
        }
        else if (storageId is null)
        {
            detail = "the agent's storage ID isn't known: the heartbeat volume stays attached (harmless; released when the VM next goes off)";
        }
        else
        {
            var detached = await agent.DetachAsync(SharedVolumeRef.Heartbeat, storageId, cancellationToken).ConfigureAwait(false);
            if (Ocfs2ErrorMapping.TryGet(detached, out _, out var failure))
            {
                detail = "heartbeat volume detached";
            }
            else if (Ocfs2ErrorMapping.Is(failure, HyperVolume.Protocol.ErrorCode.NotReady))
            {
                // The agent may not release holder leases yet (e.g. just after it restarted): it removes the disk where it
                // can and keeps the lease. Harmless: nothing reads the heartbeat volume any more; the lease goes later.
                detail = $"the agent can't fully release the heartbeat volume yet ({Ocfs2ErrorMapping.Describe(failure)}): the disk may stay attached and its holder lease stays until the agent releases it, harmlessly (no heartbeat thread reads it)";
            }
            else
            {
                detail = $"the heartbeat volume couldn't be detached ({Ocfs2ErrorMapping.Describe(failure)}): it stays attached, harmlessly (no heartbeat thread reads it; released when the VM next goes off)";
            }
        }

        logger.LogInformation("Left the OCFS2 cluster {Cluster}: {Detail}", clusterName, detail);
        events?.Report(Ocfs2EventReasons.Leave, $"This node left the OCFS2 cluster {clusterName}: {detail}", warning: false);
        return new LeftCluster(detail);
    }
}
