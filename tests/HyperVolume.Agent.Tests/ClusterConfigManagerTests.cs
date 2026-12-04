using System.Text;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// Shared cluster.json: seeding, polling, validation before apply, last-known-good and the startup fallbacks.
/// Each "agent" is a manager wired to the real <see cref="ClusterConfigurationProvider"/> and options monitors.
/// </summary>
public sealed class ClusterConfigManagerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeRootState _rootState;

    public ClusterConfigManagerTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        _rootState = new FakeRootState(Root);
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("csv", "hypervolume");

    private string SharedPath => ClusterConfigManager.SharedPath(Root);

    private sealed class Agent(ClusterConfigManager manager, ServiceProvider services, ListLogger<ClusterConfigManager> log, string lastGood) : IDisposable
    {
        public ClusterConfigManager Manager => manager;

        public ListLogger<ClusterConfigManager> Log => log;

        public string LastGoodPath => lastGood;

        public IOptionsMonitor<T> Monitor<T>() => services.GetRequiredService<IOptionsMonitor<T>>();

        public IEnumerable<LogEntry> Logged(LogLevel level) => log.Entries.Where(e => e.Level == level);

        public Task StartAsync() => manager.LoadAtStartupAsync(CancellationToken.None);

        public Task PollAsync() => manager.PollAsync(CancellationToken.None);

        public void Dispose()
        {
            manager.Dispose();
            services.Dispose();
        }
    }

    private Agent NewAgent(string name = "host-a", string? localSettingsJson = null, IVhdRootState? root = null)
    {
        var settingsPath = _temp.Combine(name, "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        var settings = localSettingsJson is null
            ? new SettingsLoaded(settingsPath, FileExists: false, AgentSettings.Defaults())
            : Assert.IsType<SettingsLoaded>(SettingsLoader.FromJson(settingsPath, Encoding.UTF8.GetBytes(localSettingsJson)).Value);
        var provider = new ClusterConfigurationProvider();
        var services = new ServiceCollection().AddClusterOptions(provider).BuildServiceProvider();
        var files = ClusterConfigFiles.BesideSettings(settingsPath);
        var log = new ListLogger<ClusterConfigManager>();
        var manager = new ClusterConfigManager(
            settings.Settings.Agent, settings, files, root ?? _rootState, provider, new PlainPoolFolderCreator(), _time, log);
        return new Agent(manager, services, log, files.LastGoodPath);
    }

    private void WriteShared(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SharedPath)!);
        File.WriteAllText(SharedPath, json);
    }

    private static string Cluster(int ttl = 120, int renew = 30, string extra = "") =>
        $$"""{ "schemaVersion": 1, "Leases": { "TtlSeconds": {{ttl}}, "RenewIntervalSeconds": {{renew}} }{{extra}} }""";

    // ---- Seeding ----

    [Fact]
    public async Task MissingClusterJson_IsSeededFromDefaults_Applied_AndCopiedToLastKnownGood()
    {
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.True(File.Exists(SharedPath));
        var status = agent.Manager.Current;
        Assert.Equal(ClusterConfigSource.Shared, status.Source);
        Assert.Equal(ClusterSettingsLoader.HashOf(File.ReadAllBytes(SharedPath)), status.Hash);
        Assert.Equal(1, status.SchemaVersion);
        Assert.Equal(_time.GetUtcNow(), status.AppliedAtUtc);
        Assert.Equal(File.ReadAllBytes(SharedPath), File.ReadAllBytes(agent.LastGoodPath));
        Assert.True(agent.Monitor<PoolsOptions>().CurrentValue.Default.Enabled);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SharedPath)!, "*.tmp"));
    }

    [Fact]
    public async Task SeedingFromLegacyLocalSections_PreservesPoolsAndQuotas()
    {
        using var agent = NewAgent(localSettingsJson: """
            {
              "Agent": { "Port": 54810 },
              "Pools": { "Default": { "Enabled": false }, "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-k3s-*" ] } ] },
              "Capacity": { "ReservePercent": 20 }
            }
            """);

        await agent.StartAsync();

        var shared = (JsonObject)JsonNode.Parse(File.ReadAllText(SharedPath))!;
        Assert.Equal(1, (int)shared["schemaVersion"]!);
        Assert.Equal("prod-k3s", (string?)shared["Pools"]!["Overrides"]![0]!["Name"]);
        var pools = agent.Monitor<PoolsOptions>().CurrentValue;
        Assert.False(pools.Default.Enabled);
        Assert.Equal(2000, Assert.Single(pools.EffectiveOverrides).QuotaGB);
        Assert.Equal(20, agent.Monitor<CapacityOptions>().CurrentValue.ReservePercent);
    }

    [Fact]
    public async Task InvalidLegacyLocalSections_AreNotSeeded_AndNothingIsApplied()
    {
        using var agent = NewAgent(localSettingsJson: """{ "Pools": { "Overrides": [ { "Name": "con" } ] } }""");

        await agent.StartAsync();

        Assert.False(File.Exists(SharedPath));
        Assert.Equal(ClusterConfigSource.None, agent.Manager.Current.Source);
        Assert.Contains(agent.Logged(LogLevel.Error), e => e.Message.Contains("'con'", StringComparison.Ordinal));
    }

    [WindowsFileRaceFact("an atomic no-overwrite rename (MoveFileEx without REPLACE_EXISTING) to pick one seed")]
    public async Task SeedingRace_CreatesExactlyOneClusterJson_AndEveryHostAppliesIt()
    {
        // The hosts seed different content (odd ones from legacy local sections), so a second "winning" move would replace
        // a file another host has already applied. On Linux two moves can both pass .NET's existence check and rename.
        // The barrier starts every host's seeding at once, so the move race is actually run, not left to scheduling.
        var agents = Enumerable.Range(0, 8).Select(i => NewAgent($"host-{i}", i % 2 == 0 ? null : """{ "Capacity": { "ReservePercent": 30 } }""")).ToList();
        try
        {
            using var barrier = new Barrier(agents.Count);
            await Task.WhenAll(agents.Select(a => Task.Factory.StartNew(
                () =>
                {
                    barrier.SignalAndWait(); // own threads (LongRunning): waiting here holds no thread-pool thread
                    return a.StartAsync();
                },
                TaskCreationOptions.LongRunning).Unwrap()));

            Assert.Equal([SharedPath], Directory.GetFiles(Path.GetDirectoryName(SharedPath)!));
            var hash = ClusterSettingsLoader.HashOf(File.ReadAllBytes(SharedPath));
            Assert.All(agents, a => Assert.Equal(hash, a.Manager.Current.Hash));
        }
        finally
        {
            agents.ForEach(a => a.Dispose());
        }
    }

    [Fact]
    public async Task SharedFileHeldBrieflyByAScanner_IsStillAppliedAtStartup()
    {
        // A file another host just created is often opened for a moment by an antivirus or backup scanner; startup must
        // not give up at once and run with no settings until the next poll (seen on Windows CI in the seeding race).
        WriteShared(Cluster(ttl: 300, renew: 60));
        var expected = ClusterSettingsLoader.HashOf(File.ReadAllBytes(SharedPath));
        using var agent = NewAgent();
        var held = new FileStream(SharedPath, FileMode.Open, FileAccess.Read, FileShare.None);
        // A dedicated thread, not a thread-pool task: on a busy CI runner the pool can be slow to run a continuation,
        // which would hold the file longer than the retry window (seen on Windows CI).
        var release = new Thread(() =>
        {
            Thread.Sleep(TimeSpan.FromMilliseconds(150));
            held.Dispose();
        }) { IsBackground = true };
        release.Start();

        await agent.StartAsync();
        release.Join();

        Assert.Equal(expected, agent.Manager.Current.Hash);
        Assert.Equal(ClusterConfigSource.Shared, agent.Manager.Current.Source);
    }

    [Fact]
    public async Task ExistingClusterJson_IsNeverOverwrittenBySeeding_AndLocalSectionsAreIgnoredWithOneWarning()
    {
        WriteShared(Cluster(ttl: 300, renew: 60));
        using var agent = NewAgent(localSettingsJson: """{ "Leases": { "TtlSeconds": 600, "RenewIntervalSeconds": 60 }, "Pools": { } }""");

        await agent.StartAsync();
        await agent.PollAsync();

        Assert.Equal(300, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        var warning = Assert.Single(agent.Logged(LogLevel.Warning), e => e.Message.Contains("still contains cluster sections", StringComparison.Ordinal));
        Assert.Contains("Leases", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Pools", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RootUnavailable_SeedsNothing()
    {
        _rootState.Available = false;
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.False(Directory.Exists(VolumeFiles.ConfigFolderPath(Root)));
    }

    [Fact]
    public async Task MarkerMissing_SeedsNothing()
    {
        File.Delete(VhdRootMarker.PathFor(Root));
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.False(Directory.Exists(VolumeFiles.ConfigFolderPath(Root)));
    }

    // ---- Polling and hot reload ----

    [Fact]
    public async Task ValidChange_IsAppliedOnNextPoll_AndRaisesOnChange()
    {
        WriteShared(Cluster(ttl: 120));
        using var agent = NewAgent();
        await agent.StartAsync();
        var leaseChanges = 0;
        var poolChanges = 0;
        using var a = agent.Monitor<LeasesOptions>().OnChange((_, _) => Interlocked.Increment(ref leaseChanges));
        using var b = agent.Monitor<PoolsOptions>().OnChange((_, _) => Interlocked.Increment(ref poolChanges));
        var before = agent.Manager.Current.Hash;
        ClusterConfigStatus? raised = null;
        agent.Manager.Applied += s => raised = s;

        WriteShared(Cluster(ttl: 300, renew: 60));
        await agent.PollAsync();

        Assert.Equal(300, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        Assert.True(leaseChanges >= 1);
        Assert.True(poolChanges >= 1);
        Assert.NotEqual(before, agent.Manager.Current.Hash);
        Assert.Equal(agent.Manager.Current, raised);
        Assert.Contains(agent.Logged(LogLevel.Information), e => e.Message.Contains(before!, StringComparison.Ordinal)
                                                                 && e.Message.Contains(agent.Manager.Current.Hash!, StringComparison.Ordinal)
                                                                 && e.Message.Contains("Leases", StringComparison.Ordinal));
        Assert.Equal(File.ReadAllBytes(SharedPath), File.ReadAllBytes(agent.LastGoodPath));
    }

    [Fact]
    public async Task UnchangedFile_IsNotReapplied()
    {
        WriteShared(Cluster());
        using var agent = NewAgent();
        await agent.StartAsync();
        var applied = 0;
        agent.Manager.Applied += _ => applied++;

        await agent.PollAsync();
        await agent.PollAsync();

        Assert.Equal(0, applied);
    }

    [Fact]
    public async Task LogLevels_AreAppliedLive_AndAnInvalidChangeKeepsTheOldLevel()
    {
        using var agent = NewAgent();
        WriteShared(Cluster());
        await agent.StartAsync();
        var state = Hosting.LogLevelState.ForBootstrap(Serilog.Events.LogEventLevel.Information);
        var logs = new ListLogger<Hosting.LogLevelController>();
        using var controller = new Hosting.LogLevelController(agent.Monitor<LogLevelsOptions>(), new LoggingOptions(),
            new Hosting.HostIdentity("hv01", "hv01.example.test"), state, _time, logs);
        await controller.StartAsync(CancellationToken.None);
        Assert.Equal(Serilog.Events.LogEventLevel.Information, state.Current.Default);

        WriteShared(Cluster(extra: """, "LogLevels": { "MinimumLevel": "Debug", "Hosts": { "hv01": { "Sources": { "HyperVolume.Agent.Leases": "Verbose" } } } }"""));
        await agent.PollAsync();

        Assert.Equal(Serilog.Events.LogEventLevel.Debug, state.Current.Default);
        Assert.Equal(Serilog.Events.LogEventLevel.Verbose, state.Switch.MinimumLevel);
        Assert.Equal(Serilog.Events.LogEventLevel.Verbose, state.Current.MinimumFor("HyperVolume.Agent.Leases.LeaseStore"));
        Assert.Contains(agent.Logged(LogLevel.Information), e => e.Message.Contains("LogLevels", StringComparison.Ordinal)); // changed sections

        WriteShared(Cluster(extra: """, "LogLevels": { "MinimumLevel": "Loud" }"""));
        await agent.PollAsync();

        Assert.Equal(Serilog.Events.LogEventLevel.Debug, state.Current.Default);
        var error = Assert.Single(agent.Logged(LogLevel.Error));
        Assert.Contains("LogLevels:MinimumLevel 'Loud' is not a valid level", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidChange_KeepsCurrentConfig_WithOneError_UntilFixed()
    {
        WriteShared(Cluster(ttl: 120));
        using var agent = NewAgent();
        await agent.StartAsync();
        var good = agent.Manager.Current;
        var lastGood = File.ReadAllBytes(agent.LastGoodPath);

        WriteShared(Cluster(ttl: 120, extra: """, "Pools": { "Overrides": [ { "Name": "con" }, { "Name": "a" }, { "Name": "A" } ] }"""));
        await agent.PollAsync();
        await agent.PollAsync();
        await agent.PollAsync();

        Assert.Equal(good, agent.Manager.Current);
        Assert.Equal(120, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        var error = Assert.Single(agent.Logged(LogLevel.Error));
        Assert.Contains("'con'", error.Message, StringComparison.Ordinal);
        Assert.Contains("Pools:Overrides[2]:Name 'A'", error.Message, StringComparison.Ordinal); // the duplicate too: every problem in one Error
        Assert.Equal(lastGood, File.ReadAllBytes(agent.LastGoodPath));

        WriteShared(Cluster(ttl: 240, renew: 60));
        await agent.PollAsync();

        Assert.Equal(240, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        Assert.NotEqual(good.Hash, agent.Manager.Current.Hash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"schemaVersion\": 1, \"Leases\": { \"TtlSeconds\": 3")]
    [InlineData("\u0000\u0000\u0000\u0000")]
    [InlineData("not json at all")]
    public async Task TruncatedOrGarbageContent_IsInvalid_AndRetried(string content)
    {
        WriteShared(Cluster(ttl: 120));
        using var agent = NewAgent();
        await agent.StartAsync();
        var good = agent.Manager.Current;

        WriteShared(content);
        await agent.PollAsync();

        Assert.Equal(good, agent.Manager.Current);
        Assert.Single(agent.Logged(LogLevel.Error));

        WriteShared(Cluster(ttl: 360, renew: 60));
        await agent.PollAsync();

        Assert.Equal(360, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
    }

    [Fact]
    public async Task UnknownKeys_AreIgnored_WithDebugLog()
    {
        WriteShared(Cluster(extra: """, "Future": { "Knob": 1 }"""));
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.Equal(ClusterConfigSource.Shared, agent.Manager.Current.Source);
        Assert.Contains(agent.Logged(LogLevel.Debug), e => e.Message.Contains("Future", StringComparison.Ordinal));
        Assert.DoesNotContain(agent.Logged(LogLevel.Warning), e => e.Message.Contains("Future", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HigherSchemaVersion_LogsWarning_AndAppliesKnownKeys()
    {
        WriteShared("""{ "schemaVersion": 2, "Leases": { "TtlSeconds": 300, "RenewIntervalSeconds": 60 }, "NewThing": {} }""");
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.Equal(300, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        Assert.Equal(2, agent.Manager.Current.SchemaVersion);
        Assert.Contains(agent.Logged(LogLevel.Warning), e => e.Message.Contains("schemaVersion 2", StringComparison.Ordinal));
    }

    // ---- Startup fallbacks ----

    [Fact]
    public async Task Startup_RootUnavailable_UsesLastKnownGood_WithWarning_ThenSwitchesToShared()
    {
        WriteShared(Cluster(ttl: 300, renew: 60));
        using (var first = NewAgent())
        {
            await first.StartAsync();
        }

        _rootState.Available = false;
        using var agent = NewAgent();
        await agent.StartAsync();

        Assert.Equal(ClusterConfigSource.LastKnownGood, agent.Manager.Current.Source);
        Assert.Equal(300, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
        Assert.Contains(agent.Logged(LogLevel.Warning), e => e.Message.Contains("last-known-good", StringComparison.Ordinal));

        _rootState.Available = true;
        await agent.PollAsync();

        Assert.Equal(ClusterConfigSource.Shared, agent.Manager.Current.Source);
    }

    [Fact]
    public async Task Startup_SharedInvalid_UsesLastKnownGood()
    {
        WriteShared(Cluster(ttl: 300, renew: 60));
        using (var first = NewAgent())
        {
            await first.StartAsync();
        }

        WriteShared("{ broken");
        using var agent = NewAgent();
        await agent.StartAsync();

        Assert.Equal(ClusterConfigSource.LastKnownGood, agent.Manager.Current.Source);
        Assert.Equal(300, agent.Monitor<LeasesOptions>().CurrentValue.TtlSeconds);
    }

    [Fact]
    public async Task Startup_NoSharedAndNoLastKnownGood_IsNone_ThenRecovers()
    {
        _rootState.Available = false;
        using var agent = NewAgent();

        await agent.StartAsync();

        Assert.Equal(ClusterConfigStatus.None, agent.Manager.Current);
        Assert.False(agent.Manager.Current.HasConfig);
        Assert.True(agent.Manager.WhenFirstLoaded.IsCompleted);
        Assert.Contains(agent.Logged(LogLevel.Warning), e => e.Message.Contains("No cluster settings", StringComparison.Ordinal));

        _rootState.Available = true;
        await agent.PollAsync();

        Assert.Equal(ClusterConfigSource.Shared, agent.Manager.Current.Source);
    }

    [Fact]
    public async Task Startup_InvalidLastKnownGood_IsNotUsed()
    {
        _rootState.Available = false;
        using var agent = NewAgent();
        File.WriteAllText(agent.LastGoodPath, "{ \"schemaVersion\": 1, \"Leases\": { \"TtlSeconds\": 1 } }");

        await agent.StartAsync();

        Assert.Equal(ClusterConfigSource.None, agent.Manager.Current.Source);
        Assert.Contains(agent.Logged(LogLevel.Error), e => e.Message.Contains("last-known-good", StringComparison.Ordinal));
    }

    // ---- Reserved folders ----

    [Theory]
    [InlineData("_config")]
    [InlineData("_hosts")]
    [InlineData("_CONFIG")]
    [InlineData("_keys")]
    [InlineData("_Keys")]
    [InlineData("_support")]
    [InlineData("_SUPPORT")]
    public void ReservedFolders_AreNeverPools(string folder)
    {
        Assert.True(VolumeFiles.IsReservedFolder(folder));
        Assert.Null(VolumeFiles.PoolFolderOrNull(folder));
    }

    [Fact]
    public void DefaultPoolFolder_IsStillAPool()
    {
        Assert.Equal("_default", VolumeFiles.PoolFolderOrNull("_default"));
    }
}
