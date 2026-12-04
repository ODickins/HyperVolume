using HyperVolume.Agent.Configuration;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// Applies cluster.json's <c>LogLevels</c> to the service logger live (<see cref="LogLevelState"/>): on start, on every
/// change of the section (<see cref="IOptionsMonitor{TOptions}.OnChange"/>, raised when <c>ClusterConfigManager</c>
/// applies a new file), and every <see cref="RecheckInterval"/> so an <c>ExpiresUtc</c> takes effect without a file
/// change. Same levels as applied → nothing. Each change is logged at Information with
/// <see cref="LogLevelPolicy.LevelChangeProperty"/>, which the filter always lets through. With no cluster settings, or
/// the root down, the options keep their last value, so the last applied levels stay.
/// </summary>
public sealed class LogLevelController(
    IOptionsMonitor<LogLevelsOptions> options,
    LoggingOptions logging,
    HostIdentity host,
    LogLevelState state,
    TimeProvider timeProvider,
    ILogger<LogLevelController> logger) : IHostedService, IDisposable
{
    /// <summary>How often the levels are re-resolved without a change (expiry).</summary>
    public static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private IDisposable? _subscription;
    private ITimer? _timer;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = options.OnChange(_ => Refresh());
        Refresh();
        _timer = timeProvider.CreateTimer(_ => Refresh(), null, RecheckInterval, RecheckInterval);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
        _subscription?.Dispose();
        _subscription = null;
    }

    /// <summary>Resolves the levels for this host now and applies them if they differ from the current ones.</summary>
    public void Refresh()
    {
        try
        {
            lock (_gate)
            {
                var now = timeProvider.GetUtcNow();
                var errors = new List<string>();
                if (ResolvedLogLevels.Parse(options.CurrentValue, errors) is not { } cluster)
                {
                    // Can't happen: the manager applies only validated files. Keep the current levels.
                    logger.LogWarning("LogLevels from cluster.json can't be used; the log levels stay as they are: {Errors}", string.Join(" ", errors));
                    return;
                }

                var previous = state.Current;
                var next = LogLevelPolicy.Resolve(logging.MinimumLevel, cluster, host.HostName, now);
                if (next.SameAs(previous))
                {
                    return;
                }

                state.Apply(next);
                LogChange(previous, next, now);
            }
        }
        catch (Exception ex)
        {
            // A timer or change callback must never throw; the next one retries.
            logger.LogWarning(ex, "Updating the log levels failed; retrying in {Seconds} s", RecheckInterval.TotalSeconds);
        }
    }

    private void LogChange(EffectiveLevels previous, EffectiveLevels next, DateTimeOffset now)
    {
        var sources = next.Sources.Count == 0
            ? "none"
            : string.Join(", ", next.Sources.Select(s =>
            {
                var (was, origin) = previous.Describe(s.Prefix);
                return was == s.Level ? $"{s.Prefix}={s.Level}" : $"{s.Prefix}={s.Level} (was {was}, {origin})";
            }));

        using var scope = logger.BeginScope(new Dictionary<string, object> { [LogLevelPolicy.LevelChangeProperty] = true });
        if (previous.ExpiresUtc is { } expired && expired <= now)
        {
            logger.LogInformation(
                "Log level back to {NewLevel} ({Origin}): the cluster.json setting expired at {ExpiredAt}; sources: {Sources}",
                next.Default.ToString(), next.Origin, LogLevelPolicy.FormatUtc(expired), sources);
        }
        else
        {
            logger.LogInformation(
                "Log level now {NewLevel} ({Origin}{Until}); sources: {Sources}",
                next.Default.ToString(), next.Origin, next.ExpiresUtc is { } until ? $", until {LogLevelPolicy.FormatUtc(until)}" : "", sources);
        }
    }
}
