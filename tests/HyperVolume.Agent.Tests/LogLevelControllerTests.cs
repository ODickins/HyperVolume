using System.Text;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using Microsoft.Extensions.Logging;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// <see cref="LogLevelController"/> with a manual clock and the real service logger (<see cref="LoggingSetup.ServiceConfiguration"/>)
/// writing to an in-memory sink: levels change live, per source, expire, and the change lines are always written.
/// </summary>
public sealed class LogLevelControllerTests : IDisposable
{
    private const string Leases = "HyperVolume.Agent.Leases.LeaseStore";
    private const string Pools = "HyperVolume.Agent.Pools.PoolCatalog";

    private readonly ManualTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)) { ControlsTimers = true };
    private readonly TestOptionsMonitor<LogLevelsOptions> _options = Opt.Of(new LogLevelsOptions());
    private readonly LogLevelState _state = LogLevelState.ForBootstrap(LogEventLevel.Information);
    private readonly ListLogSink _sink = new();
    private readonly Serilog.Core.Logger _logger;
    private readonly SerilogLoggerFactory _factory;
    private readonly LogLevelController _controller;

    public LogLevelControllerTests()
    {
        _logger = LoggingSetup.ServiceConfiguration(_state).WriteTo.Sink(_sink).CreateLogger();
        _factory = new SerilogLoggerFactory(_logger);
        _controller = new LogLevelController(_options, new LoggingOptions(), new HostIdentity("hv01", "hv01.example.test"), _state, _clock,
            _factory.CreateLogger<LogLevelController>());
        _controller.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _controller.Dispose();
        _factory.Dispose();
        _logger.Dispose();
    }

    private static LogLevelsOptions Options(string json)
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes($$"""{ "schemaVersion": 1, "LogLevels": {{json}} }""")).Value);
        return loaded.Settings.LogLevels;
    }

    private Microsoft.Extensions.Logging.ILogger Category(string name) => _factory.CreateLogger(name);

    private bool Written(string message) => _sink.Events.Any(e => e.RenderMessage() == message);

    private IEnumerable<string> ChangeLines => _sink.Events
        .Where(e => e.Properties.ContainsKey(LogLevelPolicy.LevelChangeProperty))
        .Select(AsInTheFile);

    /// <summary>The message as the file sink writes it (<c>{Message:lj}</c>: strings unquoted).</summary>
    private static string AsInTheFile(LogEvent e)
    {
        using var text = new StringWriter();
        new Serilog.Formatting.Display.MessageTemplateTextFormatter("{Message:lj}", System.Globalization.CultureInfo.InvariantCulture).Format(e, text);
        return text.ToString();
    }

    [Fact]
    public void AtInformation_DebugIsDropped_AndNotEvenEnabled()
    {
        Category(Leases).LogDebug("debug one");
        Category(Leases).LogInformation("info one");

        Assert.False(Written("debug one"));
        Assert.True(Written("info one"));
        Assert.False(Category(Leases).IsEnabled(LogLevel.Debug));
        Assert.Empty(ChangeLines); // nothing changed at start
    }

    [Fact]
    public void AfterAChangeToDebug_DebugIsWritten_AndTheChangeIsLogged()
    {
        _options.Set(Options("""{ "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T13:00:00Z" }"""));

        Category(Leases).LogDebug("debug two");

        Assert.True(Written("debug two"));
        Assert.True(Category(Pools).IsEnabled(LogLevel.Debug));
        Assert.False(Category(Pools).IsEnabled(LogLevel.Trace));
        Assert.Equal(["Log level now Debug (cluster.json, until 2026-12-04 13:00Z); sources: none"], ChangeLines);
    }

    [Fact]
    public void ASourceAtVerbose_LetsOnlyThatSourcesVerboseThrough()
    {
        _options.Set(Options("""{ "Sources": { "HyperVolume.Agent.Leases": "Verbose" } }"""));

        Category(Leases).LogTrace("leases verbose");
        Category(Pools).LogTrace("pools verbose");
        Category(Pools).LogDebug("pools debug");

        Assert.True(Written("leases verbose"));
        Assert.False(Written("pools verbose"));
        Assert.False(Written("pools debug"));
        Assert.Equal(["Log level now Information (agent.json); sources: HyperVolume.Agent.Leases=Verbose (was Information, agent.json)"], ChangeLines);
    }

    [Fact]
    public void AfterExpiry_AndOneTimerTick_DebugIsDroppedAgain()
    {
        _options.Set(Options("""{ "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T12:01:00Z" }"""));
        Category(Leases).LogDebug("before expiry");

        _clock.Advance(TimeSpan.FromSeconds(30));
        Category(Leases).LogDebug("still on");
        _clock.Advance(TimeSpan.FromSeconds(30)); // 12:01:00: expired, and the timer re-resolves
        Category(Leases).LogDebug("after expiry");

        Assert.True(Written("before expiry"));
        Assert.True(Written("still on"));
        Assert.False(Written("after expiry"));
        Assert.False(Category(Leases).IsEnabled(LogLevel.Debug));
        Assert.Equal(
            [
                "Log level now Debug (cluster.json, until 2026-12-04 12:01Z); sources: none",
                "Log level back to Information (agent.json): the cluster.json setting expired at 2026-12-04 12:01Z; sources: none",
            ],
            ChangeLines);
    }

    [Fact]
    public void ChangeLines_AreWritten_EvenWhenTheNewLevelWouldHideThem()
    {
        _options.Set(Options("""{ "MinimumLevel": "Error" }"""));
        _options.Set(Options("""{ "MinimumLevel": "Error", "Sources": { "HyperVolume.Agent.Hosting": "Fatal" } }"""));
        Category(typeof(LogLevelController).FullName!).LogInformation("other controller line");

        Assert.Equal(
            [
                "Log level now Error (cluster.json); sources: none",
                "Log level now Error (cluster.json); sources: HyperVolume.Agent.Hosting=Fatal (was Error, cluster.json)",
            ],
            ChangeLines);
        Assert.False(Written("other controller line"));
        Assert.All(_sink.Events, e => Assert.Equal(LogEventLevel.Information, e.Level));
    }

    [Fact]
    public void AnExpiryThatDecidesNothingHere_LogsNoChange()
    {
        _options.Set(Options("""{ "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T12:01:00Z", "Hosts": { "hv01": { "MinimumLevel": "Warning" } } }"""));
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(["Log level now Warning (cluster.json (host hv01)); sources: none"], ChangeLines);
    }

    [Fact]
    public void TheSameLevels_ChangeNothing_AndLogNothing()
    {
        _options.Set(Options("""{ "MinimumLevel": "Debug" }"""));
        _options.Set(Options("""{ "MinimumLevel": "debug", "Hosts": { "other": { "MinimumLevel": "Verbose" } } }"""));
        _clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Single(ChangeLines);
    }

    [Fact]
    public void AHostBlock_ForThisHost_Wins()
    {
        _options.Set(Options("""{ "MinimumLevel": "Warning", "Hosts": { "HV01": { "MinimumLevel": "Debug" } } }"""));

        Assert.Equal(LogEventLevel.Debug, _state.Current.Default);
        Assert.Equal(LogEventLevel.Debug, _state.Switch.MinimumLevel);
        Assert.Equal(["Log level now Debug (cluster.json (host HV01)); sources: none"], ChangeLines);
    }

    [Fact]
    public void FatalAndLifecycle_PassAnyLevel_SoTheEventLogStillGetsThem()
    {
        _options.Set(Options("""{ "MinimumLevel": "Fatal", "Sources": { "HyperVolume.Agent.Hosting": "Fatal" } }"""));

        Category(typeof(AgentLifecycle).FullName!).LogInformation("started");
        Category(Pools).LogCritical("fatal");
        Category(Pools).LogError("error");

        Assert.True(Written("started"));
        Assert.True(Written("fatal"));
        Assert.False(Written("error"));
    }
}
