using System.Diagnostics;
using System.Security;
using HyperVolume.Agent.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;
using Serilog.Sinks.SystemConsole.Themes;

namespace HyperVolume.Agent.Hosting;

public static class LoggingSetup
{
    /// <summary>
    /// The file sinks' line template. The <c>logs</c> command parses it back (<c>Logs/LogLineParser</c>); a test renders
    /// an event through a real file sink with it and parses the result, so changing it breaks that test, not the command.
    /// </summary>
    internal const string FileTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    private const string ConsoleTemplate = "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}";

    /// <summary>
    /// The service's logger: rolling file log (by interval and by size, capped file count), console when interactive, and
    /// the Windows Event Log for start/stop (<see cref="AgentLifecycle"/>) and Fatal events only. Its levels are live
    /// (<see cref="ServiceConfiguration"/>): <paramref name="levels"/> starts at agent.json's level and
    /// <c>LogLevelController</c> applies cluster.json's <c>LogLevels</c>.
    /// </summary>
    /// <param name="plainConsole">The console sink without colours (<c>NO_COLOR</c>, <c>--no-color</c>, stdout redirected).</param>
    public static Logger CreateLogger(LoggingOptions options, LogLevelState levels, bool writeToConsole, bool plainConsole)
    {
        ArgumentNullException.ThrowIfNull(options);
        var configuration = ServiceConfiguration(levels)
            .WriteTo.File(
                path: Path.Combine(options.Directory, "agent-.log"),
                outputTemplate: FileTemplate,
                rollingInterval: options.RollingInterval,
                fileSizeLimitBytes: options.FileSizeLimitMB * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: options.RetainedFileCount);

        var eventLogProblem = AddConsoleAndEventLog(configuration, writeToConsole, plainConsole);
        var logger = configuration.CreateLogger();
        if (eventLogProblem is not null)
        {
            logger.Warning("Windows Event Log source {Source} is unavailable, so start/stop and fatal events go to the log file only: {Reason}",
                AgentInfo.EventLogSource, eventLogProblem);
        }

        return logger;
    }

    /// <summary>
    /// For a refusal before the agent may touch its log files (not elevated, or another agent instance holds the
    /// instance lock): console when interactive, and the Windows Event Log for Fatal. No file sink: the running agent
    /// holds <c>agent-YYYYMMDD.log</c> open, so a file sink here would roll to a stray <c>agent-YYYYMMDD_001.log</c>.
    /// </summary>
    /// <param name="plainConsole">The console sink without colours (as for <see cref="CreateLogger"/>).</param>
    public static Logger CreateStartupLogger(bool writeToConsole, bool plainConsole)
    {
        var configuration = CommandConfiguration(new LoggingOptions());
        AddConsoleAndEventLog(configuration, writeToConsole, plainConsole);
        return configuration.CreateLogger();
    }

    /// <summary>
    /// Console (when asked; Serilog's own colours by level, or none when <paramref name="plainConsole"/>) and the Event
    /// Log sink for start/stop and Fatal. Returns null or why the Event Log is unavailable.
    /// </summary>
    private static string? AddConsoleAndEventLog(LoggerConfiguration configuration, bool writeToConsole, bool plainConsole)
    {
        if (writeToConsole)
        {
            if (plainConsole)
            {
                configuration.WriteTo.Console(outputTemplate: ConsoleTemplate, theme: ConsoleTheme.None);
            }
            else
            {
                configuration.WriteTo.Console(outputTemplate: ConsoleTemplate);
            }
        }

        var eventLogProblem = TryEnsureEventLogSource();
        if (eventLogProblem is null)
        {
            var isLifecycle = Matching.FromSource<AgentLifecycle>();
            configuration.WriteTo.Logger(sub => sub
                .Filter.ByIncludingOnly(e => e.Level == LogEventLevel.Fatal || isLifecycle(e))
                .WriteTo.EventLog(AgentInfo.EventLogSource, "Application", manageEventSource: false, outputTemplate: "{Message:lj}{NewLine}{Exception}"));
        }

        return eventLogProblem;
    }

    /// <summary>The file name pattern of the commands' audit log (Serilog adds the date and, past the size limit, a sequence).</summary>
    public const string AuditFileName = "audit-.log";

    /// <summary>
    /// The audit log of the admin commands (<c>auth</c>, <c>pool</c>, <c>storage</c>, <c>logs level</c>): <c>audit-YYYYMMDD.log</c> in
    /// the agent's log folder, same template, key redaction, rolling and retention as the service's
    /// <c>agent-YYYYMMDD.log</c>, but a file of its own, at agent.json's level capped at Information (audit lines are never dropped; never cluster.json's <c>LogLevels</c>). Why not the service's file: the service holds it open
    /// without sharing, so a command's lines went to a stray <c>agent-YYYYMMDD_001.log</c>; and Serilog's
    /// <c>shared: true</c> serialises writers with a session-local named mutex (no <c>Global\</c> prefix), which doesn't
    /// span the service (session 0) and an admin's console session, so two processes could interleave a line. Commands
    /// share this file among themselves (<c>shared: true</c>; they normally run in one session, and write a few lines).
    /// No Event Log and no console: the command prints its own output.
    /// </summary>
    public static Logger CreateCommandLogger(LoggingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return CommandConfiguration(options)
            .WriteTo.File(
                path: Path.Combine(options.Directory, AuditFileName),
                outputTemplate: FileTemplate,
                rollingInterval: options.RollingInterval,
                fileSizeLimitBytes: options.FileSizeLimitMB * 1024L * 1024L,
                rollOnFileSizeLimit: true,
                retainedFileCountLimit: options.RetainedFileCount,
                shared: true)
            .CreateLogger();
    }

    /// <summary>
    /// Enrichment and destructuring shared by every logger. Keys are redacted when destructured
    /// (<see cref="KeyRedactionPolicy"/>), so even a <c>{@Request}</c> can't write one to the log, at any level.
    /// </summary>
    internal static LoggerConfiguration SharedCore() => new LoggerConfiguration()
        .Enrich.FromLogContext()
        .Destructure.With<KeyRedactionPolicy>();

    /// <summary>
    /// The service logger's levels, live: the minimum level is <paramref name="levels"/>' switch (the lowest level
    /// anything wants, so Debug stays disabled until something wants it), and a filter applies the current snapshot
    /// (per-source levels, the built-in defaults of <see cref="LogLevelPolicy.BuiltInDefaults"/>, and the events that
    /// always pass). No <c>MinimumLevel.Override</c>: the filter owns those defaults, so a <c>Sources</c> entry can lower
    /// <c>Microsoft</c> on request.
    /// </summary>
    internal static LoggerConfiguration ServiceConfiguration(LogLevelState levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        return SharedCore()
            .MinimumLevel.ControlledBy(levels.Switch)
            .Filter.ByIncludingOnly(levels.IsEnabled);
    }

    /// <summary>The commands' level: agent.json's, but never above Information (so audit lines are always written).</summary>
    internal static LogEventLevel AuditLevel(LogEventLevel configured) =>
        configured < LogEventLevel.Information ? configured : LogEventLevel.Information;

    /// <summary>
    /// The commands' (audit) and startup loggers' levels: agent.json's level but at most Information (<see cref="AuditLevel"/>),
    /// fixed, with the built-in defaults as overrides. They never read cluster.json: a command shouldn't depend on it to log.
    /// </summary>
    internal static LoggerConfiguration CommandConfiguration(LoggingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Never above Information: the audit lines are Information, and agent.json at Warning must not drop them.
        var configuration = SharedCore().MinimumLevel.Is(AuditLevel(options.MinimumLevel));
        foreach (var (prefix, level) in LogLevelPolicy.BuiltInDefaults)
        {
            configuration.MinimumLevel.Override(prefix, level);
        }

        return configuration;
    }

    /// <summary>Creates the event source if missing (needs admin, which the service has). Returns null or the problem.</summary>
    private static string? TryEnsureEventLogSource()
    {
        try
        {
            if (!EventLog.SourceExists(AgentInfo.EventLogSource))
            {
                EventLog.CreateEventSource(new EventSourceCreationData(AgentInfo.EventLogSource, "Application"));
            }

            return null;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or IOException)
        {
            return ex.Message;
        }
    }
}
