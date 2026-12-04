using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Volumes;
using Serilog.Events;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Logs;

/// <summary>
/// Everything <see cref="LogLevelCommand"/> needs from the machine, so tests can supply fakes. Unlike the rest of
/// <c>logs</c>, it edits cluster.json, so it needs elevation and audits its changes.
/// </summary>
/// <param name="HostName">This host's short name (<c>--host .</c>, and "this host" in the view).</param>
/// <param name="LocalZone">For <c>--until</c> without an offset and the times shown.</param>
/// <param name="IsElevated">True when running as an Administrator (elevated).</param>
/// <param name="Log">The commands' audit log.</param>
/// <param name="UserName">Who runs the command (for the audit log); defaults to the current process's user.</param>
public sealed record LogLevelCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider Time,
    TimeZoneInfo LocalZone,
    Func<bool> IsElevated,
    ILogger Log,
    TextWriter Output,
    TextWriter Error,
    string? UserName = null)
{
    public string User => UserName ?? $@"{Environment.UserDomainName}\{Environment.UserName}";

    /// <summary>How long to wait for <c>_config\cluster.json.lock</c> (tests shorten it).</summary>
    public TimeSpan ConfigLockTimeout { get; init; } = ClusterConfigEditor.LockTimeout;

    /// <summary>Writes cluster.json (tests replace it to make a save fail).</summary>
    internal Func<string, JsonObject, CancellationToken, Task<ClusterConfigSaveResult>> SaveConfig { get; init; } = ClusterConfigEditor.SaveAsync;
}

/// <summary>
/// <c>HyperVolume.Agent.exe logs level [&lt;level&gt; | reset]</c>: shows and sets the service log level in the shared
/// cluster.json's <c>LogLevels</c> section, which every agent applies live (<c>LogLevelController</c>), no restart.
/// Every change goes through <see cref="ClusterConfigEditor"/>, as <c>pool</c>'s do: one editor at a time cluster-wide,
/// a file with comments refused, the result validated with the agent's own rules before it is written, an atomic
/// replace; and it is audited. Debug and Verbose expire after <see cref="DefaultExpiry"/> unless told otherwise, so a
/// forgotten Debug can't fill the disk. Needs elevation and an available VHDX root. Exit 0 ok (also "no change"),
/// 1 failure or refusal, 2 usage.
/// </summary>
public static partial class LogLevelCommand
{
    /// <summary>The verb after <c>logs</c>.</summary>
    public const string Verb = "level";
    public const string Reset = "reset";

    public const string HostFlag = "--host";
    public const string SourceFlag = "--source";
    public const string ForFlag = "--for";
    public const string UntilFlag = "--until";
    public const string NoExpiryFlag = "--no-expiry";
    public const string AllFlag = "--all";

    /// <summary><c>--host .</c> names this host.</summary>
    public const string ThisHost = ".";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <summary>How long Debug and Verbose last when no expiry option is given.</summary>
    public static readonly TimeSpan DefaultExpiry = TimeSpan.FromHours(1);

    public static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromDays(7);

    private const string Command = "HyperVolume.Agent.exe logs level";
    private const string MinimumLevelKey = nameof(LogLevelsOptions.MinimumLevel);
    private const string ExpiresKey = nameof(LogLevelsOptions.ExpiresUtc);
    private const string SourcesKey = nameof(LogLevelsOptions.Sources);
    private const string HostsKey = nameof(LogLevelsOptions.Hosts);

    private enum ExpiryMode
    {
        /// <summary>No option: Debug/Verbose get <see cref="DefaultExpiry"/>; Information+ none.</summary>
        Default,

        /// <summary><c>--for</c> or <c>--until</c>.</summary>
        At,

        /// <summary><c>--no-expiry</c>.</summary>
        Never,
    }

    private sealed record ShowArgs;

    private sealed record SetArgs(LogEventLevel Level, string? Host, string? Source, ExpiryMode Expiry, DateTimeOffset? At);

    private sealed record ResetArgs(string? Host, string? Source, bool All);

    private sealed record HelpArgs;

    private sealed record UsageArgs(string Message);

    private union Parsed(ShowArgs, SetArgs, ResetArgs, HelpArgs, UsageArgs);

    /// <summary>
    /// What an edit did: the summary styled for the console (its text goes to the audit log), and a command that reverses
    /// it (<see cref="UndoLabel"/> "To undo", or "To remove it" when only removing the entry is possible).
    /// </summary>
    private sealed record Edited(IReadOnlyList<CliSpan> Summary, string? Undo = null, string UndoLabel = "To undo");

    private sealed record Unchanged(string Message);

    /// <summary>Nothing written; <see cref="ExitCode"/> 1, or 2 when the admin must say more on the command line.</summary>
    private sealed record Refused(string Reason, int ExitCode = ExitFailure);

    private union EditOutcome(Edited, Unchanged, Refused);

    /// <param name="args">Arguments after <c>logs level</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, LogLevelCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        var parsed = Parse(args, context.Time.GetUtcNow(), context.LocalZone, context.HostName);
        switch (parsed.Value)
        {
            case HelpArgs:
                WriteUsage(output);
                return ExitSuccess;
            case UsageArgs usage:
                error.ErrorLine(usage.Message);
                error.WriteLine();
                WriteUsage(error);
                return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("'logs level' must run elevated (as an Administrator): it reads and edits the shared cluster.json.");
            return ExitFailure;
        }

        if (CommandLine.RequireRoot(context.SettingsPath, error) is not { } root)
        {
            return ExitFailure;
        }

        switch (parsed.Value)
        {
            case ShowArgs:
                return Show(root, context);
            case SetArgs set:
                if (set.Source is { } source && !AnyTypeMatches(source))
                {
                    error.WarningLine($"No type in the agent matches '{source}' yet (a future component, or Microsoft.*?). Set anyway.");
                }

                if (set.Host is { } named && !string.Equals(named, context.HostName, StringComparison.OrdinalIgnoreCase))
                {
                    WarnIfHostUnknown(root, named, context);
                }

                return await EditAsync(root, Describe(set), context, document => SetLevel(document, set, context.Time.GetUtcNow(), context.LocalZone), cancellationToken).ConfigureAwait(false);
            case ResetArgs reset:
                return await EditAsync(root, Reset, context, document => ResetLevel(document, reset, context.Time.GetUtcNow(), context.LocalZone), cancellationToken).ConfigureAwait(false);
            default:
                return ExitFailure;
        }
    }

    // ---- Parsing ----

    private static Parsed Parse(IReadOnlyList<string> args, DateTimeOffset now, TimeZoneInfo zone, string thisHost)
    {
        if (args.Count == 0)
        {
            return new ShowArgs();
        }

        if (CommandLine.IsHelp(args[0]))
        {
            return args.Count == 1 ? new HelpArgs() : new UsageArgs($"'{args[0]}' takes no other arguments.");
        }

        var isReset = string.Equals(args[0], Reset, StringComparison.OrdinalIgnoreCase);
        LogEventLevel level = default;
        if (!isReset)
        {
            if (args[0].StartsWith('-'))
            {
                return new UsageArgs($"Give a level or '{Reset}' before the options (e.g. 'logs level debug {args[0]} …').");
            }

            if (LogLineParser.LevelOf(args[0]) is not { } parsedLevel)
            {
                return new UsageArgs($"'{args[0]}' is not a level: verbose, debug, information, warning, error, fatal (or vrb, dbg, inf, wrn, err, ftl), or '{Reset}'.");
            }

            level = parsedLevel;
        }

        var allowed = isReset
            ? new HashSet<string> { HostFlag, SourceFlag, AllFlag }
            : new HashSet<string> { HostFlag, SourceFlag, ForFlag, UntilFlag, NoExpiryFlag };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? host = null, source = null;
        var all = false;
        var expiry = ExpiryMode.Default;
        DateTimeOffset? at = null;
        for (var index = 1; index < args.Count; index++)
        {
            var flag = args[index].ToLowerInvariant();
            if (!allowed.Contains(flag))
            {
                return new UsageArgs(flag.StartsWith('-')
                    ? $"Unknown option '{args[index]}' for 'logs level {(isReset ? Reset : "<level>")}'."
                    : $"Unexpected argument '{args[index]}'.");
            }

            if (!seen.Add(flag))
            {
                return new UsageArgs($"{flag} is given more than once.");
            }

            if (flag is AllFlag or NoExpiryFlag)
            {
                all |= flag == AllFlag;
                expiry = flag == NoExpiryFlag ? ExpiryMode.Never : expiry;
                continue;
            }

            if (index + 1 >= args.Count)
            {
                return new UsageArgs($"{flag} needs a value.");
            }

            var value = args[++index];
            switch (flag)
            {
                case HostFlag:
                    host = value == ThisHost ? thisHost : value;
                    if (ResolvedLogLevels.CheckHostName(host) is { } hostProblem)
                    {
                        return new UsageArgs($"{HostFlag} '{value}' is not a host name: {hostProblem}.");
                    }

                    break;
                case SourceFlag:
                    if (ResolvedLogLevels.CheckSourcePrefix(value) is { } sourceProblem)
                    {
                        return new UsageArgs($"{SourceFlag} '{value}' is not a source prefix: {sourceProblem}.");
                    }

                    source = value;
                    break;
                case ForFlag:
                    if (ParseDuration(value) is not { } duration || duration < MinDuration || duration > MaxDuration)
                    {
                        return new UsageArgs($"{ForFlag} '{value}' is not a duration from 1 minute to 7 days: e.g. 30m, 2h, 1d.");
                    }

                    expiry = ExpiryMode.At;
                    at = now + duration;
                    break;
                default:
                    if (ParseUntil(value, now, zone) is not { } until)
                    {
                        return new UsageArgs($"{UntilFlag} '{value}' is not a time: give a local time (2026-12-04T15:00, or 15:00 for today) or a UTC one (2026-12-04T15:00Z).");
                    }

                    if (until - now < MinDuration || until - now > MaxDuration)
                    {
                        return new UsageArgs($"{UntilFlag} '{value}' must be from 1 minute to 7 days from now.");
                    }

                    expiry = ExpiryMode.At;
                    at = until;
                    break;
            }
        }

        if (seen.Count(f => f is ForFlag or UntilFlag or NoExpiryFlag) > 1)
        {
            return new UsageArgs($"Give only one of {ForFlag}, {UntilFlag} and {NoExpiryFlag}.");
        }

        if (all && (host is not null || source is not null))
        {
            return new UsageArgs($"{AllFlag} removes the whole LogLevels section; it can't be combined with {HostFlag} or {SourceFlag}.");
        }

        return isReset ? new ResetArgs(host, source, all) : new SetArgs(level, host, source, expiry, at);
    }

    /// <summary><c>30m</c>, <c>2h</c>, <c>1d</c>; null otherwise.</summary>
    private static TimeSpan? ParseDuration(string text)
    {
        var match = DurationPattern().Match(text);
        if (!match.Success || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
        {
            return null;
        }

        return char.ToLowerInvariant(match.Groups[2].Value[0]) switch
        {
            'm' => TimeSpan.FromMinutes(count),
            'h' => TimeSpan.FromHours(count),
            _ => TimeSpan.FromDays(count),
        };
    }

    /// <summary>A UTC or offset time, a local date and time (<paramref name="zone"/>), or a local time today.</summary>
    private static DateTimeOffset? ParseUntil(string text, DateTimeOffset now, TimeZoneInfo zone)
    {
        string[] withZone = ["yyyy-MM-dd'T'HH:mmK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd HH:mmK", "yyyy-MM-dd HH:mm:ssK"];
        if ((text.EndsWith('Z') || text.EndsWith('z') || OffsetPattern().IsMatch(text))
            && DateTimeOffset.TryParseExact(text.ToUpperInvariant(), withZone, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            return exact;
        }

        string[] local = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"];
        DateTime wall;
        if (DateTime.TryParseExact(text, local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dated))
        {
            wall = dated;
        }
        else if (DateTime.TryParseExact(text, ["HH:mm", "HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var timeOfDay))
        {
            wall = TimeZoneInfo.ConvertTime(now, zone).Date + timeOfDay.TimeOfDay;
        }
        else
        {
            return null;
        }

        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    [GeneratedRegex(@"^(\d{1,5})([mhdMHD])$", RegexOptions.CultureInvariant)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"[+-]\d\d:\d\d$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetPattern();

    // ---- Editing ----

    /// <summary>Lock, load, edit, compare, validate and write; audit what changed. "No change" is exit 0.</summary>
    private static async Task<int> EditAsync(string root, string verb, LogLevelCommandContext context, Func<JsonObject, EditOutcome> edit, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        IDisposable configLock;
        switch ((await ClusterConfigEditor.AcquireLockAsync(root, context.ConfigLockTimeout, cancellationToken).ConfigureAwait(false)).Value)
        {
            case ClusterConfigLockHeld held:
                configLock = held.Handle;
                break;
            case ClusterConfigLockBusy busy:
                error.ErrorLine($"cluster.json is busy: {busy.Reason}");
                return ExitFailure;
            case ClusterConfigLockFailed failed:
                error.ErrorLine("Failed:", $"the cluster.json edit lock can't be taken: {failed.Reason}");
                return ExitFailure;
            default:
                return ExitFailure;
        }

        using var lockHandle = configLock;
        ClusterConfigEditable document;
        switch (ClusterConfigEditor.Load(root).Value)
        {
            case ClusterConfigEditable editable:
                document = editable;
                break;
            case ClusterConfigNotEditable notEditable:
                error.ErrorLine("Refused:", notEditable.Reason);
                return ExitFailure;
            default:
                return ExitFailure;
        }

        var before = document.Root.DeepClone();
        switch (edit(document.Root).Value)
        {
            case Refused refused:
                error.ErrorLine("Refused:", refused.Reason);
                return refused.ExitCode;
            case Unchanged unchanged:
                output.InfoLine(unchanged.Message);
                return ExitSuccess;
            case Edited edited when JsonNode.DeepEquals(before, document.Root):
                output.Line([CliSpan.Info("No change: "), .. edited.Summary.Select(s => s with { Style = CliStyle.Info })]);
                return ExitSuccess;
            case Edited edited:
                switch ((await context.SaveConfig(document.Path, document.Root, cancellationToken).ConfigureAwait(false)).Value)
                {
                    case ClusterConfigSaved:
                        context.Log.Information("Logs command 'level {Verb}' changed {Path} on {Host} (user {User}): {Change}",
                            verb, document.Path, context.HostName, context.User, CliSpan.TextOf(edited.Summary));
                        output.Line([.. edited.Summary]);
                        WriteAfterChange(document.Path, edited, context);
                        return ExitSuccess;
                    case ClusterConfigSaveRefused invalid:
                        error.ErrorLine("Refused:", "the change would make cluster.json invalid; nothing was written:");
                        foreach (var message in invalid.Errors)
                        {
                            error.Line(CliSpan.Plain("  "), CliSpan.Untrusted(message, CliStyle.ErrorText));
                        }

                        return ExitFailure;
                    case ClusterConfigSaveFailed failed:
                        error.ErrorLine("Failed:", failed.Reason);
                        return ExitFailure;
                    default:
                        return ExitFailure;
                }

            default:
                return ExitFailure;
        }
    }

    private static void WriteAfterChange(string path, Edited edited, LogLevelCommandContext context)
    {
        var output = context.Output;
        var poll = SettingsLoader.Load(context.SettingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Agent.ClusterConfigPollSeconds : new AgentOptions().ClusterConfigPollSeconds;
        output.WriteLine($"Saved {path}. Every agent applies it within Agent:ClusterConfigPollSeconds = {poll} s, without a restart.");
        output.InfoLine("Until every host has applied it, guests' handshakes report configOutOfSync, so the CSI driver may raise an AgentWarning Node event (at most one per 30 min per node).");
        if (edited.Undo is { } undo)
        {
            output.Line(CliSpan.Plain($"{edited.UndoLabel}: "), CliSpan.Command(undo));
        }
    }

    private static string Describe(SetArgs set) => set.Level.ToString().ToLowerInvariant();

    private static EditOutcome SetLevel(JsonObject root, SetArgs set, DateTimeOffset now, TimeZoneInfo zone)
    {
        var section = ClusterConfigEditor.GetOrAddObject(root, LogLevelsOptions.SectionName, out var problem);
        var block = section;
        if (section is not null && set.Host is { } host)
        {
            var hosts = ClusterConfigEditor.GetOrAddObject(section, HostsKey, out problem);
            block = hosts is null ? null : ClusterConfigEditor.GetOrAddObject(hosts, host, out problem);
        }

        if (block is null)
        {
            return new Refused(problem ?? "LogLevels can't be edited; fix it by hand.");
        }

        // An expired block counts as absent (as on every agent): its stale levels must not come back with a new expiry.
        var expiredAt = ExpiryOf(block) is { } oldExpiry && oldExpiry <= now ? oldExpiry : (DateTimeOffset?)null;
        if (expiredAt is not null)
        {
            ClearLevels(block);
        }

        // What this entry was, and the block's expiry, before the change (for the undo command).
        var previousValue = set.Source is { } src
            ? (ClusterConfigEditor.Get(block, SourcesKey, out _, out _) as JsonObject) is { } existingSources ? Text(ClusterConfigEditor.Get(existingSources, src, out _, out _)) : null
            : Text(ClusterConfigEditor.Get(block, MinimumLevelKey, out _, out _));
        var previousExpiry = ExpiryOf(block);

        // The default hour would silently time-limit levels the block holds without an expiry: make the admin choose.
        if (set.Expiry == ExpiryMode.Default && set.Level < LogEventLevel.Information && previousExpiry is null
            && PermanentLevels(block, set.Source) is { Count: > 0 } permanent)
        {
            var where = set.Host is null ? "The cluster-wide block" : $"Host {set.Host}'s block";
            return new Refused(
                $"{where} already holds {string.Join(", ", permanent)} with no expiry. {set.Level} would get the default {DefaultExpiry.TotalHours:0} h expiry, "
                + $"which applies to the whole block and would end those too. Pass {ForFlag} <duration> (the block, all of it, expires then) or {NoExpiryFlag} (nothing expires).",
                ExitUsage);
        }

        var levelName = set.Level.ToString();
        if (set.Source is { } source)
        {
            if (ClusterConfigEditor.GetOrAddObject(block, SourcesKey, out problem) is not { } sources)
            {
                return new Refused(problem ?? "Sources can't be edited; fix it by hand.");
            }

            ClusterConfigEditor.Set(sources, source, levelName);
        }
        else
        {
            ClusterConfigEditor.Set(block, MinimumLevelKey, levelName);
        }

        // The expiry belongs to the block. Default: Debug/Verbose expire after an hour; a level of Information or
        // above adds none, and drops the block's expiry unless the block still holds a Debug/Verbose level.
        DateTimeOffset? expires = set.Expiry switch
        {
            ExpiryMode.At => set.At,
            ExpiryMode.Default when set.Level < LogEventLevel.Information => now + DefaultExpiry,
            _ => null,
        };
        if (expires is { } at)
        {
            ClusterConfigEditor.Set(block, ExpiresKey, ResolvedLogLevels.FormatExpiry(at));
        }
        else if (set.Expiry == ExpiryMode.Never || !HasLevelBelowInformation(block))
        {
            ClusterConfigEditor.Remove(block, ExpiresKey);
        }

        var scope = set switch
        {
            { Host: null, Source: null } => "Cluster-wide log level",
            { Host: { } h, Source: null } => $"Log level on host {h}",
            { Host: null, Source: { } s } => $"Cluster-wide log level of {s}",
            _ => $"Log level of {set.Source} on host {set.Host}",
        };
        var currentExpiry = ExpiryOf(block);
        var expiryText = currentExpiry is { } e
            ? $", until {Local(e, zone)} ({In(e - now)}; the whole {(set.Host is null ? "cluster-wide" : "host")} block expires then)"
            : ", no expiry";
        var replaced = expiredAt is { } was ? $" (replaced an expired setting: it had expired at {Local(was, zone)})" : "";
        var (undo, label) = Inverse(set, previousValue, previousExpiry, currentExpiry, block, now);
        return new Edited([CliSpan.Success($"{scope}: "), CliSpan.Styled(CliStyle.LogLevel(set.Level), levelName), CliSpan.Success(expiryText + replaced + ".")], undo, label);
    }

    /// <summary>
    /// The command that reverses a set: the earlier value with the block's earlier expiry, or a reset when there was no
    /// earlier value. When a reset can't restore the block's expiry for its other levels, it is only "To remove it".
    /// </summary>
    private static (string Command, string Label) Inverse(SetArgs set, string? previousValue, DateTimeOffset? previousExpiry, DateTimeOffset? currentExpiry, JsonObject block, DateTimeOffset now)
    {
        var scope = $"{(set.Host is null ? "" : $" {HostFlag} {set.Host}")}{(set.Source is null ? "" : $" {SourceFlag} {set.Source}")}";
        var expiryRestorable = previousExpiry is not { } old || (old - now >= MinDuration && old - now <= MaxDuration);
        if (previousValue is not null && ResolvedLogLevels.TryParseLevel(previousValue, out var previous) && expiryRestorable)
        {
            var expiry = previousExpiry is { } until ? $" {UntilFlag} {ResolvedLogLevels.FormatExpiry(until)}" : $" {NoExpiryFlag}";
            return ($"{Command} {previous.ToString().ToLowerInvariant()}{scope}{expiry}", "To undo");
        }

        // A reset removes the entry; that is a full undo only if nothing else in the block depends on the expiry.
        var others = PermanentLevels(block, set.Source).Count > 0 || (set.Source is not null && Text(ClusterConfigEditor.Get(block, MinimumLevelKey, out _, out _)) is not null);
        var full = previousValue is null && (!others || previousExpiry == currentExpiry);
        return ($"{Command} {Reset}{scope}", full ? "To undo" : "To remove it");
    }

    /// <summary>The block's levels other than the entry being set (<paramref name="source"/> null = MinimumLevel), as "MinimumLevel=Warning".</summary>
    private static List<string> PermanentLevels(JsonObject block, string? source)
    {
        var levels = new List<string>();
        if (source is not null && Text(ClusterConfigEditor.Get(block, MinimumLevelKey, out _, out _)) is { Length: > 0 } minimum)
        {
            levels.Add($"{MinimumLevelKey}={minimum}");
        }

        if (ClusterConfigEditor.Get(block, SourcesKey, out _, out _) is JsonObject sources)
        {
            levels.AddRange(sources
                .Where(p => source is null || !string.Equals(p.Key, source, StringComparison.OrdinalIgnoreCase))
                .Select(p => $"{SourcesKey}:{p.Key}={Text(p.Value)}"));
        }

        return levels;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static DateTimeOffset? ExpiryOf(JsonObject block) =>
        Text(ClusterConfigEditor.Get(block, ExpiresKey, out _, out _)) is { } text && ResolvedLogLevels.TryParseExpiry(text, out var parsed) ? parsed : null;

    /// <summary>Removes the block's levels and expiry (unknown keys stay).</summary>
    private static void ClearLevels(JsonObject block)
    {
        ClusterConfigEditor.Remove(block, MinimumLevelKey);
        ClusterConfigEditor.Remove(block, SourcesKey);
        ClusterConfigEditor.Remove(block, ExpiresKey);
    }

    /// <summary>Agents match a host block by their short (NetBIOS) name, at most 15 characters: a name that can't be one, or that no live agent reports, would never apply.</summary>
    private static void WarnIfHostUnknown(string root, string host, LogLevelCommandContext context)
    {
        if (host.Length > MaxNetBiosName)
        {
            context.Error.WarningLine($"'{host}' is longer than {MaxNetBiosName} characters, so it can't be a host's short (NetBIOS) name, which is what agents match; it would never apply. Set anyway.");
        }
        else if (!ReadLiveStatuses(root, context.Time.GetUtcNow()).ContainsKey(host))
        {
            context.Error.WarningLine($"No live agent reports the host name '{host}' (no recent _hosts status file); check the name ('logs level' lists the hosts). Set anyway.");
        }
    }

    /// <summary>The longest NetBIOS computer name (<c>Environment.MachineName</c>, what agents match).</summary>
    private const int MaxNetBiosName = 15;

    private static EditOutcome ResetLevel(JsonObject root, ResetArgs reset, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (ClusterConfigEditor.Get(root, LogLevelsOptions.SectionName, out _, out var problem) is not { } node)
        {
            return problem is null ? new Unchanged("No change: cluster.json has no LogLevels; every host uses its agent.json level.") : new Refused(problem);
        }

        if (reset.All)
        {
            ClusterConfigEditor.Remove(root, LogLevelsOptions.SectionName);
            return new Edited([CliSpan.Success("Removed LogLevels: every host goes back to its agent.json level.")]);
        }

        if (node is not JsonObject section)
        {
            return new Refused("'LogLevels' is not a JSON object; fix it by hand.");
        }

        var hosts = ClusterConfigEditor.Get(section, HostsKey, out _, out problem) as JsonObject;
        if (problem is not null)
        {
            return new Refused(problem);
        }

        JsonObject? block = section;
        string? hostKey = null;
        if (reset.Host is { } host)
        {
            block = hosts is null ? null : ClusterConfigEditor.Get(hosts, host, out hostKey, out problem) as JsonObject;
            if (problem is not null)
            {
                return new Refused(problem);
            }
        }

        var where = reset.Host is null ? "cluster-wide" : $"on host {reset.Host}";
        IReadOnlyList<CliSpan> summary;
        if (block is null)
        {
            return new Unchanged($"No change: cluster.json's LogLevels has no block for host {reset.Host}.");
        }

        if (ExpiryOf(block) is { } expired && expired <= now && HasLevels(block))
        {
            // Already absent on every agent: remove what's left of it whatever was asked, so it can't revive.
            ClearLevels(block);
            summary = [CliSpan.Success($"Removed the {where} setting, which had already expired at {Local(expired, zone)}.")];
            return Tidy(root, section, hosts, block, hostKey, summary);
        }

        if (reset.Source is { } source)
        {
            if (ClusterConfigEditor.Get(block, SourcesKey, out _, out problem) is not JsonObject sources || !ClusterConfigEditor.Remove(sources, source))
            {
                return problem is null ? new Unchanged($"No change: no level is set for {source} {where}.") : new Refused(problem);
            }

            if (sources.Count == 0)
            {
                ClusterConfigEditor.Remove(block, SourcesKey);
            }

            summary = [CliSpan.Success($"Removed the level of {source} {where}.")];
        }
        else if (reset.Host is not null)
        {
            hosts!.Remove(hostKey!);
            summary = [CliSpan.Success($"Removed host {reset.Host}'s log levels: it follows the cluster-wide setting again.")];
        }
        else
        {
            if (!ClusterConfigEditor.Remove(block, MinimumLevelKey))
            {
                return new Unchanged("No change: no cluster-wide log level is set (each host uses its own unless a host block sets one).");
            }

            summary = [CliSpan.Success("Removed the cluster-wide log level: hosts without their own go back to their agent.json level.")];
        }

        return Tidy(root, section, hosts, block, hostKey, summary);
    }

    /// <summary>A block left with no level goes, expiry and all; then an empty Hosts, then an empty LogLevels.</summary>
    private static EditOutcome Tidy(JsonObject root, JsonObject section, JsonObject? hosts, JsonObject block, string? hostKey, IReadOnlyList<CliSpan> summary)
    {
        if (!HasLevels(block))
        {
            ClusterConfigEditor.Remove(block, ExpiresKey);
            ClusterConfigEditor.Remove(block, MinimumLevelKey);
            ClusterConfigEditor.Remove(block, SourcesKey);
            if (block != section && block.Count == 0 && hostKey is not null)
            {
                hosts?.Remove(hostKey);
            }
        }

        if (hosts is { Count: 0 })
        {
            ClusterConfigEditor.Remove(section, HostsKey);
        }

        if (section.Count == 0)
        {
            ClusterConfigEditor.Remove(root, LogLevelsOptions.SectionName);
        }

        return new Edited(summary);
    }

    /// <summary>The block sets a level: a non-empty <c>MinimumLevel</c>, or a non-empty <c>Sources</c>.</summary>
    private static bool HasLevels(JsonObject block) =>
        Levels(block).Any();

    private static bool HasLevelBelowInformation(JsonObject block) =>
        Levels(block).Any(text => ResolvedLogLevels.TryParseLevel(text, out var level) && level < LogEventLevel.Information);

    private static IEnumerable<string> Levels(JsonObject block)
    {
        if (ClusterConfigEditor.Get(block, MinimumLevelKey, out _, out _) is JsonValue minimum && minimum.TryGetValue<string>(out var text) && text.Length > 0)
        {
            yield return text;
        }

        if (ClusterConfigEditor.Get(block, SourcesKey, out _, out _) is JsonObject sources)
        {
            foreach (var (_, value) in sources)
            {
                yield return value is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            }
        }
    }

    /// <summary>A type in the agent whose full name the prefix matches (a namespace prefix matches the types in it).</summary>
    private static bool AnyTypeMatches(string prefix) =>
        typeof(LogLevelCommand).Assembly.GetTypes().Any(t => t.FullName is { } name && LogLevelPolicy.Matches(prefix, name.Replace('+', '.')));

    // ---- Show ----

    private static int Show(string root, LogLevelCommandContext context)
    {
        var (output, error) = (context.Output, context.Error);
        var path = ClusterConfigManager.SharedPath(root);
        ClusterSettingsLoaded loaded;
        switch (ClusterSettingsLoader.Load(path).Value)
        {
            case ClusterSettingsLoaded ok:
                loaded = ok;
                break;
            case ClusterSettingsInvalid invalid:
                error.ErrorLine($"'{path}' can't be used (the agents keep their current settings):");
                foreach (var message in invalid.Errors)
                {
                    error.Line(CliSpan.Plain("  "), CliSpan.Untrusted(message, CliStyle.ErrorText));
                }

                return ExitFailure;
            default:
                return ExitFailure;
        }

        var now = context.Time.GetUtcNow();
        var zone = context.LocalZone;
        var levels = ResolvedLogLevels.FromValidated(loaded.Settings.LogLevels);
        var settings = SettingsLoader.Load(context.SettingsPath).Value as SettingsLoaded;
        var bootstrap = settings?.Settings.Logging.MinimumLevel ?? new LoggingOptions().MinimumLevel;
        var poll = settings?.Settings.Agent.ClusterConfigPollSeconds ?? new AgentOptions().ClusterConfigPollSeconds;

        output.Line(CliSpan.Label("LogLevels in "), CliSpan.Styled(CliStyle.Path, path), CliSpan.Label(":"));
        if (!levels.Cluster.HasLevels && levels.Hosts.Count == 0)
        {
            output.WriteLine("  None set: every host uses its agent.json level (Logging:MinimumLevel).");
        }
        else
        {
            if (levels.Cluster.HasLevels)
            {
                WriteBlock(output, "Cluster-wide", levels.Cluster, now, zone);
            }

            foreach (var (name, block) in levels.Hosts.OrderBy(h => h.Key, StringComparer.OrdinalIgnoreCase))
            {
                WriteBlock(output, $"Host {name}", block, now, zone);
            }
        }

        // Every host to show: this one, the ones named in LogLevels:Hosts, and every live status file.
        var statuses = ReadLiveStatuses(root, now);
        var names = new List<string> { context.HostName };
        foreach (var name in levels.Hosts.Keys.Concat(statuses.Keys).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        output.WriteLine();
        output.Line(CliSpan.Label("Effective service log level:"));
        var width = names.Max(n => n.Length + (n == context.HostName ? " (this host)".Length : 0)) + 2;
        var pending = false;
        foreach (var name in names)
        {
            var self = string.Equals(name, context.HostName, StringComparison.OrdinalIgnoreCase);
            var effective = LogLevelPolicy.Resolve(bootstrap, levels, name, now);
            var spans = new List<CliSpan> { CliSpan.Plain("  "), CliSpan.Untrusted((self ? $"{name} (this host)" : name).PadRight(width)) };
            if (effective.Origin == LogLevelPolicy.BootstrapOrigin && !self)
            {
                spans.Add(CliSpan.Plain("agent.json level"));
            }
            else
            {
                spans.Add(CliSpan.Styled(CliStyle.LogLevel(effective.Default), effective.Default.ToString()));
                spans.Add(CliSpan.Plain($" ({effective.Origin}"));
                if (effective.ExpiresUtc is { } expires)
                {
                    spans.Add(CliSpan.Plain($", expires {In(expires - now)}"));
                }

                spans.Add(CliSpan.Plain(")"));
            }

            foreach (var source in effective.Sources)
            {
                spans.Add(CliSpan.Plain("; "));
                spans.Add(CliSpan.Plain($"{source.Prefix}="));
                spans.Add(CliSpan.Styled(CliStyle.LogLevel(source.Level), source.Level.ToString()));
            }

            if (statuses.TryGetValue(name, out var status) && !string.Equals(status.AppliedConfigHash, loaded.Hash, StringComparison.OrdinalIgnoreCase))
            {
                pending = true;
                spans.Add(CliSpan.Plain("  "));
                spans.Add(CliSpan.WarningText($"not applied yet on {name}"));
            }
            else if (!statuses.ContainsKey(name))
            {
                spans.Add(CliSpan.Plain("  "));
                spans.Add(CliSpan.Dim("(no live status file: agent not running, or root unavailable there)"));
            }

            output.Line([.. spans]);
        }

        if (pending)
        {
            output.WriteLine();
            output.InfoLine($"A host that hasn't applied the current cluster.json yet still runs the previous levels; agents check every Agent:ClusterConfigPollSeconds = {poll} s.");
        }

        return ExitSuccess;
    }

    private static void WriteBlock(TextWriter output, string label, LogLevelBlock block, DateTimeOffset now, TimeZoneInfo zone)
    {
        var spans = new List<CliSpan> { CliSpan.Plain("  "), CliSpan.Untrusted(label), CliSpan.Plain(": ") };
        spans.Add(block.MinimumLevel is { } level
            ? CliSpan.Styled(CliStyle.LogLevel(level), level.ToString())
            : CliSpan.Dim("(no default level)"));
        spans.Add(CliSpan.Plain(", "));
        spans.Add(block.ExpiresUtc switch
        {
            null => CliSpan.Setting("no expiry"),
            { } expires when expires <= now => CliSpan.WarningText($"EXPIRED at {Local(expires, zone)} (ignored)"),
            { } expires => CliSpan.Plain($"expires {In(expires - now)} ({Local(expires, zone)})"),
        });
        output.Line([.. spans]);
        foreach (var (prefix, sourceLevel) in block.Sources.OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase))
        {
            output.Line(CliSpan.Plain("    "), CliSpan.Untrusted(prefix), CliSpan.Plain(" = "), CliSpan.Styled(CliStyle.LogLevel(sourceLevel), sourceLevel.ToString()));
        }
    }

    /// <summary>The live hosts' status files (heartbeat within <see cref="HostStatusService.StaleAfter"/>), by host name.</summary>
    private static Dictionary<string, HostStatus> ReadLiveStatuses(string root, DateTimeOffset now)
    {
        var statuses = new Dictionary<string, HostStatus>(StringComparer.OrdinalIgnoreCase);
        var folder = VolumeFiles.HostsFolderPath(root);
        IEnumerable<string> files;
        try
        {
            files = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return statuses;
        }

        foreach (var file in files)
        {
            try
            {
                if (JsonSerializer.Deserialize(File.ReadAllBytes(file), HostStatusJsonContext.Default.HostStatus) is { } status
                    && now - status.LastHeartbeatUtc <= HostStatusService.StaleAfter)
                {
                    statuses[string.IsNullOrWhiteSpace(status.HostName) ? Path.GetFileNameWithoutExtension(file) : status.HostName] = status;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Unreadable: skipped, as the agent does.
            }
        }

        return statuses;
    }

    /// <summary>"in 42 min", "in 1 h 5 min", "in 2 d 3 h".</summary>
    internal static string In(TimeSpan span)
    {
        var minutes = (long)Math.Ceiling(Math.Max(0, span.TotalMinutes));
        return minutes switch
        {
            < 60 => $"in {minutes} min",
            < 24 * 60 => minutes % 60 == 0 ? $"in {minutes / 60} h" : $"in {minutes / 60} h {minutes % 60} min",
            _ => (minutes / 60) % 24 == 0 ? $"in {minutes / (24 * 60)} d" : $"in {minutes / (24 * 60)} d {(minutes / 60) % 24} h",
        };
    }

    private static string Local(DateTimeOffset time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(time, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine($"  {Command}");
        writer.UsageLine("      The service log level: cluster.json's LogLevels (cluster-wide and per host, with expiry), the");
        writer.UsageLine("      level each host runs at, and hosts that haven't applied the current cluster.json yet.");
        writer.UsageLine($"  {Command} <level> [{HostFlag} <name>] [{SourceFlag} <prefix>] [{ForFlag} <duration> | {UntilFlag} <time> | {NoExpiryFlag}]");
        writer.UsageLine("      Set the service log level in cluster.json; every agent applies it live (no restart) within");
        writer.UsageLine("      Agent:ClusterConfigPollSeconds. <level>: verbose, debug, information, warning, error, fatal");
        writer.UsageLine("      (or vrb, dbg, inf, wrn, err, ftl).");
        writer.UsageLine($"  {Command} {Reset} [{HostFlag} <name>] [{SourceFlag} <prefix>] [{AllFlag}]");
        writer.UsageLine($"      Remove the cluster-wide level, one {SourceFlag} entry, a {HostFlag} block, or (with {AllFlag}) all of LogLevels.");
        writer.UsageLine("");
        writer.UsageLine("Options:");
        writer.UsageLine($"  {HostFlag} <name>        One host (its short name; '{ThisHost}' = this host): wins over the cluster-wide setting there.");
        writer.UsageLine($"  {SourceFlag} <prefix>    One component: a namespace or type name (e.g. HyperVolume.Agent.Leases); longest match wins.");
        writer.UsageLine($"  {ForFlag} <duration>     Expire after 30m, 2h, 1d (1 minute to 7 days).");
        writer.UsageLine($"  {UntilFlag} <time>       Expire at a local time (2026-12-04T15:00, or 15:00 today) or a UTC one (2026-12-04T15:00Z).");
        writer.UsageLine($"  {NoExpiryFlag}          Never expire.");
        writer.UsageLine("Debug and Verbose expire after 1 hour unless an expiry option is given; Information and above don't. An");
        writer.UsageLine("expiry belongs to its block (cluster-wide, or one host's): it ends the block's level and all its sources.");
        writer.UsageLine("If the block already holds levels with no expiry, the default hour is refused: give --for or --no-expiry.");
        writer.UsageLine("An expired block counts as absent: setting a level replaces it.");
        writer.UsageLine("");
        writer.UsageLine("Needs elevation and the VHDX root. Changes use the same safe editor as 'pool' (one editor at a time, a file");
        writer.UsageLine("with comments refused, validated before writing) and are written to the commands' audit log. Each host's");
        writer.UsageLine("agent.json level (configure --log-level) stays its base level; the audit log and the Event Log keep theirs.");
    }
}
