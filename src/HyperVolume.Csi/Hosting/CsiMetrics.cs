using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace HyperVolume.Csi.Hosting;

/// <summary>
/// The driver's metrics (System.Diagnostics.Metrics, meter <c>HyperVolume.Csi</c>), exported in Prometheus text format
/// on <c>/metrics</c> (<see cref="PrometheusExporter"/>). <b>Labels are bounded sets only</b>: CSI method names, gRPC status
/// codes, agent request types and result codes, handshake warning codes, event reasons. Never a volume name or ID, a node
/// or host name, a path or a key. Node-mode state gauges (readiness, pool, SCSI slots) come from
/// <c>Staging/NodeStateMetrics</c> on the same meter name.
/// </summary>
public sealed class CsiMetrics : IDisposable
{
    public const string MeterName = "HyperVolume.Csi";

    private readonly Meter _meter;
    private readonly Histogram<double> _rpcDuration;
    private readonly Histogram<double> _agentDuration;
    private readonly Counter<long> _nodeEvents;
    private long _orphans;

    /// <summary>Unscoped (tests).</summary>
    public CsiMetrics()
        : this(null)
    {
    }

    /// <param name="meters">The host's factory: the meter is then scoped to this driver (its exporter reads only its own).</param>
    public CsiMetrics(IMeterFactory? meters)
    {
        _meter = meters?.Create(MeterName) ?? new Meter(MeterName);
        _rpcDuration = _meter.CreateHistogram<double>("hypervolume.csi.rpc.duration", "s", "CSI calls served, by method and gRPC status code");
        _agentDuration = _meter.CreateHistogram<double>(
            "hypervolume.csi.agent.request.duration", "s", "Agent requests, by request type and result (ok, the agent's error code, or a client-side failure)");
        OrphansReported = _meter.CreateCounter<long>("hypervolume.csi.orphan_volumes.reported", description: "Orphaned volumes reported (one per volume per check)");
        _meter.CreateObservableGauge("hypervolume.csi.orphan_volumes", () => Interlocked.Read(ref _orphans), description: "Orphaned volumes found by the last check");
        _nodeEvents = _meter.CreateCounter<long>("hypervolume.csi.node_events", description: "Kubernetes events the driver emitted (on its Node, or on a volume's PVC), by reason");
    }

    public Counter<long> OrphansReported { get; }

    public long CurrentOrphans => Interlocked.Read(ref _orphans);

    public void SetOrphans(long count) => Interlocked.Exchange(ref _orphans, count);

    /// <param name="method">The CSI method's name (the last segment of the gRPC path).</param>
    public void RecordRpc(string method, string code, TimeSpan elapsed) =>
        _rpcDuration.Record(elapsed.TotalSeconds, new TagList { { "method", method }, { "code", code } });

    /// <param name="request">The agent request's wire type (<c>attachVolume</c>, …).</param>
    /// <param name="result"><c>ok</c>, an agent error code, or <c>unauthorized</c>, <c>keyUnavailable</c>, <c>unreachable</c>,
    /// <c>connectionLost</c>, <c>badReply</c>, <c>timeout</c>, <c>handshakeRefused</c>.</param>
    public void RecordAgentRequest(string request, string result, TimeSpan elapsed) =>
        _agentDuration.Record(elapsed.TotalSeconds, new TagList { { "request", request }, { "result", result } });

    public void RecordNodeEvent(string reason) => _nodeEvents.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Dispose()
    {
        // A factory-created meter belongs to the factory, which disposes it.
        if (_meter.Scope is null)
        {
            _meter.Dispose();
        }
    }
}
