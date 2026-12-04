using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests.Logs;

/// <summary><c>logs level</c>: set and reset at each scope, expiry, refusals, the editor's guarantees, the view.</summary>
public sealed class LogLevelCommandTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private const string BaseConfig = """
        {
          "schemaVersion": 1,
          "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 30 },
          "Reconciler": { "IntervalSeconds": 10, "AllowedVmNamePatterns": [ "*" ] },
          "Pools": {
            "Default": { "Enabled": true, "QuotaGB": null },
            "AllowImplicit": true,
            "Overrides": [ { "Name": "prod", "QuotaGB": 100, "VmNamePatterns": [ "prod-*" ], "Custom": "kept" } ]
          },
          "Capacity": { "ReservePercent": 10 },
          "ExtraTopLevel": { "kept": true }
        }
        """;

    private readonly TempDirectory _temp = new();

    public LogLevelCommandTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        WriteConfig(BaseConfig);
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, $$"""
            {
              "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}}, "ClusterConfigPollSeconds": 20 },
              "Logging": { "Directory": {{JsonSerializer.Serialize(_temp.Combine("logs"))}}, "MinimumLevel": "Warning" }
            }
            """);
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string SettingsPath => _temp.Combine("local", "agent.json");

    private string ConfigPath => ClusterConfigManager.SharedPath(Root);

    private void WriteConfig(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, json);
    }

    private JsonObject Config => (JsonObject)JsonNode.Parse(File.ReadAllText(ConfigPath))!;

    private JsonNode? LogLevels => Config["LogLevels"];

    private sealed record Run(int ExitCode, string Output, string Error, ListLogSink Log)
    {
        public IEnumerable<string> LogMessages => Log.Events.Select(e => e.RenderMessage());
    }

    private async Task<Run> Level(bool elevated, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var context = new LogLevelCommandContext(SettingsPath, "hv01", new ManualTimeProvider(Now), TimeZoneInfo.Utc, () => elevated, log, output, error, @"CONTOSO\admin1")
        {
            ConfigLockTimeout = TimeSpan.FromSeconds(2),
        };
        var code = await LogLevelCommand.RunAsync(args, context);
        return new Run(code, output.ToString(), error.ToString(), sink);
    }

    private Task<Run> Level(params string[] args) => Level(true, args);

    /// <summary>Every section other than LogLevels, as written (keys, order, unknown keys).</summary>
    private string OtherSections() =>
        string.Join("\n", Config.Where(p => p.Key != "LogLevels").Select(p => $"{p.Key}={p.Value?.ToJsonString()}"));

    // ---- Usage ----

    [Theory]
    [InlineData("loud")]
    [InlineData("--host", "hv02")]
    [InlineData("debug", "extra")]
    [InlineData("debug", "--bogus")]
    [InlineData("debug", "--host")]
    [InlineData("debug", "--host", "a", "--host", "b")]
    [InlineData("debug", "--host", "bad_host")]
    [InlineData("debug", "--source", "Foo..Bar")]
    [InlineData("debug", "--source", "Has-Dash")]
    [InlineData("debug", "--for", "2h", "--until", "15:00")]
    [InlineData("debug", "--for", "2h", "--no-expiry")]
    [InlineData("debug", "--until", "15:00", "--no-expiry")]
    [InlineData("debug", "--for", "0m")]
    [InlineData("debug", "--for", "30s")]
    [InlineData("debug", "--for", "8d")]
    [InlineData("debug", "--for", "abc")]
    [InlineData("debug", "--until", "yesterday")]
    [InlineData("debug", "--until", "2026-12-04T11:00Z")]
    [InlineData("debug", "--until", "2026-12-20T11:00")]
    [InlineData("debug", "--all")]
    [InlineData("reset", "--for", "1h")]
    [InlineData("reset", "--no-expiry")]
    [InlineData("reset", "--all", "--host", "hv02")]
    [InlineData("reset", "--all", "--source", "A.B")]
    [InlineData("reset", "extra")]
    public async Task BadArguments_AreUsageErrors_AndChangeNothing(params string[] args)
    {
        var before = File.ReadAllText(ConfigPath);

        var run = await Level(args);

        Assert.Equal(LogLevelCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Usage", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.Empty(run.Log.Events);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    [InlineData("-h")]
    [InlineData("/?")]
    public async Task Help_PrintsUsage_ExitZero(string form)
    {
        var run = await Level(form);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("logs level reset", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotElevated_IsRefused_AndChangesNothing()
    {
        var before = File.ReadAllText(ConfigPath);

        var run = await Level(false, "debug");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("elevated", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.Equal(1, (await Level(false)).ExitCode); // the view too
    }

    [Fact]
    public async Task CommentsInClusterJson_AreRefused_ByTheEditor()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", "// keep 10%\n  \"Capacity\"", StringComparison.Ordinal));
        var before = File.ReadAllText(ConfigPath);

        var run = await Level("debug");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("comments", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    // ---- Set ----

    [Fact]
    public async Task Debug_ClusterWide_ExpiresInAnHourByDefault_IsAudited_AndKeepsEverythingElse()
    {
        var others = OtherSections();

        var run = await Level("debug");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("Debug", (string?)LogLevels!["MinimumLevel"]);
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]);
        Assert.Equal(others, OtherSections());
        Assert.Equal(["schemaVersion", "Leases", "Reconciler", "Pools", "Capacity", "ExtraTopLevel", "LogLevels"], Config.Select(p => p.Key));
        Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.Load(ConfigPath).Value);
        Assert.Contains("Cluster-wide log level: Debug, until 2026-12-04 13:00 (in 1 h;", run.Output, StringComparison.Ordinal);
        Assert.Contains("within Agent:ClusterConfigPollSeconds = 20 s", run.Output, StringComparison.Ordinal);
        Assert.Contains("configOutOfSync", run.Output, StringComparison.Ordinal);
        Assert.Contains("To undo: HyperVolume.Agent.exe logs level reset", run.Output, StringComparison.Ordinal);
        var audit = Assert.Single(run.LogMessages);
        Assert.Contains("'level \"debug\"'", audit, StringComparison.Ordinal);
        Assert.Contains("hv01", audit, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\admin1", audit, StringComparison.Ordinal);
        Assert.Contains("Cluster-wide log level: Debug", audit, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("verbose")]
    [InlineData("VRB")]
    [InlineData("dbg")]
    public async Task VerboseAndDebug_GetTheDefaultExpiry(string level)
    {
        Assert.Equal(0, (await Level(level)).ExitCode);
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]);
    }

    [Theory]
    [InlineData("information", "Information")]
    [InlineData("wrn", "Warning")]
    [InlineData("Error", "Error")]
    [InlineData("fatal", "Fatal")]
    public async Task InformationAndAbove_GetNoExpiry(string level, string written)
    {
        var run = await Level(level);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(written, (string?)LogLevels!["MinimumLevel"]);
        Assert.Null(LogLevels!["ExpiresUtc"]);
        Assert.Contains(", no expiry.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpiryOptions_SetOrRemoveTheBlocksExpiry()
    {
        await Level("debug", "--for", "30m");
        Assert.Equal("2026-12-04T12:30:00Z", (string?)LogLevels!["ExpiresUtc"]);

        await Level("debug", "--for", "2d");
        Assert.Equal("2026-12-06T12:00:00Z", (string?)LogLevels!["ExpiresUtc"]);

        await Level("debug", "--until", "15:30");               // local time today (the test's zone is UTC)
        Assert.Equal("2026-12-04T15:30:00Z", (string?)LogLevels!["ExpiresUtc"]);

        await Level("debug", "--until", "2026-12-05T08:00+02:00");
        Assert.Equal("2026-12-05T06:00:00Z", (string?)LogLevels!["ExpiresUtc"]);

        await Level("warning", "--for", "1h");                  // asked for: kept even at Warning
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]);

        var run = await Level("debug", "--no-expiry");
        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels!["ExpiresUtc"]);
        Assert.Contains(", no expiry.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RaisingToInformation_DropsTheExpiry_UnlessTheBlockStillHoldsDebug()
    {
        await Level("debug");
        await Level("information");
        Assert.Null(LogLevels!["ExpiresUtc"]);

        Assert.Equal(0, (await Level("verbose", "--source", "HyperVolume.Agent.Leases", "--for", "1h")).ExitCode);
        await Level("information");
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]); // the Verbose source still needs it
    }

    [Fact]
    public async Task HostAndSource_Scopes()
    {
        Assert.Equal(0, (await Level("verbose", "--host", "hv02", "--for", "5m")).ExitCode);
        Assert.Equal(0, (await Level("debug", "--host", ".", "--source", "HyperVolume.Agent.Leases")).ExitCode);
        Assert.Equal(0, (await Level("error", "--source", "Microsoft.Extensions")).ExitCode);

        var hosts = LogLevels!["Hosts"]!;
        Assert.Equal("Verbose", (string?)hosts["hv02"]!["MinimumLevel"]);
        Assert.Equal("2026-12-04T12:05:00Z", (string?)hosts["hv02"]!["ExpiresUtc"]);
        Assert.Equal("Debug", (string?)hosts["hv01"]!["Sources"]!["HyperVolume.Agent.Leases"]);
        Assert.Equal("2026-12-04T13:00:00Z", (string?)hosts["hv01"]!["ExpiresUtc"]);
        Assert.Equal("Error", (string?)LogLevels!["Sources"]!["Microsoft.Extensions"]);
        Assert.Null(LogLevels!["MinimumLevel"]);
        Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.Load(ConfigPath).Value);
    }

    [Fact]
    public async Task AnExistingHostOrSource_IsMatchedIgnoringCase()
    {
        await Level("debug", "--host", "HV02", "--source", "HyperVolume.Agent.Leases");
        await Level("verbose", "--host", "hv02", "--source", "hypervolume.agent.leases");

        var host = Assert.Single(LogLevels!["Hosts"]!.AsObject());
        Assert.Equal("HV02", host.Key);
        var source = Assert.Single(host.Value!["Sources"]!.AsObject());
        Assert.Equal("HyperVolume.Agent.Leases", source.Key);
        Assert.Equal("Verbose", (string?)source.Value);
    }

    [Fact]
    public async Task ASourceMatchingNoAgentType_IsAWarning_NotARefusal()
    {
        var unknown = await Level("debug", "--source", "Some.Future.Component");
        var known = await Level("debug", "--source", "HyperVolume.Agent.Leases");

        Assert.Equal(0, unknown.ExitCode);
        Assert.Contains("No type in the agent matches 'Some.Future.Component'", unknown.Error, StringComparison.Ordinal);
        Assert.Equal("Debug", (string?)LogLevels!["Sources"]!["Some.Future.Component"]);
        Assert.Equal(0, known.ExitCode);
        Assert.DoesNotContain("No type", known.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameValue_IsNoChange_ExitZero_NotWrittenOrAudited()
    {
        await Level("information");
        var bytes = File.ReadAllBytes(ConfigPath);

        var run = await Level("inf");

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("No change", run.Output, StringComparison.Ordinal);
        Assert.Equal(bytes, File.ReadAllBytes(ConfigPath));
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public async Task AnExpiredBlock_IsReplaced_NotRevived_ByANewSource()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", "\"LogLevels\": { \"MinimumLevel\": \"Debug\", \"ExpiresUtc\": \"2026-12-04T11:00:00Z\" },\n  \"Capacity\"", StringComparison.Ordinal));

        var run = await Level("verbose", "--source", "HyperVolume.Agent.Leases");

        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels!["MinimumLevel"]);                                   // the expired Debug doesn't come back
        Assert.Equal("Verbose", (string?)LogLevels!["Sources"]!["HyperVolume.Agent.Leases"]);
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]);
        Assert.Contains("replaced an expired setting: it had expired at 2026-12-04 11:00", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnExpiredBlock_IsReplaced_SoAPermanentLevelApplies()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", "\"LogLevels\": { \"MinimumLevel\": \"Debug\", \"ExpiresUtc\": \"2026-12-04T11:00:00Z\", \"Sources\": { \"A.B\": \"Verbose\" } },\n  \"Capacity\"", StringComparison.Ordinal));

        var run = await Level("warning");

        Assert.Equal(0, run.ExitCode);
        Assert.Equal("Warning", (string?)LogLevels!["MinimumLevel"]);
        Assert.Null(LogLevels!["ExpiresUtc"]);
        Assert.Null(LogLevels!["Sources"]);
        Assert.Contains("replaced an expired setting", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reset_OfAnExpiredBlock_RemovesAllOfIt()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", "\"LogLevels\": { \"Hosts\": { \"hv02\": { \"MinimumLevel\": \"Debug\", \"ExpiresUtc\": \"2026-12-04T11:00:00Z\", \"Sources\": { \"A.B\": \"Verbose\" } } } },\n  \"Capacity\"", StringComparison.Ordinal));

        var run = await Level("reset", "--host", "hv02", "--source", "A.B");

        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels);
        Assert.Contains("had already expired at 2026-12-04 11:00", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDefaultHour_IsRefused_WhenTheBlockHoldsAPermanentLevel()
    {
        await Level("warning");
        await Level("error", "--source", "Microsoft.Extensions");
        var before = File.ReadAllText(ConfigPath);

        var run = await Level("debug", "--source", "HyperVolume.Agent.Leases");

        Assert.Equal(LogLevelCommand.ExitUsage, run.ExitCode);
        Assert.Contains("already holds MinimumLevel=Warning, Sources:Microsoft.Extensions=Error with no expiry", run.Error, StringComparison.Ordinal);
        Assert.Contains("--for <duration>", run.Error, StringComparison.Ordinal);
        Assert.Contains("--no-expiry", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.Empty(run.Log.Events);

        Assert.Equal(0, (await Level("debug", "--source", "HyperVolume.Agent.Leases", "--no-expiry")).ExitCode);
        Assert.Null(LogLevels!["ExpiresUtc"]);
        Assert.Equal(0, (await Level("verbose", "--source", "HyperVolume.Agent.Leases", "--for", "2h")).ExitCode);
        Assert.Equal("2026-12-04T14:00:00Z", (string?)LogLevels!["ExpiresUtc"]);
        Assert.Equal(0, (await Level("debug", "--host", "hv02")).ExitCode); // another block: nothing permanent there
    }

    [Fact]
    public async Task Undo_RestoresThePreviousValueAndExpiry_OrRemovesTheEntry()
    {
        var first = await Level("warning");
        var second = await Level("error");
        await Level("debug", "--host", "hv02", "--for", "2h");
        var third = await Level("verbose", "--host", "hv02");
        var fourth = await Level("debug", "--source", "A.B", "--for", "1h");

        Assert.Contains("To undo: HyperVolume.Agent.exe logs level reset", first.Output, StringComparison.Ordinal);
        Assert.Contains("To undo: HyperVolume.Agent.exe logs level warning --no-expiry", second.Output, StringComparison.Ordinal);
        Assert.Contains("To undo: HyperVolume.Agent.exe logs level debug --host hv02 --until 2026-12-04T14:00:00Z", third.Output, StringComparison.Ordinal);
        Assert.Contains("To remove it: HyperVolume.Agent.exe logs level reset --source A.B", fourth.Output, StringComparison.Ordinal);

        Assert.Equal(0, (await Level("debug", "--host", "hv02", "--until", "2026-12-04T14:00:00Z")).ExitCode); // the undo parses
        Assert.Equal("Debug", (string?)LogLevels!["Hosts"]!["hv02"]!["MinimumLevel"]);
        Assert.Equal("2026-12-04T14:00:00Z", (string?)LogLevels!["Hosts"]!["hv02"]!["ExpiresUtc"]);
    }

    [Fact]
    public async Task AHostNameThatCantMatch_IsAWarning_NotARefusal()
    {
        HostStatus("hv03", "x", TimeSpan.FromMinutes(1));

        var unknown = await Level("debug", "--host", "hv02");
        var live = await Level("debug", "--host", "HV03");
        var self = await Level("debug", "--host", ".");
        var tooLong = await Level("debug", "--host", "a-very-long-host-name");

        Assert.Equal(0, unknown.ExitCode);
        Assert.Contains("No live agent reports the host name 'hv02'", unknown.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", live.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", self.Error, StringComparison.Ordinal);
        Assert.Equal(0, tooLong.ExitCode);
        Assert.Contains("longer than 15 characters", tooLong.Error, StringComparison.Ordinal);
        Assert.Equal("Debug", (string?)LogLevels!["Hosts"]!["a-very-long-host-name"]!["MinimumLevel"]);
    }

    // ---- Reset ----

    [Fact]
    public async Task Reset_ClusterWide_RemovesTheLevelAndItsExpiry_ThenTheEmptySection()
    {
        await Level("debug");
        var others = OtherSections();

        var run = await Level("reset");

        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels);
        Assert.Equal(others, OtherSections());
        Assert.Contains("Removed the cluster-wide log level", Assert.Single(run.LogMessages), StringComparison.Ordinal);

        var again = await Level("reset");
        Assert.Equal(0, again.ExitCode);
        Assert.Contains("No change", again.Output, StringComparison.Ordinal);
        Assert.Empty(again.Log.Events);
    }

    [Fact]
    public async Task Reset_ClusterWide_KeepsSourcesAndTheirExpiry()
    {
        await Level("debug", "--source", "HyperVolume.Agent.Leases");
        await Level("warning");

        await Level("reset");

        Assert.Null(LogLevels!["MinimumLevel"]);
        Assert.Equal("Debug", (string?)LogLevels!["Sources"]!["HyperVolume.Agent.Leases"]);
        Assert.Equal("2026-12-04T13:00:00Z", (string?)LogLevels!["ExpiresUtc"]);
    }

    [Fact]
    public async Task Reset_TheLastSourceOfAHost_RemovesTheHostBlock_Hosts_AndLogLevels()
    {
        await Level("debug", "--host", "hv02", "--source", "HyperVolume.Agent.Leases");

        var run = await Level("reset", "--host", "hv02", "--source", "HyperVolume.Agent.Leases");

        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels);
    }

    [Fact]
    public async Task Reset_AHost_RemovesItsBlock_AndKeepsTheClusterWideLevel()
    {
        await Level("warning");
        await Level("verbose", "--host", "hv02");

        Assert.Equal(0, (await Level("reset", "--host", "HV02")).ExitCode);

        Assert.Equal("Warning", (string?)LogLevels!["MinimumLevel"]);
        Assert.Null(LogLevels!["Hosts"]);
        Assert.Contains("No change", (await Level("reset", "--host", "hv02")).Output, StringComparison.Ordinal);
        Assert.Contains("No change", (await Level("reset", "--source", "Not.Set")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reset_All_RemovesTheWholeSection()
    {
        await Level("warning");
        await Level("verbose", "--host", "hv02");
        var others = OtherSections();

        var run = await Level("reset", "--all");

        Assert.Equal(0, run.ExitCode);
        Assert.Null(LogLevels);
        Assert.Equal(others, OtherSections());
        Assert.Contains("No change", (await Level("reset", "--all")).Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInvalidLogLevelsByHand_IsRefused_LikeAnyInvalidFile()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", "\"LogLevels\": { \"MinimumLevel\": \"Loud\" },\n  \"Capacity\"", StringComparison.Ordinal));
        var before = File.ReadAllText(ConfigPath);

        var run = await Level("reset", "--all");

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("LogLevels:MinimumLevel 'Loud' is not a valid level", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    // ---- Show ----

    private void HostStatus(string name, string? hash, TimeSpan age)
    {
        var folder = Path.Combine(Root, "_hosts");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(new
        {
            hostName = name,
            agentVersion = "0.1.0",
            appliedConfigHash = hash,
            appliedAtUtc = Now - age,
            lastHeartbeatUtc = Now - age,
            storageId = (Guid?)null,
        }));
    }

    [Fact]
    public async Task Show_WithNothingSet_SaysEveryHostUsesAgentJson()
    {
        var run = await Level();

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("None set: every host uses its agent.json level", run.Output, StringComparison.Ordinal);
        Assert.Contains("hv01 (this host)  Warning (agent.json)", run.Output, StringComparison.Ordinal);
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public async Task Show_OriginsExpiryAndHostsNotAppliedYet()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\"", """
            "LogLevels": {
                "MinimumLevel": "Debug",
                "ExpiresUtc": "2026-12-04T12:42:00Z",
                "Sources": { "HyperVolume.Agent.Leases": "Verbose" },
                "Hosts": {
                  "hv02": { "MinimumLevel": "Verbose", "ExpiresUtc": "2026-12-04T11:00:00Z" },
                  "hv03": { "MinimumLevel": "Error" }
                }
              },
              "Capacity"
            """, StringComparison.Ordinal));
        var hash = ClusterSettingsLoader.HashOf(File.ReadAllBytes(ConfigPath));
        HostStatus("hv01", hash, TimeSpan.FromMinutes(1));
        HostStatus("hv02", "0123abcd", TimeSpan.FromMinutes(2));   // live, older file
        HostStatus("hv04", hash, TimeSpan.FromMinutes(3));
        HostStatus("hv05", "0123abcd", TimeSpan.FromMinutes(20));  // stale: not shown

        var run = await Level();
        var lines = run.Output.ReplaceLineEndings("\n").Split('\n');

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("  Cluster-wide: Debug, expires in 42 min (2026-12-04 12:42)", lines);
        Assert.Contains("    HyperVolume.Agent.Leases = Verbose", lines);
        Assert.Contains("  Host hv02: Verbose, EXPIRED at 2026-12-04 11:00 (ignored)", lines);
        Assert.Contains("  Host hv03: Error, no expiry", lines);
        Assert.Contains(lines, l => l.StartsWith("  hv01 (this host)  Debug (cluster.json, expires in 42 min); HyperVolume.Agent.Leases=Verbose", StringComparison.Ordinal) && !l.Contains("not applied", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  hv02              Debug (cluster.json, expires in 42 min)", StringComparison.Ordinal) && l.EndsWith("not applied yet on hv02", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  hv03              Error (cluster.json (host hv03), expires in 42 min)", StringComparison.Ordinal) && l.Contains("no live status file", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("  hv04              Debug (cluster.json", StringComparison.Ordinal));
        Assert.DoesNotContain("hv05", run.Output, StringComparison.Ordinal);
        Assert.Contains("Agent:ClusterConfigPollSeconds = 20 s", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_OtherHostsAtTheirOwnLevel_SayAgentJsonLevel()
    {
        await Level("verbose", "--host", "hv01");
        HostStatus("hv02", "whatever", TimeSpan.FromMinutes(1));

        var run = await Level();

        Assert.Contains("  hv02              agent.json level", run.Output, StringComparison.Ordinal);
        Assert.Contains("hv01 (this host)  Verbose (cluster.json (host hv01), expires in 1 h)", run.Output, StringComparison.Ordinal);
    }

    // ---- logs list ----

    [Fact]
    public async Task LogsList_ShowsTheEffectiveServiceLevel_FromClusterJson()
    {
        Directory.CreateDirectory(_temp.Combine("logs"));
        var before = await List();
        await Level("debug", "--host", "hv01");

        var after = await List();

        Assert.Contains("Log level: Warning (agent.json).", before, StringComparison.Ordinal);
        Assert.Contains("Log level: Debug (cluster.json (host hv01), until 2026-12-04 13:00Z).", after, StringComparison.Ordinal);
    }

    private async Task<string> List()
    {
        var output = new StringWriter();
        var context = new LogsCommandContext(SettingsPath, new ManualTimeProvider(Now), TimeZoneInfo.Utc, output, new StringWriter(), null,
            path => new FileSystemLogDirectory(path), CancellationToken.None)
        {
            HostName = "hv01",
        };
        Assert.Equal(0, await LogsCommand.RunAsync([LogFilters.List], context));
        return output.ToString();
    }
}
