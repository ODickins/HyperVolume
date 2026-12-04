using Serilog.Core;
using Serilog.Events;

namespace HyperVolume.Agent.Hosting;

/// <summary>
/// The service logger's live levels: a <see cref="LoggingLevelSwitch"/> (the logger's minimum level, set to
/// <see cref="EffectiveLevels.Lowest"/>) and the current <see cref="EffectiveLevels"/> snapshot its filter consults
/// (<see cref="IsEnabled"/>). Created with agent.json's level before the logger; <c>LogLevelController</c> applies
/// cluster.json's <c>LogLevels</c>. Serilog can't add <c>MinimumLevel.Override</c> entries to a built logger, hence the
/// switch plus a filter.
/// </summary>
public sealed class LogLevelState
{
    private readonly Lock _gate = new();
    private volatile EffectiveLevels _current;

    public LogLevelState(EffectiveLevels initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        _current = initial;
        Switch = new LoggingLevelSwitch(initial.Lowest);
    }

    /// <summary>agent.json's level only.</summary>
    public static LogLevelState ForBootstrap(LogEventLevel bootstrapLevel) => new(LogLevelPolicy.Bootstrap(bootstrapLevel));

    public LoggingLevelSwitch Switch { get; }

    public EffectiveLevels Current => _current;

    /// <summary>The service logger's filter: the current snapshot decides.</summary>
    public bool IsEnabled(LogEvent logEvent) => _current.IsEnabled(logEvent);

    /// <summary>
    /// Switches to <paramref name="levels"/>. Lowering updates the filter's snapshot before opening the switch, raising
    /// closes the switch first, so an event in flight is judged by the newer setting of the two.
    /// </summary>
    public void Apply(EffectiveLevels levels)
    {
        ArgumentNullException.ThrowIfNull(levels);
        lock (_gate)
        {
            if (levels.Lowest < Switch.MinimumLevel)
            {
                _current = levels;
                Switch.MinimumLevel = levels.Lowest;
            }
            else
            {
                Switch.MinimumLevel = levels.Lowest;
                _current = levels;
            }
        }
    }
}
