using System.Text;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog.Events;

namespace HyperVolume.Agent.Tests;

/// <summary>cluster.json's <c>LogLevels</c>: the effective-level rules (<see cref="LogLevelPolicy"/>), validation, binding.</summary>
public sealed class LogLevelPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private static ResolvedLogLevels Levels(string logLevelsJson)
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load(logLevelsJson).Value);
        return ResolvedLogLevels.FromValidated(loaded.Settings.LogLevels);
    }

    private static ClusterSettingsLoadResult Load(string logLevelsJson) =>
        ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes($$"""{ "schemaVersion": 1, "LogLevels": {{logLevelsJson}} }"""));

    private static IReadOnlyList<string> Errors(string logLevelsJson) => Assert.IsType<ClusterSettingsInvalid>(Load(logLevelsJson).Value).Errors;

    private static EffectiveLevels Resolve(string logLevelsJson, string host = "hv01", LogEventLevel bootstrap = LogEventLevel.Information, DateTimeOffset? now = null) =>
        LogLevelPolicy.Resolve(bootstrap, Levels(logLevelsJson), host, now ?? Now);

    // ---- Resolve ----

    [Fact]
    public void AbsentSection_IsTheBootstrapLevel()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("c.json", Encoding.UTF8.GetBytes("""{ "schemaVersion": 1 }""")).Value);
        var levels = LogLevelPolicy.Resolve(LogEventLevel.Warning, ResolvedLogLevels.FromValidated(loaded.Settings.LogLevels), "hv01", Now);

        Assert.Equal(LogEventLevel.Warning, levels.Default);
        Assert.Equal("agent.json", levels.Origin);
        Assert.Empty(levels.Sources);
        Assert.Null(levels.ExpiresUtc);
        Assert.True(levels.SameAs(LogLevelPolicy.Bootstrap(LogEventLevel.Warning)));
    }

    [Fact]
    public void ClusterWideOnly_AppliesToEveryHost()
    {
        var levels = Resolve("""{ "MinimumLevel": "debug", "ExpiresUtc": "2026-12-04T15:00:00Z" }""");

        Assert.Equal(LogEventLevel.Debug, levels.Default);
        Assert.Equal("cluster.json", levels.Origin);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 15, 0, 0, TimeSpan.Zero), levels.ExpiresUtc);
        Assert.Equal("Debug (cluster.json, until 2026-12-04 15:00Z)", LogLevelPolicy.Describe(levels));
    }

    [Fact]
    public void HostBlock_OverridesTheClusterWideLevel_OnThatHostOnly()
    {
        const string Json = """{ "MinimumLevel": "Debug", "Hosts": { "hv02": { "MinimumLevel": "Verbose" } } }""";

        var hv02 = Resolve(Json, "hv02");
        var hv01 = Resolve(Json, "hv01");

        Assert.Equal(LogEventLevel.Verbose, hv02.Default);
        Assert.Equal("cluster.json (host hv02)", hv02.Origin);
        Assert.Equal(LogEventLevel.Debug, hv01.Default);
        Assert.Equal("cluster.json", hv01.Origin);
    }

    [Fact]
    public void HostBlock_WithoutALevel_KeepsTheClusterWideOne_AndMergesSources()
    {
        var levels = Resolve("""
            {
              "MinimumLevel": "Warning",
              "Sources": { "HyperVolume.Agent.Leases": "Verbose", "HyperVolume.Agent.Sockets": "Debug" },
              "Hosts": { "HV01": { "Sources": { "hypervolume.agent.leases": "Error", "HyperVolume.Agent.Pools": "Debug" } } }
            }
            """);

        Assert.Equal(LogEventLevel.Warning, levels.Default);
        Assert.Equal("cluster.json", levels.Origin);
        Assert.Equal(3, levels.Sources.Count);
        Assert.Equal(LogEventLevel.Error, levels.MinimumFor("HyperVolume.Agent.Leases.LeaseStore"));        // host wins per prefix
        Assert.Equal(LogEventLevel.Debug, levels.MinimumFor("HyperVolume.Agent.Sockets.ConnectionSession")); // cluster's kept
        Assert.Equal(LogEventLevel.Debug, levels.MinimumFor("HyperVolume.Agent.Pools.PoolCatalog"));         // host's added
        Assert.Equal("cluster.json (host HV01)", levels.Describe("HyperVolume.Agent.Leases").Origin);
        Assert.Equal("cluster.json", levels.Describe("HyperVolume.Agent.Sockets").Origin);
    }

    [Theory]
    [InlineData("hv01")]
    [InlineData("HV01")]
    [InlineData("Hv01")]
    public void HostNames_MatchIgnoringCase(string host)
    {
        Assert.Equal(LogEventLevel.Debug, Resolve("""{ "Hosts": { "hv01": { "MinimumLevel": "Debug" } } }""", host).Default);
    }

    [Fact]
    public void LongestPrefix_Wins()
    {
        var levels = Resolve("""{ "MinimumLevel": "Warning", "Sources": { "HyperVolume": "Information", "HyperVolume.Agent.Leases": "Verbose", "HyperVolume.Agent.Leases.LeaseStore": "Error" } }""");

        Assert.Equal(LogEventLevel.Error, levels.MinimumFor("HyperVolume.Agent.Leases.LeaseStore"));
        Assert.Equal(LogEventLevel.Verbose, levels.MinimumFor("HyperVolume.Agent.Leases.Other"));
        Assert.Equal(LogEventLevel.Information, levels.MinimumFor("HyperVolume.Agent.Pools.PoolCatalog"));
        Assert.Equal(LogEventLevel.Warning, levels.MinimumFor("Other.Thing"));
        Assert.Equal(LogEventLevel.Warning, levels.MinimumFor(null));
    }

    [Theory]
    [InlineData("HyperVolume.Agent.Leases", true)]
    [InlineData("HyperVolume.Agent.Leases.LeaseStore", true)]
    [InlineData("hypervolume.agent.leases.LeaseStore", true)]
    [InlineData("HyperVolume.Agent.LeasesX", false)]
    [InlineData("HyperVolume.Agent.LeasesX.LeaseStore", false)]
    [InlineData("HyperVolume.Agent", false)]
    public void Prefixes_MatchWholeSegments(string context, bool matches)
    {
        Assert.Equal(matches, LogLevelPolicy.Matches("HyperVolume.Agent.Leases", context));
        var levels = Resolve("""{ "Sources": { "HyperVolume.Agent.Leases": "Verbose" } }""");
        Assert.Equal(matches ? LogEventLevel.Verbose : LogEventLevel.Information, levels.MinimumFor(context));
    }

    [Fact]
    public void BuiltInDefaults_HoldAgainstTheDefaultLevel()
    {
        var verbose = Resolve("""{ "MinimumLevel": "Verbose" }""");
        var error = Resolve("""{ "MinimumLevel": "Error" }""");

        Assert.Equal(LogEventLevel.Warning, verbose.MinimumFor("Microsoft.AspNetCore.Something"));
        Assert.Equal(LogEventLevel.Information, verbose.MinimumFor("Microsoft.Hosting.Lifetime"));
        Assert.Equal(LogEventLevel.Information, verbose.MinimumFor(typeof(AgentLifecycle).FullName));
        Assert.Equal(LogEventLevel.Verbose, verbose.MinimumFor("MicrosoftX.Thing"));                 // segment boundary
        Assert.Equal(LogEventLevel.Warning, error.MinimumFor("Microsoft.Extensions.Hosting.Internal.Host")); // defaults, not floors
        Assert.Equal(LogEventLevel.Information, error.MinimumFor("Microsoft.Hosting.Lifetime"));
    }

    [Fact]
    public void ASourceEntry_OfEqualOrGreaterLength_OverridesABuiltInDefault()
    {
        var levels = Resolve("""{ "Sources": { "Microsoft": "Debug", "Microsoft.Hosting.Lifetime": "Error" } }""");
        var shorter = Resolve("""{ "Sources": { "Microsoft": "Debug" } }""");

        Assert.Equal(LogEventLevel.Debug, levels.MinimumFor("Microsoft.Extensions.Hosting.Internal.Host"));
        Assert.Equal(LogEventLevel.Error, levels.MinimumFor("Microsoft.Hosting.Lifetime"));
        Assert.Equal(LogEventLevel.Information, shorter.MinimumFor("Microsoft.Hosting.Lifetime")); // the longer default wins
        Assert.Equal(LogEventLevel.Debug, shorter.MinimumFor("Microsoft.Extensions.Http"));
    }

    [Fact]
    public void FatalLifecycleAndLevelChangeEvents_AlwaysPass()
    {
        var levels = Resolve("""{ "MinimumLevel": "Fatal", "Sources": { "HyperVolume.Agent.Hosting": "Fatal" } }""");

        Assert.True(levels.IsEnabled(Event(LogEventLevel.Fatal, "Anything")));
        Assert.True(levels.IsEnabled(Event(LogEventLevel.Information, typeof(AgentLifecycle).FullName!)));
        Assert.True(levels.IsEnabled(Event(LogEventLevel.Information, typeof(LogLevelController).FullName!, change: true)));
        Assert.False(levels.IsEnabled(Event(LogEventLevel.Information, typeof(LogLevelController).FullName!)));
        Assert.False(levels.IsEnabled(Event(LogEventLevel.Error, "Anything")));
    }

    [Fact]
    public void Lowest_IsTheLowestWanted_ButNeverAboveInformation()
    {
        Assert.Equal(LogEventLevel.Information, Resolve("""{ "MinimumLevel": "Error" }""").Lowest);
        Assert.Equal(LogEventLevel.Information, Resolve("""{ "MinimumLevel": "Information" }""").Lowest);
        Assert.Equal(LogEventLevel.Verbose, Resolve("""{ "MinimumLevel": "Warning", "Sources": { "A.B": "Verbose" } }""").Lowest);
        Assert.Equal(LogEventLevel.Debug, Resolve("""{ "MinimumLevel": "Debug" }""").Lowest);
    }

    [Fact]
    public void ExpiredClusterBlock_CountsAsAbsent()
    {
        var levels = Resolve("""{ "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T11:59:59Z", "Sources": { "A.B": "Verbose" } }""");

        Assert.Equal(LogEventLevel.Information, levels.Default);
        Assert.Equal("agent.json", levels.Origin);
        Assert.Empty(levels.Sources);
        Assert.Null(levels.ExpiresUtc);
    }

    [Fact]
    public void ExpiredHostBlock_FallsBackToTheClusterWideOne()
    {
        var levels = Resolve("""{ "MinimumLevel": "Debug", "Hosts": { "hv01": { "MinimumLevel": "Verbose", "ExpiresUtc": "2026-12-04T12:00:00Z" } } }""");

        Assert.Equal(LogEventLevel.Debug, levels.Default);
        Assert.Equal("cluster.json", levels.Origin);
    }

    [Fact]
    public void BothBlocksExpired_IsTheBootstrapLevel_AndTheEarliestExpiryIsReported()
    {
        const string Json = """{ "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T13:00:00Z", "Hosts": { "hv01": { "MinimumLevel": "Verbose", "ExpiresUtc": "2026-12-04T12:30:00Z" } } }""";

        var before = Resolve(Json);
        var between = Resolve(Json, now: new DateTimeOffset(2026, 12, 4, 12, 45, 0, TimeSpan.Zero));
        var after = Resolve(Json, now: new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero));

        Assert.Equal(LogEventLevel.Verbose, before.Default);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 12, 30, 0, TimeSpan.Zero), before.ExpiresUtc);
        Assert.Equal(LogEventLevel.Debug, between.Default);
        Assert.Equal(LogEventLevel.Information, after.Default);
        Assert.Equal("agent.json", after.Origin);
    }

    [Fact]
    public void ABlocksExpiry_CountsOnlyWhenTheBlockDecidesSomethingHere()
    {
        const string Json = """
            {
              "MinimumLevel": "Debug", "ExpiresUtc": "2026-12-04T13:00:00Z", "Sources": { "A.B": "Verbose" },
              "Hosts": { "hv01": { "MinimumLevel": "Warning", "Sources": { "A.B": "Error" } } }
            }
            """;

        var hv01 = Resolve(Json, "hv01");
        var hv02 = Resolve(Json, "hv02");

        Assert.Null(hv01.ExpiresUtc); // the cluster block's default and its only source are both overridden on hv01
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero), hv02.ExpiresUtc);
        Assert.Equal(new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero),
            Resolve("""{ "ExpiresUtc": "2026-12-04T13:00:00Z", "Sources": { "C.D": "Verbose" }, "Hosts": { "hv01": { "MinimumLevel": "Warning" } } }""").ExpiresUtc);
    }

    [Fact]
    public void TheAuditLogger_NeverDropsInformation_AtWarningOrAbove()
    {
        var sink = new ListLogSink();
        using var logger = LoggingSetup.CommandConfiguration(new LoggingOptions { MinimumLevel = LogEventLevel.Error }).WriteTo.Sink(sink).CreateLogger();

        logger.Information("audit line");
        logger.Debug("debug line");

        Assert.Equal(["audit line"], sink.Events.Select(e => e.RenderMessage()));
        Assert.Equal(LogEventLevel.Information, LoggingSetup.AuditLevel(LogEventLevel.Fatal));
        Assert.Equal(LogEventLevel.Debug, LoggingSetup.AuditLevel(LogEventLevel.Debug));
    }

    // ---- Shape ----

    [Theory]
    [InlineData("\"LogLevels\": \"Debug\"", "LogLevels must be a JSON object ({ … }) (got a single value).")]
    [InlineData("\"LogLevels\": { \"Hosts\": { \"hv01\": \"Debug\" } }", "LogLevels:Hosts:hv01 must be a JSON object ({ … }) (got a single value).")]
    [InlineData("\"LogLevels\": { \"MinimumLevel\": {} }", "LogLevels:MinimumLevel must be a single value (a string, number, true/false or null) (got an object).")]
    [InlineData("\"LogLevels\": { \"Sources\": \"Debug\" }", "LogLevels:Sources must be a JSON object ({ … }) (got a single value).")]
    [InlineData("\"LogLevels\": { \"Sources\": { \"A.B\": [ \"Debug\" ] } }", "LogLevels:Sources:A.B must be a single value (a string, number, true/false or null) (got an array).")]
    [InlineData("\"Capacity\": \"x\"", "Capacity must be a JSON object ({ … }) (got a single value).")]
    [InlineData("\"Capacity\": [ 10 ]", "Capacity must be a JSON object ({ … }) (got an array).")]
    [InlineData("\"Reconciler\": { \"AllowedVmNamePatterns\": \"*\" }", "Reconciler:AllowedVmNamePatterns must be a JSON array ([ … ]) (got a single value).")]
    [InlineData("\"Reconciler\": { \"AllowedVmNamePatterns\": [ { \"x\": 1 } ] }", "Reconciler:AllowedVmNamePatterns[0] must be a single value (a string, number, true/false or null) (got an object).")]
    [InlineData("\"Pools\": { \"Overrides\": [ \"prod\" ] }", "Pools:Overrides[0] must be a JSON object ({ … }) (got a single value).")]
    [InlineData("\"Pools\": { \"Default\": { \"QuotaGB\": { \"a\": 1 } } }", "Pools:Default:QuotaGB must be a single value (a string, number, true/false or null) (got an object).")]
    public void WronglyShapedValues_AreErrors_WithTheirPath(string section, string error)
    {
        var errors = Assert.IsType<ClusterSettingsInvalid>(ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes($$"""{ "schemaVersion": 1, {{section}} }""")).Value).Errors;

        Assert.Contains(error, errors);
    }

    [Fact]
    public void NullsAndTheDefaultDocument_HaveTheRightShape()
    {
        Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("c.json", Encoding.UTF8.GetBytes(ClusterSettingsLoader.DefaultDocument())).Value);
        Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("c.json", Encoding.UTF8.GetBytes(
            """{ "schemaVersion": 1, "Capacity": null, "Pools": { "Default": null, "Overrides": null }, "LogLevels": { "Hosts": { "hv01": null } } }""")).Value);
    }

    // ---- Validation ----

    [Fact]
    public void EveryProblem_IsReportedTogether_WithItsPath()
    {
        var errors = Errors("""
            {
              "MinimumLevel": "Loud",
              "ExpiresUtc": "tomorrow",
              "Sources": { "Foo..Bar": "Debug", ".Lead": "Debug", "Trail.": "Debug", "Has-Dash": "Debug", "Ok.Prefix": "3", "Ok.Other": "Dbg" },
              "Hosts": {
                "hv01": { "MinimumLevel": "Verbose", "ExpiresUtc": "2026-12-04T15:00:00+01:00", "Sources": { "Foo..Bar": "Debug" } },
                "bad_host": { "MinimumLevel": "Debug" }
              }
            }
            """);

        Assert.Contains("LogLevels:MinimumLevel 'Loud' is not a valid level (Verbose, Debug, Information, Warning, Error, Fatal).", errors);
        Assert.Contains(errors, e => e.StartsWith("LogLevels:ExpiresUtc 'tomorrow' is not a valid time", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:Foo..Bar is not a valid source prefix", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:.Lead is not a valid source prefix", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:Trail. is not a valid source prefix", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:Has-Dash is not a valid source prefix", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:Ok.Prefix '3' is not a valid level", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Sources:Ok.Other 'Dbg' is not a valid level", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Hosts:hv01:ExpiresUtc '2026-12-04T15:00:00+01:00' is not a valid time", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Hosts:hv01:Sources:Foo..Bar is not a valid source prefix", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("LogLevels:Hosts:bad_host is not a valid host name", StringComparison.Ordinal));
        Assert.Equal(11, errors.Count);
    }

    [Fact]
    public void Limits_AreEnforced()
    {
        var sources = string.Join(", ", Enumerable.Range(0, ResolvedLogLevels.MaxSourcesPerBlock + 1).Select(i => $"\"S{i}\": \"Debug\""));
        var hosts = string.Join(", ", Enumerable.Range(0, ResolvedLogLevels.MaxHosts + 1).Select(i => $"\"h{i}\": {{ \"MinimumLevel\": \"Debug\" }}"));
        var longPrefix = string.Join(".", Enumerable.Repeat("abcdefgh", 30));
        var longHost = new string('h', 64);

        var errors = Errors($$"""{ "Sources": { {{sources}}, "{{longPrefix}}": "Debug" }, "Hosts": { {{hosts}}, "{{longHost}}": { "MinimumLevel": "Debug" } } }""");

        Assert.Contains("LogLevels:Sources has 66 entries; at most 64 are allowed.", errors);
        Assert.Contains("LogLevels:Hosts names 258 hosts; at most 256 are allowed.", errors);
        Assert.Contains(errors, e => e.StartsWith($"LogLevels:Sources:{longPrefix} is not a valid source prefix: it is longer than 256", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith($"LogLevels:Hosts:{longHost} is not a valid host name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("2026-12-04T15:00:00Z")]
    [InlineData("2026-12-04T15:00:00.5Z")]
    [InlineData("2026-12-04T15:00:00.1234567Z")]
    public void IsoUtcTimes_AreValid(string time)
    {
        Assert.IsType<ClusterSettingsLoaded>(Load($$"""{ "MinimumLevel": "Debug", "ExpiresUtc": "{{time}}" }""").Value);
    }

    [Theory]
    [InlineData("2026-12-04 15:00:00Z")]
    [InlineData("2026-12-04T15:00Z")]
    [InlineData("2026-12-04T15:00:00")]
    [InlineData("12/04/2026 15:00")]
    [InlineData("2026-12-04")]
    public void NonIsoOrNonUtcTimes_AreInvalid(string time)
    {
        Assert.Single(Errors($$"""{ "MinimumLevel": "Debug", "ExpiresUtc": "{{time}}" }"""));
    }

    [Fact]
    public void NullsAndEmptyBlocks_MeanAbsent()
    {
        var levels = Resolve("""{ "MinimumLevel": null, "ExpiresUtc": null, "Sources": {}, "Hosts": { "hv01": { "MinimumLevel": "Debug", "ExpiresUtc": null, "Sources": {} } } }""");

        Assert.Equal(LogEventLevel.Debug, levels.Default);
        Assert.Null(levels.ExpiresUtc);
    }

    [Fact]
    public void ConfigValidate_ReportsEveryLogLevelsProblem_ExitOne()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("cluster.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "LogLevels": { "MinimumLevel": "Loud", "Hosts": { "hv01": { "Sources": { "A..B": "Debug" } } } } }""");
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(1, ConfigValidateCommand.Run(["validate", path], output, error));

        var text = output + error.ToString();
        Assert.Contains("LogLevels:MinimumLevel 'Loud' is not a valid level", text, StringComparison.Ordinal);
        Assert.Contains("LogLevels:Hosts:hv01:Sources:A..B is not a valid source prefix", text, StringComparison.Ordinal);
    }

    // ---- Unknown keys and binding ----

    [Fact]
    public void UnknownKeys_InsideLogLevels_AreReported_ButSourceAndHostNamesAreData()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load("""
            {
              "MinimumLevel": "Debug",
              "Bogus": 1,
              "Sources": { "HyperVolume.Agent.Leases": "Verbose" },
              "Hosts": { "hv01": { "MinimumLevel": "Debug", "Colour": "red", "Sources": { "HyperVolume.Agent.Pools": "Debug" } } }
            }
            """).Value);

        Assert.Equal(["LogLevels:Bogus", "LogLevels:Hosts:hv01:Colour"], loaded.UnknownKeys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LogLevels_ReachesTheOptionsMonitor_ThroughTheProvider()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "MinimumLevel": "Debug", "Hosts": { "hv01": { "Sources": { "A.B": "Verbose" } } } }""").Value);
        var provider = new ClusterConfigurationProvider();
        using var services = new ServiceCollection().AddClusterOptions(provider).BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<LogLevelsOptions>>();

        provider.Apply(loaded.Data);

        var options = monitor.CurrentValue;
        Assert.Equal("Debug", options.MinimumLevel);
        Assert.Equal("Verbose", options.Hosts!["hv01"].Sources!["A.B"]);
        Assert.Contains("LogLevels", ClusterSettingsLoader.ChangedSections(null, loaded.Data));
    }

    [Fact]
    public void AnAgentJsonWithLogLevels_IsNotTreatedAsLegacyClusterSections()
    {
        var loaded = Assert.IsType<SettingsLoaded>(SettingsLoader.FromJson("agent.json", Encoding.UTF8.GetBytes("""
            { "Agent": { "Port": 54810 }, "LogLevels": { "MinimumLevel": "Debug" } }
            """)).Value);

        Assert.False(loaded.Legacy.Any);
        Assert.DoesNotContain("LogLevels", ClusterSettings.LegacyLocalSectionNames);
    }

    [Fact]
    public void TheSeed_HasNoLogLevels()
    {
        Assert.DoesNotContain("LogLevels", ClusterSettingsLoader.DefaultDocument(), StringComparison.Ordinal);
    }

    private static LogEvent Event(LogEventLevel level, string source, bool change = false)
    {
        var properties = new List<LogEventProperty> { new(LogLevelPolicy.SourceContextProperty, new ScalarValue(source)) };
        if (change)
        {
            properties.Add(new LogEventProperty(LogLevelPolicy.LevelChangeProperty, new ScalarValue(true)));
        }

        return new LogEvent(Now, level, null, new Serilog.Parsing.MessageTemplateParser().Parse("x"), properties);
    }
}
