using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary><c>_hosts\&lt;host&gt;.json</c>: written on apply and every 5 minutes; compared with other live hosts.</summary>
public sealed class HostStatusTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeRootState _rootState;
    private readonly FakeClusterConfig _config = new();
    private readonly ListLogger<HostStatusService> _log = new();
    private readonly HostIdentity _host = new();
    private readonly HostStatusService _service;
    private readonly Guid _storageId = Guid.NewGuid();

    public HostStatusTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        _rootState = new FakeRootState(Root) { Marker = new StorageMarker(_storageId, _time.GetUtcNow(), "x") };
        _service = new HostStatusService(new AgentOptions(), _rootState, _config, _host, new PlainPoolFolderCreator(), _time, _log);
    }

    public void Dispose()
    {
        _service.Dispose();
        _temp.Dispose();
    }

    private string Root => _temp.Combine("csv", "hypervolume");

    private string MyFile => HostStatusService.FileFor(Root, _host.HostName);

    private Task Run() => _service.RunOnceAsync(CancellationToken.None);

    private JsonObject Read(string path) => (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;

    private void OtherHost(string name, string? hash, DateTimeOffset heartbeat, Guid? storageId = null, DateTimeOffset? appliedAt = null)
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(Root));
        File.WriteAllText(HostStatusService.FileFor(Root, name), new JsonObject
        {
            ["hostName"] = name,
            ["agentVersion"] = "0.1.0",
            ["appliedConfigHash"] = hash,
            ["appliedAtUtc"] = (appliedAt ?? heartbeat).ToString("o"),
            ["lastHeartbeatUtc"] = heartbeat.ToString("o"),
            ["storageId"] = (storageId ?? _storageId).ToString(),
        }.ToJsonString());
    }

    [Fact]
    public async Task WritesItsOwnFile_WithEveryField()
    {
        await Run();

        var json = Read(MyFile);
        Assert.Equal(_host.HostName, (string?)json["hostName"]);
        Assert.Equal(AgentInfo.Version, (string?)json["agentVersion"]);
        Assert.Equal("test", (string?)json["appliedConfigHash"]);
        Assert.NotNull(json["appliedAtUtc"]);
        Assert.Equal(_time.GetUtcNow(), DateTimeOffset.Parse((string)json["lastHeartbeatUtc"]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(_storageId, Guid.Parse((string)json["storageId"]!));
        Assert.Empty(Directory.GetFiles(VolumeFiles.HostsFolderPath(Root), "*.tmp"));
    }

    [Fact]
    public async Task Heartbeat_IsRefreshedEveryFiveMinutes_AndOnConfigChange()
    {
        await Run();
        var first = File.ReadAllText(MyFile);

        _time.Advance(TimeSpan.FromMinutes(4));
        await Run();
        Assert.Equal(first, File.ReadAllText(MyFile));

        _time.Advance(TimeSpan.FromMinutes(1));
        await Run();
        Assert.NotEqual(first, File.ReadAllText(MyFile));

        var second = File.ReadAllText(MyFile);
        _config.Current = _config.Current with { Hash = "changed" };
        await Run();
        Assert.Equal("changed", (string?)Read(MyFile)["appliedConfigHash"]);
        Assert.NotEqual(second, File.ReadAllText(MyFile));
    }

    [Fact]
    public async Task HyperVUnavailableSince_IsWrittenWhenItChanges_NotOnlyAtTheHeartbeat()
    {
        var holds = new Reconciliation.LeaseHoldState();
        using var service = new HostStatusService(new AgentOptions(), _rootState, _config, _host, new PlainPoolFolderCreator(), _time, _log, holds);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Null(HostStatusService.Read(MyFile, out _)!.HyperVUnavailableSinceUtc);

        var since = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(1));
        holds.SetUnavailableSince(since);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(since, HostStatusService.Read(MyFile, out _)!.HyperVUnavailableSinceUtc);
        Assert.NotNull(Read(MyFile)["hyperVUnavailableSinceUtc"]);

        _time.Advance(TimeSpan.FromMinutes(1));
        holds.SetUnavailableSince(null);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Null(HostStatusService.Read(MyFile, out _)!.HyperVUnavailableSinceUtc);
    }

    [Fact]
    public void OldStatusFile_WithoutTheField_StillParses()
    {
        var status = HostStatusService.Parse(
            System.Text.Encoding.UTF8.GetBytes("""{"hostName":"hv02","agentVersion":"0.1.0","appliedConfigHash":"a","appliedAtUtc":null,"lastHeartbeatUtc":"2026-12-04T10:00:00+00:00","storageId":null}"""), out _);

        Assert.NotNull(status);
        Assert.Null(status.HyperVUnavailableSinceUtc);
    }

    [Fact]
    public async Task RootUnavailable_WritesNothing()
    {
        _rootState.Available = false;

        await Run();

        Assert.False(Directory.Exists(VolumeFiles.HostsFolderPath(Root)));
    }

    [Fact]
    public async Task DifferentHashOnLiveHost_IsConfigOutOfSync_WithWarningAtMostEveryTenMinutes()
    {
        var appliedLongAgo = _time.GetUtcNow() - TimeSpan.FromMinutes(10);
        _config.Current = _config.Current with { AppliedAtUtc = appliedLongAgo };
        OtherHost("HV-OTHER", "beef", _time.GetUtcNow(), appliedAt: appliedLongAgo);

        await Run();
        await Run();

        var finding = Assert.Single(_service.Current.OutOfSync);
        Assert.Equal(new HostConfigHash("HV-OTHER", "beef"), finding);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("out of sync", StringComparison.Ordinal));

        _time.Advance(TimeSpan.FromMinutes(10));
        OtherHost("HV-OTHER", "beef", _time.GetUtcNow(), appliedAt: appliedLongAgo);
        await Run();
        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("out of sync", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AChangeThisHostJustApplied_IsNotOutOfSync_UntilTheOtherHostHasHadTwoPolls()
    {
        // The other host has run "old" for a while; this host has just applied "test" (a logs level change, say).
        _config.Current = _config.Current with { AppliedAtUtc = _time.GetUtcNow() };
        OtherHost("HV-OTHER", "old", _time.GetUtcNow(), appliedAt: _time.GetUtcNow() - TimeSpan.FromMinutes(30));

        await Run();
        Assert.Empty(_service.Current.OutOfSync);

        _time.Advance(TimeSpan.FromSeconds(59));
        await Run();
        Assert.Empty(_service.Current.OutOfSync);
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("out of sync", StringComparison.Ordinal));

        // Two 30 s polls later the other host still hasn't applied it: that is a real difference.
        _time.Advance(TimeSpan.FromSeconds(1));
        await Run();
        Assert.Equal([new HostConfigHash("HV-OTHER", "old")], _service.Current.OutOfSync);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("out of sync", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChangeTheOtherHostJustApplied_IsNotOutOfSync_AndClearsWhenThisHostCatchesUp()
    {
        _config.Current = _config.Current with { AppliedAtUtc = _time.GetUtcNow() - TimeSpan.FromMinutes(30) };
        OtherHost("HV-OTHER", "new", _time.GetUtcNow(), appliedAt: _time.GetUtcNow());

        await Run();
        Assert.Empty(_service.Current.OutOfSync);

        _time.Advance(TimeSpan.FromSeconds(20));
        _config.Current = _config.Current with { Hash = "new", AppliedAtUtc = _time.GetUtcNow() };
        await Run();
        _time.Advance(TimeSpan.FromMinutes(5));
        await Run();

        Assert.Empty(_service.Current.OutOfSync);
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("out of sync", StringComparison.Ordinal));
    }

    [Fact]
    public void ADifference_WithNoApplyTimes_CountsAtOnce()
    {
        var other = new HostStatus("HV-OTHER", "0.1.0", "beef", null, _time.GetUtcNow(), null);

        Assert.True(HostStatusService.IsOutOfSync("test", null, other, _time.GetUtcNow(), TimeSpan.FromSeconds(60)));
        Assert.False(HostStatusService.IsOutOfSync("BEEF", null, other, _time.GetUtcNow(), TimeSpan.FromSeconds(60)));
    }

    [Theory]
    [InlineData(30, 60)]
    [InlineData(10, 60)]
    [InlineData(1, 60)]
    [InlineData(45, 90)]
    [InlineData(300, 600)]
    public void SettleTime_IsTwoPolls_AndAtLeastAMinute(int pollSeconds, int expectedSeconds) =>
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), HostStatusService.SettleTime(pollSeconds));

    [Fact]
    public async Task SameHash_IsInSync()
    {
        OtherHost("HV-OTHER", "test", _time.GetUtcNow());

        await Run();

        Assert.Equal(HostSyncFindings.None.OutOfSync, _service.Current.OutOfSync);
        Assert.Empty(_service.Current.StorageIdMismatches);
    }

    [Fact]
    public async Task StaleHostFiles_AreIgnored()
    {
        OtherHost("HV-OLD", "beef", _time.GetUtcNow() - TimeSpan.FromMinutes(16), Guid.NewGuid());

        await Run();

        Assert.Empty(_service.Current.OutOfSync);
        Assert.Empty(_service.Current.StorageIdMismatches);
    }

    [Fact]
    public async Task UnreadableHostFiles_AreSkipped()
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(Root));
        File.WriteAllText(HostStatusService.FileFor(Root, "HV-BAD"), "{ torn");

        await Run();

        Assert.Empty(_service.Current.OutOfSync);
    }

    [Fact]
    public async Task DifferentStorageIdOnLiveHost_IsStorageIdMismatch_WithError()
    {
        var theirs = Guid.NewGuid();
        OtherHost("HV-COPY", "test", _time.GetUtcNow(), theirs);

        await Run();

        Assert.Equal([new HostStorageId("HV-COPY", theirs)], _service.Current.StorageIdMismatches);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Storage ID mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public void HostsFolder_IsNeverAPool()
    {
        Assert.Null(VolumeFiles.PoolFolderOrNull(VolumeFiles.HostsFolder));
    }
}

/// <summary><c>config validate &lt;path&gt;</c>.</summary>
public sealed class ConfigValidateCommandTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public void Dispose() => _temp.Dispose();

    private int Validate(string content, string name = "cluster.json")
    {
        var path = _temp.Combine(name);
        File.WriteAllText(path, content);
        return ConfigValidateCommand.Run(["validate", path], _out, _err);
    }

    [Fact]
    public void ValidClusterJson_ExitsZero_WithHash()
    {
        Assert.Equal(0, Validate(ClusterSettingsLoader.DefaultDocument()));
        Assert.Contains("Valid cluster settings", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("SHA-256", _out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidClusterJson_PrintsEveryProblem_AndExitsNonZero()
    {
        var code = Validate("""
            { "schemaVersion": 1,
              "Leases": { "TtlSeconds": 10 },
              "Pools": { "Overrides": [ { "Name": "con" }, { "Name": "a" }, { "Name": "A" } ] } }
            """);

        Assert.Equal(1, code);
        var errors = _err.ToString();
        Assert.Contains("TtlSeconds", errors, StringComparison.Ordinal);
        Assert.Contains("Pools:Overrides[0]:Name 'con'", errors, StringComparison.Ordinal);
        Assert.Contains("Pools:Overrides[2]:Name 'A'", errors, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ \"schemaVersion\": 1, ")]
    [InlineData("{}")]
    public void GarbageOrMissingSchemaVersion_IsInvalid(string content)
    {
        Assert.Equal(1, Validate(content));
    }

    [Fact]
    public void UnknownKeysAndNewerSchema_AreValid_WithNotes()
    {
        Assert.Equal(0, Validate("""{ "schemaVersion": 9, "Future": 1 }"""));
        Assert.Contains("newer", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("Future", _out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void LocalAgentJson_IsValidatedAsBootstrap()
    {
        Assert.Equal(0, Validate("""{ "Agent": { "Port": 54810 }, "Pools": {} }""", "agent.json"));
        Assert.Contains("local agent settings", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains("Pools", _out.ToString(), StringComparison.Ordinal);

        Assert.Equal(1, Validate("""{ "Agent": { "Port": 0 } }""", "agent.json"));
        Assert.Contains("Agent:Port", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingFile_ExitsOne()
    {
        Assert.Equal(1, ConfigValidateCommand.Run(["validate", _temp.Combine("nope.json")], _out, _err));
    }

    [Theory]
    [InlineData]
    [InlineData("validate")]
    [InlineData("check", "x")]
    public void BadArguments_ExitTwo(params string[] args)
    {
        Assert.Equal(2, ConfigValidateCommand.Run(args, _out, _err));
    }
}
