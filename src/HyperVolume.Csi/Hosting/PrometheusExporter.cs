using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;

namespace HyperVolume.Csi.Hosting;

/// <summary>
/// A minimal Prometheus text-format (0.0.4) exporter for the <see cref="CsiMetrics.MeterName"/> meter: a
/// <see cref="MeterListener"/> aggregates counters (sum), up-down counters and observable gauges (last value) and
/// histograms (fixed buckets for seconds, sum, count) per tag set; <see cref="Render"/> collects the observable instruments
/// and writes the text. Names: dots → underscores, <c>_seconds</c> for unit <c>s</c>, <c>_total</c> for counters. No
/// dependencies beyond the BCL.
/// </summary>
public sealed class PrometheusExporter : IDisposable
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    /// <summary>Histogram bucket upper bounds, in seconds (CSI calls and agent requests run from milliseconds to ~2 minutes).</summary>
    public static IReadOnlyList<double> Buckets { get; } = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60, 120];

    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<Instrument, Series> _series = new();
    private readonly Lock _collect = new();

    /// <param name="scope">Only meters created by this factory (one driver host); null = every meter with the name (tests).</param>
    public PrometheusExporter(IMeterFactory? scope = null)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == CsiMetrics.MeterName && (scope is null || ReferenceEquals(instrument.Meter.Scope, scope)))
            {
                _series.TryAdd(instrument, new Series(instrument));
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.MeasurementsCompleted = (instrument, _) => _series.TryRemove(instrument, out Series? _);
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
        _listener.Start();
    }

    /// <summary>The whole exposition, observable instruments collected now.</summary>
    public string Render()
    {
        lock (_collect)
        {
            foreach (var series in _series.Values.Where(s => s.IsObservable))
            {
                series.ClearPoints();
            }

            _listener.RecordObservableInstruments();
            var text = new StringBuilder();
            foreach (var group in _series.Values.GroupBy(s => s.Name).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var first = group.First();
                text.Append("# HELP ").Append(group.Key).Append(' ').Append(EscapeHelp(first.Instrument.Description ?? group.Key)).Append('\n');
                text.Append("# TYPE ").Append(group.Key).Append(' ').Append(first.Type).Append('\n');
                foreach (var series in group)
                {
                    series.Write(text);
                }
            }

            return text.ToString();
        }
    }

    private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        if (_series.TryGetValue(instrument, out var series))
        {
            series.Record(value, tags);
        }
    }

    public void Dispose() => _listener.Dispose();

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
        else if (instrument.Unit == "By")
        {
            name.Append("_bytes");
        }

        if (instrument is Counter<long> or Counter<int> or Counter<double> or ObservableCounter<long> or ObservableCounter<double>)
        {
            name.Append("_total");
        }

        return name.ToString();
    }

    private static string EscapeHelp(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private static string EscapeLabel(string text) =>
        text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Format(double value) => double.IsPositiveInfinity(value) ? "+Inf" : value.ToString("R", CultureInfo.InvariantCulture);

    private sealed class Series(Instrument instrument)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, Point> _points = new(StringComparer.Ordinal);

        public Instrument Instrument { get; } = instrument;

        public string Name { get; } = NameOf(instrument);

        public bool IsHistogram { get; } = instrument is Histogram<double> or Histogram<long> or Histogram<int>;

        public bool IsSum { get; } = instrument is Counter<long> or Counter<int> or Counter<double> or UpDownCounter<long> or UpDownCounter<int> or UpDownCounter<double>;

        public bool IsObservable { get; } = instrument.IsObservable;

        public string Type => IsHistogram ? "histogram" : Name.EndsWith("_total", StringComparison.Ordinal) ? "counter" : "gauge";

        public void ClearPoints()
        {
            lock (_gate)
            {
                _points.Clear();
            }
        }

        public void Record(double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var labels = Labels(tags);
            lock (_gate)
            {
                if (!_points.TryGetValue(labels, out var point))
                {
                    point = new Point(IsHistogram ? new long[Buckets.Count] : null);
                    _points.Add(labels, point);
                }

                if (IsHistogram)
                {
                    point.Count++;
                    point.Sum += value;
                    for (var i = 0; i < Buckets.Count; i++)
                    {
                        if (value <= Buckets[i])
                        {
                            point.Buckets![i]++;
                        }
                    }
                }
                else if (IsSum)
                {
                    point.Sum += value;
                }
                else
                {
                    point.Sum = value;
                }
            }
        }

        public void Write(StringBuilder text)
        {
            lock (_gate)
            {
                foreach (var (labels, point) in _points.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!IsHistogram)
                    {
                        text.Append(Name).Append(Braces(labels)).Append(' ').Append(Format(point.Sum)).Append('\n');
                        continue;
                    }

                    for (var i = 0; i < Buckets.Count; i++)
                    {
                        text.Append(Name).Append("_bucket").Append(Braces(Join(labels, $"le=\"{Format(Buckets[i])}\""))).Append(' ')
                            .Append(point.Buckets![i].ToString(CultureInfo.InvariantCulture)).Append('\n');
                    }

                    text.Append(Name).Append("_bucket").Append(Braces(Join(labels, "le=\"+Inf\""))).Append(' ').Append(point.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                    text.Append(Name).Append("_sum").Append(Braces(labels)).Append(' ').Append(Format(point.Sum)).Append('\n');
                    text.Append(Name).Append("_count").Append(Braces(labels)).Append(' ').Append(point.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
            }
        }

        private static string Labels(ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (tags.Length == 0)
            {
                return "";
            }

            var pairs = new List<string>(tags.Length);
            foreach (var tag in tags)
            {
                pairs.Add($"{tag.Key}=\"{EscapeLabel(Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? "")}\"");
            }

            pairs.Sort(StringComparer.Ordinal);
            return string.Join(',', pairs);
        }

        private static string Join(string labels, string extra) => labels.Length == 0 ? extra : $"{labels},{extra}";

        private static string Braces(string labels) => labels.Length == 0 ? "" : $"{{{labels}}}";
    }

    private sealed class Point(long[]? buckets)
    {
        public long[]? Buckets { get; } = buckets;

        public long Count { get; set; }

        public double Sum { get; set; }
    }
}
