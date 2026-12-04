using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests;

public sealed class PoolCommandTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;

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
    private readonly FakeHyperVHost _hyperV = new();
    private readonly FakeAclVerifier _acl = new();

    public PoolCommandTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        WriteConfig(BaseConfig);
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string ConfigPath => ClusterConfigManager.SharedPath(Root);

    private void WriteConfig(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, json);
    }

    private JsonObject Config => (JsonObject)JsonNode.Parse(File.ReadAllText(ConfigPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })!;

    private ClusterSettings Settings => Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.Load(ConfigPath).Value).Settings;

    private PoolOverrideOptions Override(string name) => Settings.Pools.EffectiveOverrides.Single(o => o!.Name == name)!;

    /// <summary>A volume file of the given virtual size in a pool folder.</summary>
    private void Volume(string pool, string name, long virtualBytes)
    {
        var path = Path.Combine(Root, pool, name + ".vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        _hyperV.VirtualSizes[path] = virtualBytes;
    }

    private sealed record CommandRun(int ExitCode, string Output, string Error, ListLogSink Log)
    {
        public IEnumerable<string> LogMessages => Log.Events.Select(e => e.RenderMessage());
    }

    /// <summary>Replaces the cluster.json save (to make it fail).</summary>
    private Func<string, JsonObject, CancellationToken, Task<ClusterConfigSaveResult>>? _save;

    private async Task<CommandRun> Pool(bool elevated, TimeSpan? lockTimeout, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var context = new PoolCommandContext(settingsPath, "hv01", new ManualTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)),
            () => elevated, _hyperV, _acl, log, output, error, @"CONTOSO\admin1")
        {
            ConfigLockTimeout = lockTimeout ?? TimeSpan.FromSeconds(2),
            QuotaLockTimeout = TimeSpan.FromSeconds(1),
            SaveConfig = _save ?? ClusterConfigEditor.SaveAsync,
        };
        var code = await PoolCommand.RunAsync(args, context);
        return new CommandRun(code, output.ToString(), error.ToString(), sink);
    }

    private Task<CommandRun> Pool(params string[] args) => Pool(true, null, args);

    // ---- Usage ----

    [Theory]
    [InlineData]
    [InlineData("frobnicate")]
    [InlineData("add")]
    [InlineData("add", "--quota", "5")]
    [InlineData("add", "team", "--quota", "abc")]
    [InlineData("add", "team", "--quota", "0")]
    [InlineData("add", "team", "--quota", "none")]
    [InlineData("add", "team", "--quota", "5", "--quota", "6")]
    [InlineData("add", "team", "--pattern")]
    [InlineData("set")]
    [InlineData("set", "prod")]
    [InlineData("set", "prod", "--suspend", "--resume")]
    [InlineData("set", "prod", "--bogus", "1")]
    [InlineData("remove")]
    [InlineData("remove", "prod", "--force")]
    [InlineData("add-pattern", "prod")]
    [InlineData("add-pattern", "prod", "x-*", "--position", "0")]
    [InlineData("remove-pattern", "prod", "x-*", "--position", "1")]
    [InlineData("resolve")]
    [InlineData("default")]
    [InlineData("allow-implicit", "maybe")]
    [InlineData("list", "extra")]
    public async Task BadArguments_AreUsageErrors_AndChangeNothing(params string[] args)
    {
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool(args);

        Assert.Equal(PoolCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Usage", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Theory]
    [InlineData("_default")]
    [InlineData("default")]
    [InlineData("DEFAULT")]
    public async Task TheDefaultPoolByName_IsRefused_LikeAuth(string name)
    {
        var run = await Pool("set", name, "--quota", "5");

        Assert.Equal(PoolCommand.ExitUsage, run.ExitCode);
        Assert.Contains("omitting the pool name", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_PrintsUsage()
    {
        var run = await Pool("--help");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("pool add <name>", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotElevated_IsRefused()
    {
        var run = await Pool(false, null, "add", "team");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("elevated", run.Error, StringComparison.Ordinal);
    }

    // ---- Safe editing ----

    [Fact]
    public async Task Add_WritesAValidFile_KeepingUnknownKeysAndOrder_AndAudits()
    {
        var run = (await Pool("add", "Team-A", "--quota", "50", "--pattern", "team-a-*", "--pattern", "ta-?", "--max-volume", "20",
            "--max-volumes", "10", "--description", "Team A's UAT cluster"));

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        var team = Override("team-a");
        Assert.Equal(50, team.QuotaGB);
        Assert.Equal(20, team.MaxVolumeGB);
        Assert.Equal(10, team.MaxVolumes);
        Assert.False(team.Suspended);
        Assert.Equal("Team A's UAT cluster", team.Description);
        Assert.Equal(["team-a-*", "ta-?"], team.VmNamePatterns);
        Assert.Equal("kept", Config["Pools"]!["Overrides"]![0]!["Custom"]!.GetValue<string>());
        Assert.True(Config["ExtraTopLevel"]!["kept"]!.GetValue<bool>());
        Assert.Equal(["schemaVersion", "Leases", "Reconciler", "Pools", "Capacity", "ExtraTopLevel"], Config.Select(p => p.Key));
        Assert.Contains(run.LogMessages, m => m.Contains("Added pool 'team-a'", StringComparison.Ordinal) && m.Contains(@"CONTOSO\admin1", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!, "*.tmp"));
        Assert.False(File.Exists(ClusterConfigEditor.LockPath(Root)), "the lock file goes with its handle");
    }

    [Fact]
    public async Task Add_AnExistingPool_IsRefused_AfterNormalisation()
    {
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool("add", "PROD");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("already configured", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Theory]
    [InlineData("// a note\n")]
    [InlineData("/* a note */")]
    public async Task AFileWithComments_IsRefused_WithAClearReason(string comment)
    {
        WriteConfig(comment + BaseConfig);
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool("add", "team");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("contains comments", run.Error, StringComparison.Ordinal);
        Assert.Contains("config validate", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public async Task CommentMarkersInsideStrings_AreNotComments()
    {
        WriteConfig(BaseConfig.Replace("\"kept\"", "\"see // and /* here */\"", StringComparison.Ordinal));

        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "team")).ExitCode);
    }

    [Fact]
    public async Task AMissingFile_IsRefused_AndNotCreated()
    {
        File.Delete(ConfigPath);

        var run = await Pool("add", "team");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("doesn't exist yet", run.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(ConfigPath));
    }

    [Fact]
    public async Task AnInvalidFile_IsNotEdited()
    {
        WriteConfig("""{ "schemaVersion": 1, "Leases": { "TtlSeconds": 5 } }""");
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool("add", "team");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("is invalid", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public async Task WhileAnotherEditorHoldsTheLock_TheCommandReportsBusy_AndChangesNothing()
    {
        var before = File.ReadAllText(ConfigPath);
        var held = Assert.IsType<ClusterConfigLockHeld>((await ClusterConfigEditor.AcquireLockAsync(Root)).Value);
        CommandRun run;
        using (held.Handle)
        {
            run = await Pool(true, TimeSpan.FromMilliseconds(200), "add", "team");
        }

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("busy", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "team")).ExitCode); // released
    }

    [Theory]
    [InlineData("--max-volume", "70000", "MaxVolumeGB")]
    [InlineData("--max-volumes", "2000000", "MaxVolumes")]
    [InlineData("--quota", "99999999", "QuotaGB")]
    public async Task AChangeTheAgentWouldReject_IsValidatedBeforeWriting(string flag, string value, string key)
    {
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool("add", "team", flag, value);

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("nothing was written", run.Error, StringComparison.Ordinal);
        Assert.Contains($"Pools:Overrides[1]:{key}", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public async Task ADescriptionTheAgentWouldReject_IsValidatedBeforeWriting()
    {
        var run = await Pool("set", "prod", "--description", new string('x', 201));

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("Description must be at most 200", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysAreMatchedCaseInsensitively_LikeTheAgentsBinder()
    {
        WriteConfig("""{ "schemaVersion": 1, "pools": { "overrides": [ { "name": "prod", "quotagb": 5 } ] } }""");

        var run = await Pool("set", "prod", "--quota", "6");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(6, Override("prod").QuotaGB);
        Assert.Null(Config["Pools"]);
        Assert.Equal(6, Config["pools"]!["overrides"]![0]!["quotagb"]!.GetValue<long>());
    }

    // ---- remove ----

    [Fact]
    public async Task Remove_IsRefused_WhileThePoolHoldsVolumes()
    {
        Volume("prod", "pvc-a", GiB);
        var before = File.ReadAllText(ConfigPath);

        var run = await Pool("remove", "prod");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("still holds 1 volume(s)", run.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public async Task Remove_AnEmptyPool_KeepsItsFolderAndKey_UnlessDeleteKey()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        File.WriteAllText(Path.Combine(Root, "prod", "pvc-a.lease"), "{}"); // not a volume
        TestKeys.Write(Path.Combine(Root, "prod"));
        var keyPath = PoolKeyFiles.PathFor(Path.Combine(Root, "prod"));

        var run = await Pool("remove", "prod");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Empty(Settings.Pools.EffectiveOverrides);
        Assert.True(Directory.Exists(Path.Combine(Root, "prod")));
        Assert.True(File.Exists(keyPath));
        Assert.Contains("--delete-key", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_WithDeleteKey_DeletesOnlyTheKeyFileAndItsTemps_AfterTheSave()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        TestKeys.Write(Path.Combine(Root, "prod"));
        var keyPath = PoolKeyFiles.PathFor(Path.Combine(Root, "prod"));
        var temp = keyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, "{}");
        TestKeys.Write(Path.Combine(Root, "other"));

        var run = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Empty(Settings.Pools.EffectiveOverrides);
        Assert.False(File.Exists(keyPath));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(PoolKeyFiles.PathFor(Path.Combine(Root, "other"))), "another pool's key is untouched");
        Assert.True(File.Exists(PoolKeyFiles.LockPathFor(Path.Combine(Root, "prod"))), "the key lock file stays: the pool counts as used, so no silent new key");
        Assert.Contains("auth init --pool prod", run.Output, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(Root, "prod")));
        Assert.Contains(run.Log.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning && e.RenderMessage().Contains("Deleted the key file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_AfterDeleteKey_SaysAuthInitIsNeeded_NotCreatedOnFirstUse()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        TestKeys.Write(Path.Combine(Root, "prod"));
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("remove", "prod", "--delete-key")).ExitCode);

        var list = await Pool("list");

        // 'prod' is now an implicit folder whose key's .lock stays: the agent won't create a key for it on its own.
        var prodKeyLine = list.Output.Split('\n').SkipWhile(l => !l.StartsWith("prod", StringComparison.Ordinal)).First(l => l.TrimStart().StartsWith("key:", StringComparison.Ordinal));
        Assert.Contains("the agent won't create one", prodKeyLine, StringComparison.Ordinal);
        Assert.Contains("prod.lock", prodKeyLine, StringComparison.Ordinal);
        Assert.Contains("auth init --pool prod", prodKeyLine, StringComparison.Ordinal);
        Assert.DoesNotContain("created on first use", prodKeyLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_NeverShowsTheSupportFolder()
    {
        Directory.CreateDirectory(Path.Combine(Root, Volumes.VolumeFiles.SupportFolder, "HV01_20261204T104102345Z"));

        var list = await Pool("list");

        Assert.Equal(PoolCommand.ExitSuccess, list.ExitCode);
        Assert.DoesNotContain(Volumes.VolumeFiles.SupportFolder, list.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_ANewPool_SaysItsKeyIsCreatedOnFirstUse()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "team")).ExitCode);

        var list = await Pool("list");

        var teamKeyLine = list.Output.Split('\n').SkipWhile(l => !l.StartsWith("team", StringComparison.Ordinal)).First(l => l.TrimStart().StartsWith("key:", StringComparison.Ordinal));
        Assert.Contains("no key yet (created on first use, or run 'auth init')", teamKeyLine, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_WithDeleteKey_KeepsTheKey_WhenTheSaveFails()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        TestKeys.Write(Path.Combine(Root, "prod"));
        var keyPath = PoolKeyFiles.PathFor(Path.Combine(Root, "prod"));
        var before = File.ReadAllText(ConfigPath);
        _save = (_, _, _) => Task.FromResult<ClusterConfigSaveResult>(new ClusterConfigSaveFailed("disk full (test)"));

        var run = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("disk full (test)", run.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(keyPath));
        Assert.Equal(before, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public async Task Remove_AnUnconfiguredPool_IsRefused()
    {
        Assert.Equal(PoolCommand.ExitFailure, (await Pool("remove", "nope")).ExitCode);
    }

    // ---- set: limits checked against what the pool holds ----

    [Fact]
    public async Task Set_AQuotaBelowCurrentUsage_IsRefused_UnlessForce()
    {
        Volume("prod", "pvc-a", 30 * GiB);
        Volume("prod", "pvc-b", 30 * GiB);
        var before = File.ReadAllText(ConfigPath);

        var refused = await Pool("set", "prod", "--quota", "50");

        Assert.Equal(PoolCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("already holds 60.00 GiB of virtual size in 2 volume(s), more than the new quota of 50 GiB", refused.Error, StringComparison.Ordinal);
        Assert.Contains("--force", refused.Error, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.False(File.Exists(Path.Combine(Root, "prod", PoolQuotaLock.FileName)), "the quota lock is released");

        var forced = await Pool("set", "prod", "--quota", "50", "--force");

        Assert.Equal(PoolCommand.ExitSuccess, forced.ExitCode);
        Assert.Contains("WARNING", forced.Error, StringComparison.Ordinal);
        Assert.Equal(50, Override("prod").QuotaGB);
        Assert.Contains(forced.Log.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning);
    }

    [Fact]
    public async Task Set_AQuotaThatFits_OrARaisedOne_IsWritten()
    {
        Volume("prod", "pvc-a", 30 * GiB);

        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--quota", "30")).ExitCode);
        Assert.Equal(30, Override("prod").QuotaGB);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--quota", "none")).ExitCode);
        Assert.Null(Override("prod").QuotaGB);
    }

    [Fact]
    public async Task Set_AMaxVolumeBelowTheLargestVolume_IsRefused()
    {
        Volume("prod", "pvc-a", 30 * GiB);

        var run = await Pool("set", "prod", "--max-volume", "20");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("has a volume of 30.00 GiB, larger than the new per-volume cap of 20 GiB", run.Error, StringComparison.Ordinal);
        Assert.Null(Override("prod").MaxVolumeGB);
    }

    [Fact]
    public async Task Set_MaxVolumesBelowTheCount_IsRefused_ButEqualIsFine()
    {
        Volume("prod", "pvc-a", GiB);
        Volume("prod", "pvc-b", GiB);

        var refused = await Pool("set", "prod", "--max-volumes", "1");
        var equal = await Pool("set", "prod", "--max-volumes", "2");

        Assert.Equal(PoolCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("already has 2 volumes, more than the new limit of 1", refused.Error, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitSuccess, equal.ExitCode);
        Assert.Equal(2, Override("prod").MaxVolumes);
        Assert.Equal(0, _hyperV.SizeQueries); // a count needs no sizes
    }

    [Fact]
    public async Task Set_AnUnreadableSize_RefusesATighterQuota()
    {
        Volume("prod", "pvc-a", GiB);
        _hyperV.SizeErrors.Add(Path.Combine(Root, "prod", "pvc-a.vhdx"));

        var run = await Pool("set", "prod", "--quota", "50");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("usage can't be measured", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Set_WithoutAName_ChangesTheDefaultPool()
    {
        Volume(PoolNames.DefaultFolder, "pvc-a", 10 * GiB);

        var run = await Pool("set", "--quota", "20", "--max-volume", "10", "--max-volumes", "5", "--description", "catch-all");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        var defaultPool = Settings.Pools.Default;
        Assert.Equal(20, defaultPool.QuotaGB);
        Assert.Equal(10, defaultPool.MaxVolumeGB);
        Assert.Equal(5, defaultPool.MaxVolumes);
        Assert.Equal("catch-all", defaultPool.Description);
        Assert.True(defaultPool.Enabled);
    }

    [Fact]
    public async Task Set_SuspendAndResume_AndNothingToChange()
    {
        var suspend = await Pool("set", "prod", "--suspend");
        var again = await Pool("set", "prod", "--suspend");

        Assert.Equal(PoolCommand.ExitSuccess, suspend.ExitCode);
        Assert.Contains("poolSuspended", suspend.Output, StringComparison.Ordinal);
        Assert.True(Override("prod").Suspended);
        Assert.Equal(PoolCommand.ExitSuccess, again.ExitCode);
        Assert.Contains("nothing changed", again.Output, StringComparison.Ordinal);

        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--resume")).ExitCode);
        Assert.False(Override("prod").Suspended);
    }

    [Fact]
    public async Task Set_AnUnconfiguredPool_IsRefused()
    {
        var run = await Pool("set", "nope", "--quota", "5");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("isn't configured", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_OverAnImplicitPoolsExistingVolumes_IsCheckedLikeATighterLimit()
    {
        Volume("team", "pvc-a", 30 * GiB);

        var run = await Pool("add", "team", "--quota", "10");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("more than the new quota of 10 GiB", run.Error, StringComparison.Ordinal);
    }

    // ---- patterns ----

    [Fact]
    public async Task AddPattern_AtAPosition_AndADuplicateChangesNothing()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add-pattern", "prod", "prd-*", "--position", "1")).ExitCode);
        Assert.Equal(["prd-*", "prod-*"], Override("prod").VmNamePatterns);

        var duplicate = await Pool("add-pattern", "prod", "PRD-*");

        Assert.Equal(PoolCommand.ExitSuccess, duplicate.ExitCode);
        Assert.Contains("already has the pattern", duplicate.Output, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitUsage, (await Pool("add-pattern", "prod", "x-*", "--position", "9")).ExitCode);
    }

    [Fact]
    public async Task RemovePattern_RemovesIt_OrIsRefusedWhenAbsent()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("remove-pattern", "prod", "PROD-*")).ExitCode);
        Assert.Empty(Override("prod").VmNamePatterns ?? []); // the binder reads an empty array as null
        Assert.Empty(Config["Pools"]!["Overrides"]![0]!["VmNamePatterns"]!.AsArray());
        Assert.Equal(PoolCommand.ExitFailure, (await Pool("remove-pattern", "prod", "prod-*")).ExitCode);
    }

    [Theory]
    [InlineData("prod-db-1", true)]
    [InlineData("prod-*-db", true)]
    [InlineData("pr?d-x", true)]
    [InlineData("uat-*", false)]
    [InlineData("prod", false)]
    public async Task AddPattern_WarnsWhenAnEarlierPoolsPatternMatchesTheSameNames(string pattern, bool warns)
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "later")).ExitCode);

        var run = await Pool("add-pattern", "later", pattern);

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(warns, run.Error.Contains("pool 'prod' comes earlier", StringComparison.Ordinal));
        Assert.Contains(pattern, Override("later").VmNamePatterns!);
    }

    [Fact]
    public async Task AddPattern_WarnsAboutACatchAllEarlierPattern_AndAboutTheVmAllowList()
    {
        WriteConfig("""
            { "schemaVersion": 1,
              "Reconciler": { "AllowedVmNamePatterns": [ "k8s-*" ] },
              "Pools": { "Overrides": [ { "Name": "all", "VmNamePatterns": [ "*" ] }, { "Name": "late", "VmNamePatterns": [] } ] } }
            """);

        var run = await Pool("add-pattern", "late", "db-?");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("pool 'all' comes earlier in Pools:Overrides and its pattern '*' matches all of the VM names 'db-?' matches", run.Error, StringComparison.Ordinal);
        Assert.Contains("Reconciler:AllowedVmNamePatterns (k8s-*)", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddPattern_ToTheFirstPool_DoesNotWarnAboutLaterOnes()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "later", "--pattern", "web-*")).ExitCode);

        var run = await Pool("add-pattern", "prod", "web-1");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.DoesNotContain("WARNING", run.Error, StringComparison.Ordinal);
    }

    // ---- default, allow-implicit, resolve, list ----

    [Fact]
    public async Task Default_AndAllowImplicit_Toggle()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("default", "--disable")).ExitCode);
        Assert.False(Settings.Pools.Default.Enabled);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("allow-implicit", "false")).ExitCode);
        Assert.False(Settings.Pools.AllowImplicit);
        Assert.Contains("already", (await Pool("allow-implicit", "false")).Output, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("default", "--enable")).ExitCode);
        Assert.True(Settings.Pools.Default.Enabled);
    }

    [Fact]
    public async Task Resolve_ExplainsTheAssignment()
    {
        _hyperV.AddVm("tagged-1", VmState.Running, "owner: x hypervolume:pool=team");

        var byPattern = await Pool("resolve", "--vm", "prod-7");
        var byTag = await Pool("resolve", "--vm", "tagged-1");
        var byNotes = await Pool("resolve", "--vm", "anything", "--notes", "hypervolume:pool=Bad_Name");

        Assert.Contains("-> pool 'prod', by the first Pools:Overrides pattern", byPattern.Output, StringComparison.Ordinal);
        Assert.Contains("quota 100 GiB", byPattern.Output, StringComparison.Ordinal);
        Assert.Contains("isn't on this host", byPattern.Output, StringComparison.Ordinal);
        Assert.Contains("-> pool 'team', by its Notes tag", byTag.Output, StringComparison.Ordinal);
        Assert.Contains("is refused (InvalidPoolName)", byNotes.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_ShowsEveryPool_WithLimitsUsagePatternsAndKeyState_NeverTheKey()
    {
        Volume("prod", "pvc-a", 3 * GiB);
        Volume("prod", "pvc-b", 5 * GiB);
        Directory.CreateDirectory(Path.Combine(Root, "implicit-one"));
        TestKeys.Write(Path.Combine(Root, "prod"));
        var key = TestKeys.KeyIn(Path.Combine(Root, "prod"));
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--max-volumes", "9", "--description", "Production")).ExitCode);

        var run = await Pool("list");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("_default  (default pool", run.Output, StringComparison.Ordinal);
        Assert.Contains("prod  (configured: Pools:Overrides[0])", run.Output, StringComparison.Ordinal);
        Assert.Contains("quota 100 GiB, max volume no cap, max volumes 9, not suspended", run.Output, StringComparison.Ordinal);
        Assert.Contains("8.00 GiB of virtual size in 2 volume(s), largest 5.00 GiB", run.Output, StringComparison.Ordinal);
        Assert.Contains("1. prod-*", run.Output, StringComparison.Ordinal);
        Assert.Contains("ACL ok", run.Output, StringComparison.Ordinal);
        Assert.Contains("description: Production", run.Output, StringComparison.Ordinal);
        Assert.Contains("implicit-one  (implicit", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(key, run.Output + run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_WithDeleteKey_WhileTheKeyLockIsBusy_SaysRetry_AndTheRetryFinishesIt()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        TestKeys.Write(Path.Combine(Root, "prod"));
        var poolPath = Path.Combine(Root, "prod");
        CommandRun busy;
        using (new FileStream(PoolKeyFiles.LockPathFor(poolPath), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            busy = await Pool("remove", "prod", "--delete-key");
        }

        Assert.Equal(PoolCommand.ExitFailure, busy.ExitCode);
        Assert.Contains("NOT deleted", busy.Error, StringComparison.Ordinal);
        Assert.Contains("Retry the same command ('pool remove prod --delete-key')", busy.Error, StringComparison.Ordinal);
        Assert.Empty(Settings.Pools.EffectiveOverrides); // the pool was removed
        Assert.True(File.Exists(PoolKeyFiles.PathFor(poolPath)));

        var retry = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitSuccess, retry.ExitCode);
        Assert.Contains("already removed", retry.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(PoolKeyFiles.PathFor(poolPath)));
    }

    [Fact]
    public async Task Remove_WithDeleteKey_AndNoKeyFile_TakesNoKeyLock()
    {
        Directory.CreateDirectory(Path.Combine(Root, "_keys"));

        var run = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("no key to delete", run.Output, StringComparison.Ordinal);
        Assert.False(File.Exists(PoolKeyFiles.LockPathFor(Path.Combine(Root, "prod"))), "no .lock: the pool must not look used");
    }

    [Fact]
    public async Task AccessDenied_OnAnExistingLockFile_IsWaitedOut_LikeABusyLock()
    {
        var lockPath = ClusterConfigEditor.LockPath(Root);
        File.WriteAllText(lockPath, ""); // delete-pending after another node's release
        var denials = 0;
        FileStream Open(string path)
        {
            if (++denials <= 15)
            {
                throw new UnauthorizedAccessException("Access to the path is denied (test).");
            }

            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }

        var result = await ClusterConfigEditor.AcquireLockAsync(Root, TimeSpan.FromSeconds(30), Open, CancellationToken.None);

        using var held = Assert.IsType<ClusterConfigLockHeld>(result.Value).Handle;
        Assert.True(denials > 15, "kept retrying past the 1 s grace for a missing file");
    }

    [Fact]
    public async Task AccessDenied_ThatNeverClears_OnAnExistingLockFile_FailsAtTheTimeout_WithBothPossibilities()
    {
        File.WriteAllText(ClusterConfigEditor.LockPath(Root), "");

        var result = await ClusterConfigEditor.AcquireLockAsync(Root, TimeSpan.FromMilliseconds(300),
            _ => throw new UnauthorizedAccessException("denied (test)"), CancellationToken.None);

        var failed = Assert.IsType<ClusterConfigLockFailed>(result.Value);
        Assert.Contains("another host is still releasing it", failed.Reason, StringComparison.Ordinal);
        Assert.Contains("permissions", failed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AccessDenied_WithNoLockFile_FailsFast_WithThePermissionsMessage()
    {
        var started = System.Diagnostics.Stopwatch.StartNew();

        var result = await ClusterConfigEditor.AcquireLockAsync(Root, TimeSpan.FromSeconds(30),
            _ => throw new UnauthorizedAccessException("denied (test)"), CancellationToken.None);

        Assert.Contains("check the _config folder's permissions", Assert.IsType<ClusterConfigLockFailed>(result.Value).Reason, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }

    [Fact]
    public async Task Remove_WithDeleteKey_ForANameThatWasNeverConfigured_IsRefused_EvenWithAKeyFile()
    {
        var never = await Pool("remove", "ghost", "--delete-key");
        TestKeys.Write(Path.Combine(Root, "stray"));
        File.Delete(PoolKeyFiles.LockPathFor(Path.Combine(Root, "stray"))); // a key file HyperVolume didn't make
        var stray = await Pool("remove", "stray", "--delete-key");

        Assert.Equal(PoolCommand.ExitFailure, never.ExitCode);
        Assert.Contains("'ghost' is not a configured pool", never.Error, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitFailure, stray.ExitCode);
        Assert.Contains("'stray' is not a configured pool", stray.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(PoolKeyFiles.PathFor(Path.Combine(Root, "stray"))));
    }

    [Fact]
    public async Task Remove_WithDeleteKey_WarnsAboutVmsHereTaggedForThePool_ButStillDeletes()
    {
        TestKeys.Write(Path.Combine(Root, "prod"));
        _hyperV.AddVm("tagged-1", VmState.Running, "owner: x hypervolume:pool=PROD");
        _hyperV.AddVm("other-1", VmState.Running, "hypervolume:pool=uat");

        var run = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("WARNING: VM(s) on this host carry the tag 'hypervolume:pool=prod': tagged-1.", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("other-1", run.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(PoolKeyFiles.PathFor(Path.Combine(Root, "prod"))));
    }

    [Fact]
    public async Task Remove_WithDeleteKey_SkipsTheTagCheck_SilentlyWhenHyperVIsUnreachable()
    {
        TestKeys.Write(Path.Combine(Root, "prod"));
        _hyperV.QueryError = "WMI unavailable (test)";

        var run = await Pool("remove", "prod", "--delete-key");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.DoesNotContain("WMI", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("WARNING", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void KeyDelete_WithOnlyLeftoverTemps_SweepsThemUnderTheLock()
    {
        var poolPath = Path.Combine(Root, "prod");
        Directory.CreateDirectory(PoolKeyFiles.KeysFolderFor(poolPath));
        var temp = PoolKeyFiles.PathFor(poolPath) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, "{}");

        var deleted = Assert.IsType<PoolKeyDeleted>(PoolKeyFiles.Delete(poolPath).Value);

        Assert.False(deleted.Existed);
        Assert.Equal(1, deleted.TempsRemoved);
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(PoolKeyFiles.LockPathFor(poolPath)));
    }

    // ---- review fixes ----

    [Fact]
    public async Task Suspend_IsWrittenUnderThePoolsQuotaLock_ButADescriptionIsNot()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        var held = Assert.IsType<PoolQuotaLockHeld>((await new PoolQuotaLock(new ListLogger<PoolQuotaLock>()).AcquireAsync(Path.Combine(Root, "prod"), CancellationToken.None)).Value);
        CommandRun suspend;
        CommandRun describe;
        using (held.Handle)
        {
            suspend = await Pool("set", "prod", "--suspend");
            describe = await Pool("set", "prod", "--description", "Production");
        }

        Assert.Equal(PoolCommand.ExitFailure, suspend.ExitCode);
        Assert.Contains("is busy", suspend.Error, StringComparison.Ordinal);
        Assert.False(Override("prod").Suspended);
        Assert.Equal(PoolCommand.ExitSuccess, describe.ExitCode);
        Assert.Equal("Production", Override("prod").Description);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--suspend")).ExitCode); // released
    }

    [Theory]
    [InlineData("prod-k3s-*", "all")]
    [InlineData("prod-?", "all")]
    [InlineData("*-db", "some")]
    [InlineData("pro*", "some")]
    public async Task PatternWarning_SaysAllOnlyWhenTheEarlierPatternCoversEveryName(string pattern, string word)
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("add", "later")).ExitCode);

        var run = await Pool("add-pattern", "later", pattern);

        Assert.Contains($"its pattern 'prod-*' matches {word} of the VM names", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Description_IsLiteral_NoneIncluded_AndClearedByItsOwnFlag()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--description", "none")).ExitCode);
        Assert.Equal("none", Override("prod").Description);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--clear-description")).ExitCode);
        Assert.Null(Override("prod").Description);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--description", "x")).ExitCode);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--description", "")).ExitCode);
        Assert.Null(Override("prod").Description);
        Assert.Equal(PoolCommand.ExitUsage, (await Pool("set", "prod", "--description", "a", "--clear-description")).ExitCode);
    }

    [Fact]
    public async Task TheFile_IsWrittenReadably_WithoutEscapingQuotesAnglesOrAccents()
    {
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool("set", "prod", "--description", "O'Brien's <team> & café")).ExitCode);

        var text = File.ReadAllText(ConfigPath);
        Assert.Contains("\"Description\": \"O'Brien's <team> & café\"", text, StringComparison.Ordinal);
        Assert.Equal("O'Brien's <team> & café", Override("prod").Description);
    }

    [Fact]
    public async Task AFileWithAByteOrderMark_IsEdited_AndWrittenWithoutOne()
    {
        File.WriteAllText(ConfigPath, BaseConfig, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(0xEF, File.ReadAllBytes(ConfigPath)[0]);

        var run = await Pool("add", "team");

        Assert.Equal(PoolCommand.ExitSuccess, run.ExitCode);
        Assert.Equal((byte)'{', File.ReadAllBytes(ConfigPath)[0]);
        Assert.NotNull(Override("team"));
    }

    [Fact]
    public async Task ARepeatedKey_IsReportedAsInvalid_NotACrash()
    {
        WriteConfig(BaseConfig.Replace("\"Capacity\": { \"ReservePercent\": 10 },", "\"Capacity\": { \"ReservePercent\": 10 }, \"Capacity\": { \"ReservePercent\": 20 },", StringComparison.Ordinal));

        var add = await Pool("add", "team");
        var list = await Pool("list");
        var resolve = await Pool("resolve", "--vm", "x", "--notes", "");

        Assert.Equal(PoolCommand.ExitFailure, add.ExitCode);
        Assert.Contains("repeats the property 'Capacity'", add.Error, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitFailure, list.ExitCode);
        Assert.Contains("repeats the property 'Capacity'", list.Error, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitFailure, resolve.ExitCode);
    }

    [Fact]
    public async Task ALockFileThatCantBeOpened_FailsFast_AndIsNotReportedAsBusy()
    {
        Directory.CreateDirectory(ClusterConfigEditor.LockPath(Root)); // a directory: opening it is access denied
        var started = System.Diagnostics.Stopwatch.StartNew();

        var run = await Pool(true, TimeSpan.FromSeconds(30), "add", "team");

        Assert.Equal(PoolCommand.ExitFailure, run.ExitCode);
        Assert.Contains("can't be taken", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("busy", run.Error, StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }
}

public sealed class VmNamePatternIntersectTests
{
    [Theory]
    [InlineData("prod-*", "prod-db-1", true)]
    [InlineData("prod-*", "PROD-DB-1", true)]
    [InlineData("*", "anything-?", true)]
    [InlineData("prod-*", "uat-*", false)]
    [InlineData("prod-*", "*-db", true)]
    [InlineData("a?c", "abc", true)]
    [InlineData("a?c", "ac", false)]
    [InlineData("a*c", "a*b", false)]
    [InlineData("a*b*", "*c*", true)]
    [InlineData("", "", true)]
    [InlineData("x", "", false)]
    [InlineData("*", "", true)]
    [InlineData("??", "*-", true)]
    [InlineData("?", "*--", false)]
    public void Intersect_IsExact(string a, string b, bool expected)
    {
        Assert.Equal(expected, VmNamePatterns.Intersect(a, b));
        Assert.Equal(expected, VmNamePatterns.Intersect(b, a));
    }

    [Theory]
    [InlineData("prod-*", "prod-k3s-*", true)]
    [InlineData("prod-*", "PROD-db-1", true)]
    [InlineData("*", "anything-*", true)]
    [InlineData("prod-?", "prod-x", true)]
    [InlineData("prod-?*", "prod-??", true)]
    [InlineData("prod-?", "prod-*", false)]
    [InlineData("prod-*", "*-db", false)]
    [InlineData("prod-k3s-*", "prod-*", false)]
    [InlineData("a?c", "a*c", false)]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "ab?", false)]
    public void Covers_IsSound(string outer, string inner, bool expected)
    {
        Assert.Equal(expected, VmNamePatterns.Covers(outer, inner));
        if (expected)
        {
            Assert.True(VmNamePatterns.Intersect(outer, inner));
        }
    }
}

public sealed class PoolLimitOptionsTests
{
    [Fact]
    public void NewLimits_AreValidated_ForTheDefaultPoolAndOverrides()
    {
        var errors = PoolsOptionsValidator.Validate(new PoolsOptions
        {
            Default = new DefaultPoolOptions { MaxVolumeGB = 0, MaxVolumes = 0, Description = "bad\nline" },
            Overrides = [new PoolOverrideOptions { Name = "a", MaxVolumeGB = 65537, MaxVolumes = 1_000_001, Description = new string('x', 201) }],
        });

        Assert.Contains(errors, e => e.StartsWith("Pools:Default:MaxVolumeGB must be null", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Pools:Default:MaxVolumes must be null", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Pools:Default:Description must be", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Pools:Overrides[0]:MaxVolumeGB", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Pools:Overrides[0]:MaxVolumes", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("Pools:Overrides[0]:Description", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidLimits_Pass_AndReachThePoolInfo()
    {
        var pools = new PoolsOptions
        {
            Default = new DefaultPoolOptions { MaxVolumeGB = 65536, MaxVolumes = 1, Suspended = true, Description = "ok" },
            Overrides = [new PoolOverrideOptions { Name = "A", QuotaGB = 5, MaxVolumeGB = 2, MaxVolumes = 3, Suspended = true, VmNamePatterns = ["a-*"] }],
        };

        Assert.Empty(PoolsOptionsValidator.Validate(pools));
        var catalog = TestPools.Catalog(pools);
        var assigned = Assert.IsType<PoolAssigned>(catalog.Assign("a-1", null).Value);
        Assert.Equal(new PoolInfo("a", IsDefault: false, QuotaGB: 5, MaxVolumeGB: 2, MaxVolumes: 3, Suspended: true), assigned.Pool);
        Assert.Equal(new PoolInfo(PoolNames.DefaultFolder, IsDefault: true, QuotaGB: null, MaxVolumeGB: 65536, MaxVolumes: 1, Suspended: true), catalog.Describe(PoolNames.DefaultFolder));
        Assert.Equal(catalog.Describe("a"), PoolCatalog.Describe(pools, "a"));
    }

    [Fact]
    public void ClusterJson_WithTheNewKeys_LoadsWithoutUnknownKeys()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", System.Text.Encoding.UTF8.GetBytes("""
            { "schemaVersion": 1, "Pools": {
                "Default": { "Enabled": true, "MaxVolumeGB": 100, "MaxVolumes": 10, "Suspended": false, "Description": "d" },
                "Overrides": [ { "Name": "x", "MaxVolumeGB": 1, "MaxVolumes": 2, "Suspended": true, "Description": "e" } ] } }
            """)).Value);

        Assert.Empty(loaded.UnknownKeys);
        Assert.True(loaded.Settings.Pools.EffectiveOverrides[0]!.Suspended);
        Assert.Equal(100, loaded.Settings.Pools.Default.MaxVolumeGB);
    }

    [Fact]
    public void ClusterJson_WithARepeatedKey_IsInvalid_NotAnException()
    {
        var result = ClusterSettingsLoader.FromJson("cluster.json", System.Text.Encoding.UTF8.GetBytes("""{ "schemaVersion": 1, "Pools": { "AllowImplicit": true, "AllowImplicit": false } }"""));

        var invalid = Assert.IsType<ClusterSettingsInvalid>(result.Value);
        Assert.Contains(invalid.Errors, e => e == "The file repeats the property 'Pools.AllowImplicit' (each key may appear once per object).");
    }

    [Fact]
    public void ClusterJson_WithAByteOrderMark_Loads_AndTheHashIsOfTheFileAsIs()
    {
        byte[] content = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes("""{ "schemaVersion": 1 }""")];

        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", content).Value);

        Assert.Equal(ClusterSettingsLoader.HashOf(content), loaded.Hash);
    }
}

public sealed class CommandAuditLogTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void CommandLines_GoToTheAuditFile_EvenWhileTheServiceHoldsItsLog()
    {
        var options = new LoggingOptions { Directory = _temp.Path };
        var serviceLog = Path.Combine(_temp.Path, $"agent-{DateTime.Now:yyyyMMdd}.log");
        using (new FileStream(serviceLog, FileMode.Create, FileAccess.Write, FileShare.Read)) // the running service's non-shared sink
        {
            using var log = HyperVolume.Agent.Hosting.LoggingSetup.CreateCommandLogger(options);
            log.Information("Pool command {Verb} changed cluster.json (user {User})", "add", @"CONTOSO\admin1");
        }

        var audit = Assert.Single(Directory.GetFiles(_temp.Path, "audit-*.log"));
        Assert.Contains("Pool command add changed cluster.json", ReadShared(audit), StringComparison.Ordinal);
        Assert.Equal([serviceLog], Directory.GetFiles(_temp.Path, "agent-*.log"));
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }
}

public sealed class AgentJsonByteOrderMarkAndRepeatedKeyTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static byte[] Bom(string json) => [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes(json)];

    [Fact]
    public void AgentJson_WithAByteOrderMark_Loads()
    {
        var loaded = Assert.IsType<SettingsLoaded>(SettingsLoader.FromJson("agent.json", Bom("""{ "Agent": { "Port": 50001 } }""")).Value);

        Assert.Equal(50001, loaded.Settings.Agent.Port);
    }

    [Fact]
    public void ConfigValidate_ClassifiesABomAgentJson_AsAgentJson_AndARepeatedKey_AsInvalid_WithoutCrashing()
    {
        Assert.True(ConfigValidateCommand.IsBootstrapFile(Bom("""{ "Agent": { "Port": 50001 } }""")));
        Assert.False(ConfigValidateCommand.IsBootstrapFile(System.Text.Encoding.UTF8.GetBytes("""{ "Agent": {}, "Agent": {} }""")));

        var path = _temp.Combine("dup.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "schemaVersion": 1 }""");
        var output = new StringWriter();
        var error = new StringWriter();

        var code = ConfigValidateCommand.Run(["validate", path], output, error);

        Assert.NotEqual(0, code);
        Assert.Contains("repeats the property 'schemaVersion' (each key may appear once per object)", error.ToString(), StringComparison.Ordinal);
    }
}
