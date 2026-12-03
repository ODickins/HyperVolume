using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>What NodeGetInfo reports.</summary>
public sealed record NodeInfo(string NodeId, string StorageId, long MaxVolumesPerNode);

public union NodeInfoResult(NodeInfo, CsiStatus);

/// <summary>
/// NodeGetInfo (design §5): waits up to <see cref="Wait"/> (60 s) for the readiness loop's handshake to be ready
/// (<c>inventoryReady</c>, a storage ID, <c>maxManagedVolumes</c>), then node ID = the VM ID, topology
/// <c>csi.hypervolume.io/storage</c> = the storage ID, <c>max_volumes_per_node</c> from <see cref="NodeInfoRules"/>.
/// Never a fresh handshake of its own: the readiness loop owns the cache (§10). Not ready in time → the last attempt's
/// failure mapped through <see cref="ErrorMapping"/> (NodeGetInfo column), or <c>Unavailable</c>.
/// </summary>
public sealed class NodeInfoProvider(AgentHandshakeCache cache, int headroom, ILogger<NodeInfoProvider> logger, TimeSpan? wait = null)
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(60);

    public TimeSpan Wait { get; } = wait ?? DefaultWait;

    public async Task<NodeInfoResult> GetAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Wait);
        while (true)
        {
            // Subscribe before looking, so a handshake recorded in between isn't missed.
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRecorded() => changed.TrySetResult();
            cache.Recorded += OnRecorded;
            try
            {
                if (TryAnswer() is { } answer)
                {
                    return answer;
                }

                try
                {
                    await changed.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return NotReady();
                }
            }
            finally
            {
                cache.Recorded -= OnRecorded;
            }
        }
    }

    private NodeInfoResult? TryAnswer()
    {
        if (!cache.IsReady || cache.Current is not { StorageId: { } storageId, MaxManagedVolumes: { } max } current)
        {
            return null;
        }

        switch (NodeInfoRules.MaxVolumesPerNode(max, current.ManagedAttachedCount ?? 0, headroom).Value)
        {
            case MaxVolumes { NoFreeSlots: true } volumes:
                logger.LogWarning(
                    "No free SCSI slots on this VM ({Max} usable, headroom {Headroom}); reporting max_volumes_per_node 1 so the {Attached} attached volume(s) can still be unstaged. Add a SCSI controller",
                    max, headroom, current.ManagedAttachedCount);
                return new NodeInfo(current.VmId.ToString("D"), storageId.ToString("D"), volumes.Value);
            case MaxVolumes volumes:
                return new NodeInfo(current.VmId.ToString("D"), storageId.ToString("D"), volumes.Value);
            case RegistrationRefused refused:
                logger.LogError("NodeGetInfo refused: {Reason}", refused.Status.Message);
                return refused.Status;
            default:
                throw new InvalidOperationException("A max-volumes decision with no value.");
        }
    }

    private CsiStatus NotReady()
    {
        var reason = cache.Readiness.Reason;
        if (cache.LastFailure is { } failure)
        {
            var mapped = ErrorMapping.Map(CsiRpc.NodeGetInfo, failure);
            return new CsiStatus(mapped.IsOk ? StatusCode.Unavailable : mapped.Code, $"the agent isn't ready after {Wait.TotalSeconds:0} s: {mapped.Message}");
        }

        return new CsiStatus(StatusCode.Unavailable, $"the agent isn't ready after {Wait.TotalSeconds:0} s: {reason}");
    }
}
