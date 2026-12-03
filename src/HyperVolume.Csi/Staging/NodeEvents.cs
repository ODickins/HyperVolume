using System.Collections.Concurrent;
using System.Threading.Channels;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Protocol;
using k8s;
using k8s.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>The reasons the driver emits events for on its Node (design §12): a bounded set (also the metric's label).</summary>
public static class NodeEventReasons
{
    public const string OrphanedVolume = "OrphanedVolume";
    public const string StorageIdChanged = "StorageIdChanged";
    public const string CheckpointWarning = "CheckpointWarning";
    public const string AgentWarning = "AgentWarning";
    public const string SelfCheckFailed = "SelfCheckFailed";
    public const string NoFreeScsiSlots = "NoFreeScsiSlots";
}

/// <summary>One Warning event on this node's Node object.</summary>
public sealed record NodeEvent(string Reason, string Message);

public sealed record NodeEventSent;

/// <summary>Not in a cluster, or no node name: events can't be sent (logged once).</summary>
public sealed record NodeEventsDisabled(string Reason);

public sealed record NodeEventFailed(string Reason);

public union NodeEventResult(NodeEventSent, NodeEventsDisabled, NodeEventFailed);

/// <summary>Sends one event. A seam: tests record them.</summary>
public interface INodeEventSink
{
    Task<NodeEventResult> SendAsync(NodeEvent nodeEvent, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>Event throttling: one per condition per <see cref="Throttle"/>.</summary>
public sealed record NodeEventOptions(TimeSpan Throttle)
{
    public static NodeEventOptions Default { get; } = new(TimeSpan.FromMinutes(30));
}

/// <summary>
/// The driver's events on its Node (design §12): orphans, storage-ID change, checkpoint (and other handshake) warnings,
/// self-check failures, SCSI-slot exhaustion. <see cref="Report"/> is cheap and synchronous: it throttles (one event per
/// reason + condition key per <see cref="NodeEventOptions.Throttle"/>), counts the event in <see cref="CsiMetrics"/>, and
/// queues it; a background loop sends the queue through <see cref="INodeEventSink"/>. Events are best effort: a failed send
/// is logged (once until one succeeds again) and dropped; the log already carries every finding.
/// </summary>
public sealed class NodeEvents(INodeEventSink sink, CsiMetrics metrics, NodeEventOptions options, TimeProvider time, ILogger<NodeEvents> logger)
    : BackgroundService
{
    private readonly Channel<NodeEvent> _queue = Channel.CreateBounded<NodeEvent>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentDictionary<(string Reason, string Key), DateTimeOffset> _last = new();
    private bool _disabledLogged;
    private bool _failing;

    /// <summary>Events handed to the sink (tests).</summary>
    public long Sent => Interlocked.Read(ref _sent);

    private long _sent;

    /// <summary>Queues an event unless the same reason + <paramref name="key"/> was reported within the throttle window. True when queued.</summary>
    /// <param name="key">What makes this condition distinct within its reason (a volume ID, a warning code), or "".</param>
    public bool Report(string reason, string key, string message)
    {
        var now = time.GetUtcNow();
        var id = (reason, key);
        while (true)
        {
            if (_last.TryGetValue(id, out var last))
            {
                if (now - last < options.Throttle || !_last.TryUpdate(id, now, last))
                {
                    return false;
                }
            }
            else if (!_last.TryAdd(id, now))
            {
                continue;
            }

            break;
        }

        metrics.RecordNodeEvent(reason);
        _queue.Writer.TryWrite(new NodeEvent(reason, message));
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var nodeEvent in _queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                switch ((await sink.SendAsync(nodeEvent, time.GetUtcNow(), stoppingToken).ConfigureAwait(false)).Value)
                {
                    case NodeEventSent:
                        Interlocked.Increment(ref _sent);
                        if (_failing)
                        {
                            logger.LogInformation("Node events can be sent again");
                            _failing = false;
                        }

                        break;
                    case NodeEventsDisabled disabled when !_disabledLogged:
                        _disabledLogged = true;
                        logger.LogInformation("Node events disabled: {Reason} (findings are still logged)", disabled.Reason);
                        break;
                    case NodeEventFailed failed when !_failing:
                        _failing = true;
                        logger.LogWarning("A Node event couldn't be sent: {Reason} (needs RBAC events create); findings are still logged", failed.Reason);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}

/// <summary>
/// <see cref="INodeEventSink"/> through the official KubernetesClient with the in-cluster config: a core/v1 Warning
/// <c>Event</c> in <c>default</c> (where Node events live, as kubelet's do), involving the Node (its UID read once with
/// <c>nodes get</c>), source/reporting component <c>csi.hypervolume.io</c>. RBAC: <c>events create</c> (node ServiceAccount).
/// </summary>
public sealed class KubernetesNodeEvents(string? nodeName) : INodeEventSink, IDisposable
{
    public const string Component = "csi.hypervolume.io";
    public const string EventNamespace = "default";

    private readonly Lock _gate = new();
    private Kubernetes? _client;
    private string? _nodeUid;

    public async Task<NodeEventResult> SendAsync(NodeEvent nodeEvent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(nodeName))
        {
            return new NodeEventsDisabled("no node name (set NODE_NAME from the downward API, or --node-name)");
        }

        if (!KubernetesClientConfiguration.IsInCluster())
        {
            return new NodeEventsDisabled("not running in a Kubernetes pod (no service account token)");
        }

        try
        {
            var client = Client();
            _nodeUid ??= (await client.CoreV1.ReadNodeAsync(nodeName, cancellationToken: cancellationToken).ConfigureAwait(false)).Metadata?.Uid;
            await client.CoreV1.CreateNamespacedEventAsync(Build(nodeName, _nodeUid, nodeEvent, now), EventNamespace, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new NodeEventSent();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new NodeEventFailed(ex.Message);
        }
    }

    /// <summary>The Event object (pure; tested).</summary>
    public static Corev1Event Build(string nodeName, string? nodeUid, NodeEvent nodeEvent, DateTimeOffset now) => new()
    {
        Metadata = new V1ObjectMeta { GenerateName = $"{nodeName}.hypervolume.", NamespaceProperty = EventNamespace },
        InvolvedObject = new V1ObjectReference { ApiVersion = "v1", Kind = "Node", Name = nodeName, Uid = nodeUid },
        Reason = nodeEvent.Reason,
        Message = nodeEvent.Message.Length > 1024 ? nodeEvent.Message[..1021] + "..." : nodeEvent.Message,
        Type = "Warning",
        Source = new V1EventSource { Component = Component, Host = nodeName },
        ReportingComponent = Component,
        ReportingInstance = nodeName,
        FirstTimestamp = now.UtcDateTime,
        LastTimestamp = now.UtcDateTime,
        Count = 1,
    };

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
/// Turns what each readiness-loop handshake shows into Node events and log lines (design §12): a storage-ID change
/// (Warning log on the transition; event; <c>/readyz</c> fails through <see cref="NodeReadiness"/>), handshake warnings
/// (checkpoints enabled or present on this VM, another agent's config or storage ID out of sync), and no free SCSI slots.
/// Never acts on any of them.
/// </summary>
public sealed class NodeConditionWatcher(AgentHandshakeCache handshakes, NodeEvents events, ILogger<NodeConditionWatcher> logger) : IHostedService
{
    private readonly Lock _gate = new();
    private StorageIdChange? _loggedChange;
    private readonly HashSet<HandshakeWarningCode> _loggedWarnings = [];

    public Task StartAsync(CancellationToken cancellationToken)
    {
        handshakes.Recorded += OnRecorded;
        OnRecorded(); // the readiness loop may already have recorded its first handshake
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        handshakes.Recorded -= OnRecorded;
        return Task.CompletedTask;
    }

    /// <summary>Checks the cache now (the readiness loop calls this after every handshake through <see cref="AgentHandshakeCache.Recorded"/>).</summary>
    public void OnRecorded()
    {
        if (handshakes.Current is not { } current)
        {
            return;
        }

        lock (_gate)
        {
            CheckStorageId();
            CheckWarnings(current);
            CheckSlots(current);
        }
    }

    private void CheckStorageId()
    {
        var change = handshakes.StorageIdChange;
        if (change is not null && change != _loggedChange)
        {
            logger.LogWarning(
                "This node's storage ID changed from {Original} to {Current}: volumes on the old storage can't be unstaged here (they stay attached) and the node's topology label is stale. Runbook 'Storage-ID change': cordon, relabel csi.hypervolume.io/storage, delete this plugin pod, uncordon",
                change.Original, change.Current);
        }

        _loggedChange = change;
        if (change is not null)
        {
            events.Report(NodeEventReasons.StorageIdChanged, change.Current.ToString("D"),
                $"HyperVolume: this node's storage ID changed from {change.Original:D} to {change.Current:D}. Volumes on the old storage can't be unstaged here; the node's csi.hypervolume.io/storage label is stale. Follow the runbook's 'Storage-ID change' (cordon, relabel, delete the plugin pod, uncordon).");
        }
    }

    private void CheckWarnings(CachedHandshake current)
    {
        foreach (var warning in current.Warnings)
        {
            var code = Rules.ErrorMapping.WireName(warning.Code);
            if (_loggedWarnings.Add(warning.Code))
            {
                logger.LogWarning("The agent warns about this VM: {Code}: {Message}", code, warning.Message);
            }

            var reason = warning.Code is HandshakeWarningCode.CheckpointsEnabled or HandshakeWarningCode.HasCheckpoints
                ? NodeEventReasons.CheckpointWarning
                : NodeEventReasons.AgentWarning;
            var advice = warning.Code switch
            {
                HandshakeWarningCode.CheckpointsEnabled => " Disable checkpoints on this VM (Set-VM -CheckpointType Disabled) and exclude it from VM-level backups.",
                HandshakeWarningCode.HasCheckpoints => " Attaching volumes is refused until the checkpoints are merged or deleted.",
                _ => "",
            };
            events.Report(reason, code, $"HyperVolume agent: {code}: {warning.Message}{advice}");
        }

        _loggedWarnings.IntersectWith(current.Warnings.Select(w => w.Code));
    }

    private void CheckSlots(CachedHandshake current)
    {
        if (current.Handshake.ScsiFreeSlots is <= 0)
        {
            events.Report(NodeEventReasons.NoFreeScsiSlots, "",
                $"HyperVolume: no free SCSI slots on this VM ({current.ManagedAttachedCount} HyperVolume disk(s) attached, {current.Handshake.ScsiControllerCount} SCSI controller(s)); new volumes can't be attached here. Add a SCSI controller to the VM.");
        }
    }
}
