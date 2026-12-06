using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace HyperVolume.Csi.Ocfs2.Hosting;

/// <summary>
/// The OCFS2 driver's metrics (meter <c>HyperVolume.Csi.Ocfs2</c>, every series <c>hypervolume_ocfs2_*</c>). Its own
/// meter and prefix: the existing driver's <c>CsiMetrics</c> is never constructed here, so the existing PodMonitor
/// alerts (<c>hypervolume_csi_*</c>) never match this driver. Labels are bounded sets only (method names, status codes,
/// request types, result codes, event reasons): never a volume name, node name, path or key.
/// </summary>
public sealed class Ocfs2Metrics : IDisposable
{
    public const string MeterName = "HyperVolume.Csi.Ocfs2";

    private readonly Meter _meter;
    private readonly Histogram<double> _rpc;
    private readonly Histogram<double> _agent;
    private readonly Counter<long> _events;
    private long _ready;
    private long _nodeNumber = -1;
    private long _appliedGeneration;
    private long _orphans;

    public Ocfs2Metrics()
        : this(null)
    {
    }

    public Ocfs2Metrics(IMeterFactory? meters)
    {
        _meter = meters?.Create(MeterName) ?? new Meter(MeterName);
        _rpc = _meter.CreateHistogram<double>("hypervolume.ocfs2.rpc.duration", "s", "CSI calls served by the OCFS2 driver, by method and gRPC status code");
        _agent = _meter.CreateHistogram<double>("hypervolume.ocfs2.agent.request.duration", "s", "Agent requests of the OCFS2 driver, by request type and result");
        _events = _meter.CreateCounter<long>("hypervolume.ocfs2.events", description: "Kubernetes events the OCFS2 driver emitted, by reason");
        _meter.CreateObservableGauge("hypervolume.ocfs2.ready", () => Interlocked.Read(ref _ready), description: "1 when this node's OCFS2 driver is ready (pre-flight and o2cb bring-up done)");
        _meter.CreateObservableGauge("hypervolume.ocfs2.node_number", () => Interlocked.Read(ref _nodeNumber), description: "This node's o2cb node number (-1 before registration)");
        _meter.CreateObservableGauge("hypervolume.ocfs2.cluster.applied_generation", () => Interlocked.Read(ref _appliedGeneration), description: "The cluster record generation this node has applied");
        _meter.CreateObservableGauge("hypervolume.ocfs2.orphan_volumes", () => Interlocked.Read(ref _orphans), description: "Orphaned OCFS2 volumes found by the last check");
    }

    public void RecordRpc(string method, string code, TimeSpan elapsed) =>
        _rpc.Record(elapsed.TotalSeconds, new TagList { { "method", method }, { "code", code } });

    public void RecordAgentRequest(string request, string result, TimeSpan elapsed) =>
        _agent.Record(elapsed.TotalSeconds, new TagList { { "request", request }, { "result", result } });

    public void RecordEvent(string reason) => _events.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void SetReady(bool ready) => Interlocked.Exchange(ref _ready, ready ? 1 : 0);

    public void SetNodeNumber(int number) => Interlocked.Exchange(ref _nodeNumber, number);

    public void SetAppliedGeneration(long generation) => Interlocked.Exchange(ref _appliedGeneration, generation);

    public void SetOrphans(long count) => Interlocked.Exchange(ref _orphans, count);

    public void Dispose()
    {
        if (_meter.Scope is null)
        {
            _meter.Dispose();
        }
    }
}

/// <summary>A minimal Prometheus text-format exporter for the <see cref="Ocfs2Metrics.MeterName"/> meter only.</summary>
public sealed class Ocfs2PrometheusExporter : IDisposable
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private static readonly double[] Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120, 600];

    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Instrument, Series> _series = new();
    private readonly Lock _collect = new();

    public Ocfs2PrometheusExporter(IMeterFactory? scope = null)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == Ocfs2Metrics.MeterName && (scope is null || ReferenceEquals(instrument.Meter.Scope, scope)))
            {
                _series.TryAdd(instrument, new Series(instrument));
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.MeasurementsCompleted = (instrument, _) => _series.TryRemove(instrument, out Series? _);
        _listener.SetMeasurementEventCallback<long>((i, v, t, _) => Record(i, v, t));
        _listener.SetMeasurementEventCallback<double>((i, v, t, _) => Record(i, v, t));
        _listener.Start();
    }

    public string Render()
    {
        lock (_collect)
        {
            foreach (var series in _series.Values.Where(s => s.Instrument.IsObservable))
            {
                series.Clear();
            }

            _listener.RecordObservableInstruments();
            var text = new StringBuilder();
            foreach (var series in _series.Values.OrderBy(s => s.Name, StringComparer.Ordinal))
            {
                series.Write(text);
            }

            return text.ToString();
        }
    }

    public void Dispose() => _listener.Dispose();

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (_series.TryGetValue(instrument, out var series))
        {
            series.Record(value, tags);
        }
    }

    internal static string NameOf(Instrument instrument)
    {
        var name = new StringBuilder();
        foreach (var c in instrument.Name)
        {
            name.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        }

        if (instrument.Unit == "s")
        {
            name.Append("_seconds");
        }

        if (instrument is Counter<long> or Counter<double>)
        {
            name.Append("_total");
        }

        return name.ToString();
    }

    private static string Format(double value) => double.IsPositiveInfinity(value) ? "+Inf" : value.ToString("R", CultureInfo.InvariantCulture);

    private sealed class Series(Instrument instrument)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, (double Sum, long Count, long[]? Buckets)> _points = new(StringComparer.Ordinal);

        public Instrument Instrument { get; } = instrument;

        public string Name { get; } = NameOf(instrument);

        private bool IsHistogram => Instrument is Histogram<double>;

        private bool IsCounter => Instrument is Counter<long> or Counter<double>;

        public void Clear()
        {
            lock (_gate)
            {
                _points.Clear();
            }
        }

        public void Record(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var pairs = new List<string>(tags.Length);
            foreach (var tag in tags)
            {
                var text = (Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? "").Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
                pairs.Add($"{tag.Key}=\"{text}\"");
            }

            pairs.Sort(StringComparer.Ordinal);
            var labels = string.Join(',', pairs);
            lock (_gate)
            {
                var point = _points.TryGetValue(labels, out var existing) ? existing : (0, 0, IsHistogram ? new long[Buckets.Length] : null);
                if (IsHistogram)
                {
                    point.Count++;
                    point.Sum += value;
                    for (var i = 0; i < Buckets.Length; i++)
                    {
                        if (value <= Buckets[i])
                        {
                            point.Buckets![i]++;
                        }
                    }
                }
                else
                {
                    point.Sum = IsCounter ? point.Sum + value : value;
                }

                _points[labels] = point;
            }
        }

        public void Write(StringBuilder text)
        {
            lock (_gate)
            {
                text.Append("# HELP ").Append(Name).Append(' ').Append(Instrument.Description ?? Name).Append('\n');
                text.Append("# TYPE ").Append(Name).Append(' ').Append(IsHistogram ? "histogram" : IsCounter ? "counter" : "gauge").Append('\n');
                foreach (var (labels, point) in _points.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    var braces = labels.Length == 0 ? "" : $"{{{labels}}}";
                    if (!IsHistogram)
                    {
                        text.Append(Name).Append(braces).Append(' ').Append(Format(point.Sum)).Append('\n');
                        continue;
                    }

                    for (var i = 0; i < Buckets.Length; i++)
                    {
                        var le = labels.Length == 0 ? $"le=\"{Format(Buckets[i])}\"" : $"{labels},le=\"{Format(Buckets[i])}\"";
                        text.Append(Name).Append("_bucket{").Append(le).Append("} ").Append(point.Buckets![i].ToString(CultureInfo.InvariantCulture)).Append('\n');
                    }

                    var inf = labels.Length == 0 ? "le=\"+Inf\"" : $"{labels},le=\"+Inf\"";
                    text.Append(Name).Append("_bucket{").Append(inf).Append("} ").Append(point.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    text.Append(Name).Append("_sum").Append(braces).Append(' ').Append(Format(point.Sum)).Append('\n');
                    text.Append(Name).Append("_count").Append(braces).Append(' ').Append(point.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
            }
        }
    }
}

/// <summary>Logs each CSI call's method, status and duration (never the request) and records it in <see cref="Ocfs2Metrics"/>.</summary>
public sealed class Ocfs2CallLogging(ILogger<Ocfs2CallLogging> logger, Ocfs2Metrics metrics) : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        var started = Stopwatch.GetTimestamp();
        var slash = context.Method.LastIndexOf('/');
        var method = slash >= 0 ? context.Method[(slash + 1)..] : context.Method;
        try
        {
            var response = await continuation(request, context);
            metrics.RecordRpc(method, nameof(StatusCode.OK), Stopwatch.GetElapsedTime(started));
            logger.LogDebug("CSI {Method} OK", context.Method);
            return response;
        }
        catch (RpcException e)
        {
            metrics.RecordRpc(method, e.StatusCode.ToString(), Stopwatch.GetElapsedTime(started));
            logger.Log(e.StatusCode == StatusCode.Unimplemented ? LogLevel.Debug : LogLevel.Information, "CSI {Method} {StatusCode}: {Detail}", context.Method, e.StatusCode, e.Status.Detail);
            throw;
        }
        catch (Exception e)
        {
            metrics.RecordRpc(method, nameof(StatusCode.Unknown), Stopwatch.GetElapsedTime(started));
            logger.LogError(e, "CSI {Method} failed unexpectedly", context.Method);
            throw;
        }
    }
}
