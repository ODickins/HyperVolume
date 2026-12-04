using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>The storage ID in the <c>.hypervolume</c> marker, and the commands that show and regenerate it.</summary>
public sealed class StorageIdTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public StorageIdTests() => Directory.CreateDirectory(Root);

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("csv", "hypervolume");

    private string MarkerPath => VhdRootMarker.PathFor(Root);

    private void LegacyMarker() => Assert.IsType<MarkerWritten>(VhdRootMarker.Ensure(Root, createFolder: false).Value);

    // ---- Assignment ----

    [Fact]
    public void LegacyTextMarker_IsUpgradedToJson_WithANewId()
    {
        LegacyMarker();

        var ready = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value);

        Assert.True(ready.Assigned);
        Assert.NotEqual(Guid.Empty, ready.Marker.StorageId);
        var json = (JsonObject)JsonNode.Parse(File.ReadAllText(MarkerPath))!;
        Assert.Equal(ready.Marker.StorageId, Guid.Parse((string)json["storageId"]!));
        Assert.Equal("hv01", (string?)json["createdByHost"]);
        Assert.NotNull(json["createdUtc"]);
    }

    [Fact]
    public void EmptyMarker_IsUpgraded()
    {
        File.WriteAllText(MarkerPath, "");

        Assert.True(Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Assigned);
    }

    [Fact]
    public void JsonMarkerWithoutId_GetsOne()
    {
        File.WriteAllText(MarkerPath, """{ "note": "hand-written" }""");

        Assert.True(Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Assigned);
    }

    [Fact]
    public void ExistingId_IsKept_AndNeverRewritten()
    {
        LegacyMarker();
        var first = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Marker;
        var bytes = File.ReadAllBytes(MarkerPath);

        var second = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv02", Now.AddDays(1)).Value);

        Assert.False(second.Assigned);
        Assert.Equal(first.StorageId, second.Marker.StorageId);
        Assert.Equal("hv01", second.Marker.CreatedByHost);
        Assert.Equal(bytes, File.ReadAllBytes(MarkerPath));
    }

    [Fact]
    public async Task ConcurrentUpgrades_AgreeOnExactlyOneId()
    {
        LegacyMarker();

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => StorageIds.Ensure(Root, $"hv{i:00}", Now))));

        var ids = results.Select(r => r.Value).OfType<StorageIdReady>().Select(r => r.Marker.StorageId).Distinct().ToList();
        Assert.Single(ids);
        Assert.Equal(1, results.Count(r => r.Value is StorageIdReady { Assigned: true }));
        Assert.Equal(ids[0], Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker.StorageId);
    }

    [Fact]
    public void MissingMarker_IsNeverCreated()
    {
        Assert.IsType<MarkerMissing>(StorageIds.Ensure(Root, "hv01", Now).Value);
        Assert.False(File.Exists(MarkerPath));
    }

    [Theory]
    [InlineData("""{ "storageId": "not-a-guid" }""")]
    [InlineData("""{ "storageId": 42 }""")]
    [InlineData("""{ "storageId": """)]
    public void UnreadableMarker_MakesRootUnavailable_AndIsNeverOverwritten(string content)
    {
        File.WriteAllText(MarkerPath, content);

        var check = new VhdRootProbe(new HostIdentity(), TimeProvider.System).Probe(Root);

        var unavailable = Assert.IsType<VhdRootUnavailable>(check.Value);
        Assert.True(unavailable.NeedsAttention);
        Assert.Equal(content, File.ReadAllText(MarkerPath));
        Assert.IsType<MarkerUnreadable>(StorageIds.Regenerate(Root, "hv01", Now).Value);
        Assert.Equal(content, File.ReadAllText(MarkerPath));
    }

    [Fact]
    public void Probe_AssignsAndReportsTheId()
    {
        LegacyMarker();

        var ready = Assert.IsType<VhdRootReady>(new VhdRootProbe(new HostIdentity(), TimeProvider.System).Probe(Root).Value);

        Assert.NotNull(ready.Marker);
        Assert.Equal(ready.Marker!.StorageId, Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker.StorageId);
    }

    [Fact]
    public async Task StorageId_IsNotAffectedByClusterJson()
    {
        LegacyMarker();
        var id = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Marker.StorageId;
        var rootState = new FakeRootState(Root);
        var settingsPath = _temp.Combine("local", "agent.json");
        using var manager = new ClusterConfigManager(new AgentOptions(), new SettingsLoaded(settingsPath, false, AgentSettings.Defaults()),
            ClusterConfigFiles.BesideSettings(settingsPath), rootState, new ClusterConfigurationProvider(), new PlainPoolFolderCreator(),
            TimeProvider.System, new ListLogger<ClusterConfigManager>());

        await manager.LoadAtStartupAsync(CancellationToken.None);
        File.WriteAllText(ClusterConfigManager.SharedPath(Root), $$"""{ "schemaVersion": 1, "storageId": "{{Guid.NewGuid()}}" }""");
        await manager.PollAsync(CancellationToken.None);

        // A storageId key in cluster.json is just an unknown key: applied config changes, the marker's ID doesn't.
        Assert.Equal(ClusterConfigSource.Shared, manager.Current.Source);
        Assert.Equal(id,Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker.StorageId);
    }

    [Fact]
    public void DefaultClusterJson_HasNoStorageId()
    {
        Assert.DoesNotContain("storageId", ClusterSettingsLoader.DefaultDocument(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- Handshake ----

    [Fact]
    public void Handshake_ReportsStorageId_AndClusterConfig_EvenBeforeInventory()
    {
        var marker = new StorageMarker(Guid.NewGuid(), Now, "hv01");
        var rootState = new FakeRootState(Root) { Marker = marker };
        var config = new FakeClusterConfig();
        var handler = new HandshakeHandler(rootState, new VolumeInventory(), new PoolFolders(rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>()),
            new HostIdentity(), config, new FakeHostSync());

        var response = Assert.IsType<HandshakeResponse>(handler.Handle(new HandshakeRequest(), new CallerContext(Guid.NewGuid(), TestCallers.NoPool)).Value);

        Assert.False(response.InventoryReady);
        Assert.Equal(marker.StorageId, response.StorageId);
        Assert.Equal(new ClusterConfigInfo(ClusterConfigSource.Shared), response.ClusterConfig);

        rootState.Available = false;
        config.Current = ClusterConfigStatus.None;
        var offline = Assert.IsType<HandshakeResponse>(handler.Handle(new HandshakeRequest(), new CallerContext(Guid.NewGuid(), TestCallers.NoPool)).Value);

        Assert.Null(offline.StorageId);
        Assert.Equal(ClusterConfigSource.None, offline.ClusterConfig!.Source);
    }

    [Fact]
    public void Handshake_ReportsSyncWarnings()
    {
        var rootState = new FakeRootState(Root) { Marker = new StorageMarker(Guid.NewGuid(), Now, "hv01") };
        var sync = new FakeHostSync
        {
            Current = new HostSyncFindings([new HostConfigHash("HV02", "beef")], [new HostStorageId("HV03", Guid.Parse("11111111-2222-3333-4444-555555555555"))]),
        };
        var handler = new HandshakeHandler(rootState, new VolumeInventory(), new PoolFolders(rootState, new PlainPoolFolderCreator(), TestKeys.Store(), new ListLogger<PoolFolders>()),
            new HostIdentity(), new FakeClusterConfig(), sync);

        var response = Assert.IsType<HandshakeResponse>(handler.Handle(new HandshakeRequest(), new CallerContext(Guid.NewGuid(), TestCallers.NoPool)).Value);

        Assert.Equal([HandshakeWarningCode.ConfigOutOfSync, HandshakeWarningCode.StorageIdMismatch], response.Warnings.Select(w => w.Code));
        // Generic messages: other hosts' names, hashes and storage IDs stay in the agent log.
        Assert.Equal([HandshakeHandler.ConfigOutOfSyncMessage, HandshakeHandler.StorageIdMismatchMessage], response.Warnings.Select(w => w.Message));
        foreach (var leak in new[] { "HV02", "beef", "HV03", "11111111-2222-3333-4444-555555555555" })
        {
            Assert.DoesNotContain(response.Warnings, w => w.Message.Contains(leak, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ---- storage show / regenerate-id ----

    private sealed record CommandRun(int ExitCode, string Output, string Error, ListLogSink Log);

    private CommandRun Storage(params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{System.Text.Json.JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = StorageCommand.Run(args, settingsPath, "hv01", new ManualTimeProvider(Now), log, output, error);
        return new CommandRun(code, output.ToString(), error.ToString(), sink);
    }

    [Fact]
    public void RegenerateId_WithoutConfirm_IsRefused_AndChangesNothing()
    {
        LegacyMarker();
        var id = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Marker.StorageId;

        var run = Storage("regenerate-id");

        Assert.Equal(StorageCommand.ExitUsage, run.ExitCode);
        Assert.Contains("--confirm", run.Error, StringComparison.Ordinal);
        Assert.Contains("won't schedule", run.Error, StringComparison.Ordinal);
        Assert.Equal(id, Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker.StorageId);
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public void RegenerateId_WithConfirm_ChangesTheId_WarnsAndLogs()
    {
        LegacyMarker();
        var old = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv01", Now).Value).Marker.StorageId;

        var run = Storage("regenerate-id", "--confirm");

        Assert.Equal(StorageCommand.ExitSuccess, run.ExitCode);
        var now = Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker;
        Assert.NotEqual(old, now.StorageId);
        Assert.Contains(now.StorageId.ToString(), run.Output, StringComparison.Ordinal);
        Assert.Contains("won't schedule", run.Output, StringComparison.Ordinal);
        var logged = Assert.Single(run.Log.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, logged.Level);
        Assert.Contains(old.ToString(), logged.RenderMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void Show_PrintsIdCreatedAndHost()
    {
        LegacyMarker();
        var marker = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv07", Now).Value).Marker;

        var run = Storage("show");

        Assert.Equal(StorageCommand.ExitSuccess, run.ExitCode);
        Assert.Contains(marker.StorageId.ToString(), run.Output, StringComparison.Ordinal);
        Assert.Contains("hv07", run.Output, StringComparison.Ordinal);
        Assert.Contains("2026-12-02", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Show_MissingMarker_Fails()
    {
        Assert.Equal(StorageCommand.ExitFailure, Storage("show").ExitCode);
    }

    [Theory]
    [InlineData]
    [InlineData("bogus")]
    [InlineData("show", "extra")]
    [InlineData("regenerate-id", "--force")]
    public void BadArguments_AreUsageErrors(params string[] args)
    {
        Assert.Equal(StorageCommand.ExitUsage, Storage(args).ExitCode);
    }
}

/// <summary>Collects Serilog events for assertions.</summary>
/// <summary>Collects Serilog events; thread-safe (background work such as key reloads logs from the thread pool).</summary>
public sealed class ListLogSink : Serilog.Core.ILogEventSink
{
    private readonly List<Serilog.Events.LogEvent> _events = [];

    /// <summary>A snapshot of the events emitted so far.</summary>
    public IReadOnlyList<Serilog.Events.LogEvent> Events
    {
        get
        {
            lock (_events)
            {
                return [.. _events];
            }
        }
    }

    public void Emit(Serilog.Events.LogEvent logEvent)
    {
        lock (_events)
        {
            _events.Add(logEvent);
        }
    }
}
