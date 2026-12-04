using System.Collections.Concurrent;
using System.Globalization;
using HyperVolume.Agent.Configuration;
using Serilog.Events;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// One parsed block of cluster.json's <c>LogLevels</c> (the cluster-wide one, or one host's). <see cref="Sources"/> is
/// keyed case-insensitively.
/// </summary>
public sealed record LogLevelBlock(LogEventLevel? MinimumLevel, DateTimeOffset? ExpiresUtc, IReadOnlyDictionary<string, LogEventLevel> Sources)
{
    public static readonly LogLevelBlock Empty = new(null, null, new Dictionary<string, LogEventLevel>(StringComparer.OrdinalIgnoreCase));

    /// <summary>After <see cref="ExpiresUtc"/> the block counts as absent.</summary>
    public bool IsExpired(DateTimeOffset now) => ExpiresUtc is { } expires && expires <= now;

    /// <summary>The block sets something (a default level or a source level).</summary>
    public bool HasLevels => MinimumLevel is not null || Sources.Count > 0;
}

/// <summary>
/// cluster.json's <c>LogLevels</c>, parsed and checked (<see cref="Parse"/>, run by <c>SettingsValidator</c>): the
/// cluster-wide block and the host blocks (keyed by host short name, case-insensitively).
/// </summary>
public sealed record ResolvedLogLevels(LogLevelBlock Cluster, IReadOnlyDictionary<string, LogLevelBlock> Hosts)
{
    public const int MaxSourcesPerBlock = 64;
    public const int MaxHosts = 256;
    public const int MaxPrefixLength = 256;
    public const int MaxHostNameLength = 63;

    /// <summary>The level names cluster.json accepts (any case): Serilog's <see cref="LogEventLevel"/> names.</summary>
    public static readonly string LevelNames = string.Join(", ", Enum.GetNames<LogEventLevel>());

    public static readonly ResolvedLogLevels None = new(LogLevelBlock.Empty, new Dictionary<string, LogLevelBlock>(StringComparer.OrdinalIgnoreCase));

    private static readonly string[] ExpiryFormats = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"];

    /// <summary>
    /// Parses the bound section, adding every problem to <paramref name="errors"/> with its configuration path
    /// (<c>LogLevels:Hosts:hv01:Sources:Foo..Bar</c>). Null when there is any problem.
    /// </summary>
    public static ResolvedLogLevels? Parse(LogLevelsOptions? options, List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (options is null)
        {
            return None;
        }

        var before = errors.Count;
        const string Section = LogLevelsOptions.SectionName;
        var cluster = ParseBlock(Section, options.MinimumLevel, options.ExpiresUtc, options.Sources, errors);
        var hosts = new Dictionary<string, LogLevelBlock>(StringComparer.OrdinalIgnoreCase);
        var hostEntries = options.Hosts ?? [];
        if (hostEntries.Count > MaxHosts)
        {
            errors.Add($"{Section}:{nameof(LogLevelsOptions.Hosts)} names {hostEntries.Count} hosts; at most {MaxHosts} are allowed.");
        }

        foreach (var (name, host) in hostEntries.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            var path = $"{Section}:{nameof(LogLevelsOptions.Hosts)}:{name}";
            if (CheckHostName(name) is { } reason)
            {
                errors.Add($"{path} is not a valid host name: {reason}.");
                continue;
            }

            hosts[name] = ParseBlock(path, host?.MinimumLevel, host?.ExpiresUtc, host?.Sources, errors);
        }

        return errors.Count > before ? null : new ResolvedLogLevels(cluster, hosts);
    }

    /// <summary>
    /// The parsed form of an options instance that already passed validation (the options monitor only ever holds
    /// validated data). Throws if it doesn't parse, which would be a bug.
    /// </summary>
    public static ResolvedLogLevels FromValidated(LogLevelsOptions? options)
    {
        var errors = new List<string>();
        return Parse(options, errors) ?? throw new InvalidOperationException($"LogLevels didn't validate: {string.Join(" ", errors)}");
    }

    /// <summary>The block for <paramref name="hostName"/> (case-insensitive) and the key it has in the file, or null.</summary>
    public (string Name, LogLevelBlock Block)? HostBlock(string hostName) =>
        Hosts.FirstOrDefault(h => string.Equals(h.Key, hostName, StringComparison.OrdinalIgnoreCase)) is { Key: not null } found
            ? (found.Key, found.Value)
            : null;

    /// <summary>A level by its Serilog name (any case); numbers and abbreviations are not accepted in cluster.json.</summary>
    public static bool TryParseLevel(string? text, out LogEventLevel level)
    {
        foreach (var candidate in Enum.GetValues<LogEventLevel>())
        {
            if (string.Equals(candidate.ToString(), text, StringComparison.OrdinalIgnoreCase))
            {
                level = candidate;
                return true;
            }
        }

        level = default;
        return false;
    }

    /// <summary>
    /// An ISO-8601 UTC time in round-trip form ending in <c>Z</c> (<c>2026-12-04T15:00:00Z</c>, fractions allowed).
    /// </summary>
    public static bool TryParseExpiry(string? text, out DateTimeOffset expires) =>
        DateTimeOffset.TryParseExact(text, ExpiryFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out expires);

    /// <summary>How an expiry is written to cluster.json (whole seconds, UTC, <c>Z</c>).</summary>
    public static string FormatExpiry(DateTimeOffset expires) =>
        expires.ToUniversalTime().ToString(ExpiryFormats[0], CultureInfo.InvariantCulture);

    /// <summary>Null when <paramref name="prefix"/> is a valid source prefix, else why not.</summary>
    public static string? CheckSourcePrefix(string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return "it is empty";
        }

        if (prefix.Length > MaxPrefixLength)
        {
            return $"it is longer than {MaxPrefixLength} characters";
        }

        if (!prefix.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.'))
        {
            return "only letters, digits, '_' and '.' are allowed (a namespace or type name, e.g. HyperVolume.Agent.Leases)";
        }

        return prefix.StartsWith('.') || prefix.EndsWith('.') || prefix.Contains("..", StringComparison.Ordinal)
            ? "it can't start or end with '.' or contain '..'"
            : null;
    }

    /// <summary>Null when <paramref name="name"/> is a valid host short name (a NetBIOS/DNS label), else why not.</summary>
    public static string? CheckHostName(string? name) =>
        string.IsNullOrEmpty(name) || name.Length > MaxHostNameLength || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? $"use 1-{MaxHostNameLength} letters, digits and '-' (the host's short name)"
            : null;

    private static LogLevelBlock ParseBlock(string path, string? minimum, string? expires, Dictionary<string, string?>? sources, List<string> errors)
    {
        LogEventLevel? level = null;
        if (!string.IsNullOrEmpty(minimum))
        {
            if (TryParseLevel(minimum, out var parsed))
            {
                level = parsed;
            }
            else
            {
                errors.Add($"{path}:{nameof(LogLevelsOptions.MinimumLevel)} '{minimum}' is not a valid level ({LevelNames}).");
            }
        }

        DateTimeOffset? expiry = null;
        if (!string.IsNullOrEmpty(expires))
        {
            if (TryParseExpiry(expires, out var parsed))
            {
                expiry = parsed;
            }
            else
            {
                errors.Add($"{path}:{nameof(LogLevelsOptions.ExpiresUtc)} '{expires}' is not a valid time: use ISO-8601 UTC ending in Z, e.g. 2026-12-04T15:00:00Z.");
            }
        }

        var levels = new Dictionary<string, LogEventLevel>(StringComparer.OrdinalIgnoreCase);
        var entries = sources ?? [];
        if (entries.Count > MaxSourcesPerBlock)
        {
            errors.Add($"{path}:{nameof(LogLevelsOptions.Sources)} has {entries.Count} entries; at most {MaxSourcesPerBlock} are allowed.");
        }

        foreach (var (prefix, value) in entries.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            var sourcePath = $"{path}:{nameof(LogLevelsOptions.Sources)}:{prefix}";
            if (CheckSourcePrefix(prefix) is { } reason)
            {
                errors.Add($"{sourcePath} is not a valid source prefix: {reason}.");
            }
            else if (string.IsNullOrEmpty(value))
            {
                errors.Add($"{sourcePath} has no level ({LevelNames}).");
            }
            else if (!TryParseLevel(value, out var parsed))
            {
                errors.Add($"{sourcePath} '{value}' is not a valid level ({LevelNames}).");
            }
            else
            {
                levels[prefix] = parsed;
            }
        }

        return new LogLevelBlock(level, expiry, levels);
    }
}

/// <summary>A source prefix's level and where it comes from (<c>cluster.json</c>, <c>cluster.json (host hv01)</c>).</summary>
public sealed record SourceLevel(string Prefix, LogEventLevel Level, string Origin);

/// <summary>
/// The service logger's levels at one moment (<see cref="LogLevelPolicy.Resolve"/>): a default, per-source levels, and
/// the built-in defaults for <c>Microsoft*</c> and the lifecycle category. Immutable; <see cref="MinimumFor"/> caches per
/// source context (a bounded set of type names) for this snapshot only.
/// </summary>
public sealed class EffectiveLevels
{
    private readonly (string Prefix, LogEventLevel Level, bool IsSource)[] _matchers;
    private readonly ConcurrentDictionary<string, LogEventLevel> _cache = new(StringComparer.Ordinal);

    public EffectiveLevels(LogEventLevel @default, IEnumerable<SourceLevel> sources, string origin, DateTimeOffset? expiresUtc)
    {
        ArgumentNullException.ThrowIfNull(sources);
        Default = @default;
        Sources = [.. sources.OrderBy(s => s.Prefix, StringComparer.OrdinalIgnoreCase)];
        Origin = origin;
        ExpiresUtc = expiresUtc;

        // Longest prefix first; at equal length an explicit source beats a built-in default (it's the operator's choice).
        _matchers = [.. Sources.Select(s => (s.Prefix, s.Level, IsSource: true))
            .Concat(LogLevelPolicy.BuiltInDefaults.Select(d => (d.Prefix, d.Level, IsSource: false)))
            .OrderByDescending(m => m.Prefix.Length)
            .ThenByDescending(m => m.IsSource)];
        Lowest = Sources.Select(s => s.Level).Append(Default).Append(LogEventLevel.Information).Min();
    }

    /// <summary>The level of every source no prefix matches.</summary>
    public LogEventLevel Default { get; }

    /// <summary>Per-prefix levels, by prefix.</summary>
    public IReadOnlyList<SourceLevel> Sources { get; }

    /// <summary>Where <see cref="Default"/> comes from: <c>agent.json</c>, <c>cluster.json</c>, <c>cluster.json (host hv01)</c>.</summary>
    public string Origin { get; }

    /// <summary>The earliest expiry of the cluster.json blocks in use; null = none (or nothing from cluster.json).</summary>
    public DateTimeOffset? ExpiresUtc { get; }

    /// <summary>
    /// The lowest level anything wants, and never above Information: the level switch's setting. Information stays on
    /// because some events always pass the filter (lifecycle, level changes) and <c>Microsoft.Hosting.Lifetime</c>
    /// defaults to it; Debug and Verbose are only enabled (and their arguments only evaluated) when something wants them.
    /// </summary>
    public LogEventLevel Lowest { get; }

    /// <summary>The minimum level for a source context: the longest matching prefix (a source or a built-in default), else <see cref="Default"/>.</summary>
    public LogEventLevel MinimumFor(string? sourceContext) =>
        sourceContext is null ? Default : _cache.GetOrAdd(sourceContext, context => Match(context)?.Level ?? Default);

    /// <summary>The level for <paramref name="prefix"/> and where it comes from.</summary>
    public (LogEventLevel Level, string Origin) Describe(string prefix)
    {
        if (Match(prefix) is not { } match)
        {
            return (Default, Origin);
        }

        return match.IsSource
            ? (match.Level, Sources.First(s => string.Equals(s.Prefix, match.Prefix, StringComparison.OrdinalIgnoreCase)).Origin)
            : (match.Level, LogLevelPolicy.BuiltInOrigin);
    }

    /// <summary>
    /// Whether an event is written. Fatal, the lifecycle category and level-change lines
    /// (<see cref="LogLevelPolicy.LevelChangeProperty"/>) always are (the Event Log sub-logger sits behind this filter
    /// too); everything else by <see cref="MinimumFor"/> its source context.
    /// </summary>
    public bool IsEnabled(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        if (logEvent.Level == LogEventLevel.Fatal)
        {
            return true;
        }

        var context = logEvent.Properties.TryGetValue(LogLevelPolicy.SourceContextProperty, out var value) && value is ScalarValue { Value: string text } ? text : null;
        if (string.Equals(context, LogLevelPolicy.LifecycleSource, StringComparison.Ordinal)
            || (logEvent.Properties.TryGetValue(LogLevelPolicy.LevelChangeProperty, out var change) && change is ScalarValue { Value: true }))
        {
            return true;
        }

        return logEvent.Level >= MinimumFor(context);
    }

    /// <summary>Same levels, origins and expiry (nothing to apply or log).</summary>
    public bool SameAs(EffectiveLevels other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Default == other.Default
            && Origin == other.Origin
            && ExpiresUtc == other.ExpiresUtc
            && Sources.Count == other.Sources.Count
            && Sources.Zip(other.Sources).All(p => string.Equals(p.First.Prefix, p.Second.Prefix, StringComparison.OrdinalIgnoreCase)
                && p.First.Level == p.Second.Level && p.First.Origin == p.Second.Origin);
    }

    private (string Prefix, LogEventLevel Level, bool IsSource)? Match(string context)
    {
        foreach (var matcher in _matchers)
        {
            if (LogLevelPolicy.Matches(matcher.Prefix, context))
            {
                return matcher;
            }
        }

        return null;
    }
}

/// <summary>
/// Pure rules for the service logger's levels: agent.json's level, overridden by cluster.json's <c>LogLevels</c>
/// (cluster-wide, then this host's block), per-source prefixes, expiry, and the built-in defaults that used to be
/// <c>MinimumLevel.Override</c> entries.
/// </summary>
public static class LogLevelPolicy
{
    public const string BootstrapOrigin = "agent.json";
    public const string ClusterOrigin = "cluster.json";
    public const string BuiltInOrigin = "built-in default";

    /// <summary>Serilog's property naming an event's category (the logging type's full name).</summary>
    public const string SourceContextProperty = "SourceContext";

    /// <summary>
    /// A property the <c>LogLevelController</c>'s "log level now …" lines carry: the filter always lets them through,
    /// whatever the levels (a Warning default, or a source entry raising the controller's own namespace).
    /// </summary>
    public const string LevelChangeProperty = "HvLevelChange";

    /// <summary>The start/stop category: always written (it also feeds the Event Log).</summary>
    public static readonly string LifecycleSource = typeof(AgentLifecycle).FullName!;

    /// <summary>
    /// Defaults, not floors: <c>Microsoft</c> at Warning (the host's own chatter), its lifetime messages and the
    /// lifecycle category at Information. A <c>Sources</c> prefix at least as long overrides one (an operator's choice
    /// to get <c>Microsoft</c> Debug); the default level alone never does.
    /// </summary>
    public static readonly IReadOnlyList<(string Prefix, LogEventLevel Level)> BuiltInDefaults =
    [
        ("Microsoft", LogEventLevel.Warning),
        ("Microsoft.Hosting.Lifetime", LogEventLevel.Information),
        (LifecycleSource, LogEventLevel.Information),
    ];

    public static string HostOrigin(string hostName) => $"{ClusterOrigin} (host {hostName})";

    /// <summary>agent.json's level alone (before cluster.json is read, or with no <c>LogLevels</c>).</summary>
    public static EffectiveLevels Bootstrap(LogEventLevel bootstrapLevel) => new(bootstrapLevel, [], BootstrapOrigin, null);

    /// <summary>
    /// The levels for <paramref name="hostShortName"/> at <paramref name="now"/>. An expired block counts as absent. A host
    /// block's level wins over the cluster-wide one; its sources merge over the cluster-wide sources (host wins per prefix).
    /// </summary>
    public static EffectiveLevels Resolve(LogEventLevel bootstrapLevel, ResolvedLogLevels? cluster, string hostShortName, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(hostShortName);
        if (cluster is null)
        {
            return Bootstrap(bootstrapLevel);
        }

        var shared = cluster.Cluster.IsExpired(now) ? null : cluster.Cluster;
        var host = cluster.HostBlock(hostShortName) is { } found && !found.Block.IsExpired(now) ? found : ((string Name, LogLevelBlock Block)?)null;
        var hostOrigin = host is { } h ? HostOrigin(h.Name) : null;

        var (level, origin) = host?.Block.MinimumLevel is { } hostLevel ? (hostLevel, hostOrigin!)
            : shared?.MinimumLevel is { } sharedLevel ? (sharedLevel, ClusterOrigin)
            : (bootstrapLevel, BootstrapOrigin);

        var sources = new Dictionary<string, SourceLevel>(StringComparer.OrdinalIgnoreCase);
        foreach (var (prefix, sourceLevel) in shared?.Sources ?? LogLevelBlock.Empty.Sources)
        {
            sources[prefix] = new SourceLevel(prefix, sourceLevel, ClusterOrigin);
        }

        foreach (var (prefix, sourceLevel) in host?.Block.Sources ?? LogLevelBlock.Empty.Sources)
        {
            sources[prefix] = new SourceLevel(prefix, sourceLevel, hostOrigin!);
        }

        // A block's expiry counts only when the block decides something here: the default level, or a source level
        // that survived the merge. Otherwise its expiry changes nothing on this host (and must not log a change).
        var sharedContributes = origin == ClusterOrigin || sources.Values.Any(v => v.Origin == ClusterOrigin);
        var hostContributes = hostOrigin is not null && (origin == hostOrigin || sources.Values.Any(v => v.Origin == hostOrigin));
        DateTimeOffset? expires = new[] { sharedContributes ? shared?.ExpiresUtc : null, hostContributes ? host?.Block.ExpiresUtc : null }
            .Where(e => e is not null)
            .Min();
        return new EffectiveLevels(level, sources.Values, origin, expires);
    }

    /// <summary>
    /// <paramref name="prefix"/> matches <paramref name="sourceContext"/> on whole dot-separated segments, ignoring case:
    /// <c>HyperVolume.Agent.Leases</c> matches <c>HyperVolume.Agent.Leases.LeaseStore</c>, not <c>HyperVolume.Agent.LeasesX</c>.
    /// </summary>
    public static bool Matches(string prefix, string sourceContext)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(sourceContext);
        return sourceContext.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && (sourceContext.Length == prefix.Length || sourceContext[prefix.Length] == '.');
    }

    /// <summary>
    /// "Debug (cluster.json, until 2026-12-04 15:00Z)" / "Information (agent.json)": the default level, where it comes
    /// from and when it ends. <paramref name="bootstrapOrigin"/> replaces <c>agent.json</c> (e.g. "default").
    /// </summary>
    public static string Describe(EffectiveLevels levels, string? bootstrapOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(levels);
        var origin = levels.Origin == BootstrapOrigin && bootstrapOrigin is not null ? bootstrapOrigin : levels.Origin;
        var until = levels.ExpiresUtc is { } expires ? $", until {FormatUtc(expires)}" : "";
        return $"{levels.Default} ({origin}{until})";
    }

    /// <summary>"2026-12-04 15:00Z".</summary>
    public static string FormatUtc(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'", CultureInfo.InvariantCulture);
}
