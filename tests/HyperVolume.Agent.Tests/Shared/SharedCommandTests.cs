using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The <c>shared</c> host commands (plan 07 D15): usage, refusals and what each writes.</summary>
public sealed class SharedCommandTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new(Now);
    private readonly FakeHyperVHost _hyperV = new();
    private readonly FakeClusterVms _cluster = new();
    private readonly HolderLeaseStore _holders;

    public SharedCommandTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        Directory.CreateDirectory(VolumeFiles.ConfigFolderPath(Root));
        File.WriteAllText(ClusterConfigManager.SharedPath(Root), ClusterSettingsLoader.DefaultDocument());
        _holders = new HolderLeaseStore(new FakeRootState(Root), Opt.Of(new LeasesOptions()), new HostIdentity(), _time, new ListLogger<HolderLeaseStore>());
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private static readonly SharedVolumeKey Heartbeat = SharedVolumeKey.Heartbeat("_default");

    private string HeartbeatFolder => SharedVolumeFiles.VolumeFolder(Root, Heartbeat);

    private sealed record CommandRun(int ExitCode, string Output, string Error, ListLogSink Audit);

    private async Task<CommandRun> Shared(bool elevated, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = await SharedCommand.RunAsync(args, new SharedCommandContext(settingsPath, "hv01", _time, () => elevated, _hyperV, output, error, log, @"CONTOSO\admin1", _cluster)
        {
            ConfigLockTimeout = TimeSpan.FromSeconds(2),
            VolumeLockTimeout = TimeSpan.FromSeconds(1),
        });
        return new CommandRun(code, output.ToString(), error.ToString(), sink);
    }

    private Task<CommandRun> Shared(params string[] args) => Shared(true, args);

    private void WriteRecord(SharedClusterRecord record)
    {
        Directory.CreateDirectory(HeartbeatFolder);
        File.WriteAllBytes(SharedVolumeFiles.ClusterRecordPath(Root, "_default"), SharedFileStore.Serialize(record));
    }

    private SharedClusterRecord ReadRecord() =>
        Assert.IsType<ClusterRecordFound>(SharedFileStore.ReadClusterRecord(SharedVolumeFiles.ClusterRecordPath(Root, "_default")).Value).Record;

    private static SharedClusterRecord Record() => new()
    {
        ClusterName = "hvocfs2",
        Port = 7777,
        DeadThreshold = 61,
        IdleTimeoutMs = 60000,
        KeepaliveDelayMs = 2000,
        ReconnectDelayMs = 2000,
        FenceMethod = SharedFenceMethod.Reset,
        Generation = 5,
        HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c",
        NextNodeNumber = 2,
        Nodes = [new SharedClusterNode("node0", "k8s-0", Guid.NewGuid(), "10.0.0.10", 0), new SharedClusterNode("node1", "k8s-1", Guid.NewGuid(), "10.0.0.11", 1)],
    };

    [Theory]
    [InlineData]
    [InlineData("bogus")]
    [InlineData("show")]
    [InlineData("show", "--name", "pvc-a", "--o2hb")]
    [InlineData("show", "--name", "PVC")]
    [InlineData("release-lease", "--name", "pvc-a", "--holder", "x", "--confirm")]
    [InlineData("release-lease", "--name", "pvc-a", "--holder", "6f1c9b9e-34b5-4b8e-9e0f-0c7e3a1b2c3d")]
    [InlineData("ocfs2-rebind", "--confirm")]
    [InlineData("ocfs2-rebind", "--hostname", "node0")]
    [InlineData("ocfs2-reset-record")]
    [InlineData("ocfs2-reset-record", "--confirm", "--port", "abc")]
    [InlineData("delete-o2hb")]
    [InlineData("delete-o2hb", "--confirm", "--name", "pvc-a")]
    [InlineData("enable", "--pool", "prod")]
    [InlineData("show", "--o2hb", "--pool", "_default")]
    public async Task BadArguments_AreUsageErrors_AndChangeNothing(params string[] args)
    {
        var run = await Shared(args);
        Assert.Equal(SharedCommand.ExitUsage, run.ExitCode);
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(Root)));
    }

    [Fact]
    public async Task Help_IsUsageOnStdout()
    {
        var run = await Shared(false, "--help");
        Assert.Equal(SharedCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("shared ocfs2-reset-record", run.Output, StringComparison.Ordinal);
        Assert.Equal("", run.Error);
    }

    [Fact]
    public async Task NotElevated_IsRefused()
    {
        var run = await Shared(false, "enable");
        Assert.Equal(SharedCommand.ExitFailure, run.ExitCode);
        Assert.Contains("elevated", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnableDisable_EditClusterJson_AndAreAudited()
    {
        Assert.Equal(SharedCommand.ExitSuccess, (await Shared("enable")).ExitCode);
        Assert.True(Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.Load(ClusterConfigManager.SharedPath(Root)).Value).Settings.SharedVolumes.Enabled);

        var again = await Shared("enable");
        Assert.Contains("No change", again.Output, StringComparison.Ordinal);
        Assert.Empty(again.Audit.Events);

        var disabled = await Shared("disable");
        Assert.Equal(SharedCommand.ExitSuccess, disabled.ExitCode);
        Assert.False(Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.Load(ClusterConfigManager.SharedPath(Root)).Value).Settings.SharedVolumes.Enabled);
        Assert.Contains(disabled.Audit.Events, e => e.RenderMessage().Contains("SharedVolumes.Enabled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Rebind_WritesAnApprovalThatExpiresInOneHour_AndIsAuditedAtWarning()
    {
        WriteRecord(Record());

        var run = await Shared("ocfs2-rebind", "--hostname", "node1", "--confirm");

        Assert.Equal(SharedCommand.ExitSuccess, run.ExitCode);
        var record = ReadRecord();
        Assert.Equal(new SharedRebindApproval("node1", Now.AddHours(1)), record.RebindApproved);
        Assert.Equal(6, record.Generation);
        Assert.Contains(run.Audit.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning);

        Assert.Equal(SharedCommand.ExitFailure, (await Shared("ocfs2-rebind", "--hostname", "node9", "--confirm")).ExitCode);
    }

    [Fact]
    public async Task Rebind_WithoutARecord_IsRefused()
    {
        var run = await Shared("ocfs2-rebind", "--hostname", "node1", "--confirm");
        Assert.Equal(SharedCommand.ExitFailure, run.ExitCode);
        Assert.Contains("no OCFS2 cluster record", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResetRecord_IsRefusedWhileAnyHeartbeatHolderLeaseFileExists_ThenClearsNodesAndKeepsTheName()
    {
        WriteRecord(Record());
        await _holders.TryAcquireAsync(Heartbeat, Guid.NewGuid(), "node0", default);
        _time.Advance(TimeSpan.FromHours(1)); // even an expired one

        var refused = await Shared("ocfs2-reset-record", "--confirm");
        Assert.Equal(SharedCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("holder leases", refused.Error, StringComparison.Ordinal);
        Assert.Equal(2, ReadRecord().Nodes.Count);

        foreach (var lease in Directory.EnumerateFiles(HeartbeatFolder, "*.lease"))
        {
            File.Delete(lease);
        }

        var reset = await Shared("ocfs2-reset-record", "--confirm", "--dead-threshold", "91", "--port", "7778");
        Assert.Equal(SharedCommand.ExitSuccess, reset.ExitCode);
        var record = ReadRecord();
        Assert.Empty(record.Nodes);
        Assert.Equal(0, record.NextNodeNumber);
        Assert.Equal("hvocfs2", record.ClusterName);
        Assert.Equal("0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", record.HeartbeatRegionUuid);
        Assert.Equal(91, record.DeadThreshold);
        Assert.Equal(7778, record.Port);
        Assert.Equal(6, record.Generation);

        Assert.Equal(SharedCommand.ExitFailure, (await Shared("ocfs2-reset-record", "--confirm", "--keepalive-ms", "60000")).ExitCode);
    }

    [Fact]
    public async Task DeleteO2hb_IsRefusedWithAHolderLease_OrAVmHereAttached_ThenDeletesTheVolumeAndTheRecord()
    {
        WriteRecord(Record());
        File.WriteAllText(Path.Combine(HeartbeatFolder, SharedVolumeFiles.DiskFileName), "vhds");
        var vm = Guid.NewGuid();
        await _holders.TryAcquireAsync(Heartbeat, vm, "node0", default);

        var held = await Shared("delete-o2hb", "--confirm");
        Assert.Equal(SharedCommand.ExitFailure, held.ExitCode);
        Assert.Contains("holder leases", held.Error, StringComparison.Ordinal);
        File.Delete(Path.Combine(HeartbeatFolder, SharedVolumeFiles.HolderLeaseFileName(vm)));

        var node = _hyperV.AddVm("node-0", VmState.Off, FakeHyperVHost.Disk(Path.Combine(HeartbeatFolder, SharedVolumeFiles.DiskFileName)));
        var attached = await Shared("delete-o2hb", "--confirm");
        Assert.Equal(SharedCommand.ExitFailure, attached.ExitCode);
        Assert.Contains("node-0", attached.Error, StringComparison.Ordinal);
        _hyperV.RemoveVm(node.Id);

        // Without a volume.json nothing proves the disk.vhds is the heartbeat volume's: unexpected, nothing deleted.
        var unrecorded = await Shared("delete-o2hb", "--confirm");
        Assert.Equal(SharedCommand.ExitFailure, unrecorded.ExitCode);
        Assert.Contains("didn't record", unrecorded.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(HeartbeatFolder, SharedVolumeFiles.DiskFileName)));

        File.WriteAllBytes(SharedVolumeFiles.RecordPath(Root, Heartbeat), SharedFileStore.Serialize(new SharedVolumeRecord
        {
            Pool = "_default", Name = "_o2hb", Kind = SharedRecordKind.O2hb, SizeBytes = 1 << 30, Members = [], Slots = 1,
            CreatedUtc = Now, AgentVersion = "test", State = SharedRecordState.Ready,
        }));
        var deleted = await Shared("delete-o2hb", "--confirm");
        Assert.Equal(SharedCommand.ExitSuccess, deleted.ExitCode);
        Assert.False(Directory.Exists(HeartbeatFolder));
        Assert.Contains(deleted.Audit.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning);
    }

    [Fact]
    public async Task ReleaseLease_RefusalsAndTheCompareAndDelete()
    {
        var key = new SharedVolumeKey("_default", "pvc-a");
        Directory.CreateDirectory(SharedVolumeFiles.VolumeFolder(Root, key));
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(SharedVolumeFiles.DiskPath(Root, key)));
        await _holders.TryAcquireAsync(key, vm.Id, "node-1", default);
        string[] args = ["release-lease", "--name", "pvc-a", "--holder", vm.Id.ToString(), "--confirm"];

        // The holder VM is here, running, with the disk: never released, not even with --force.
        var running = await Shared([.. args, "--force"]);
        Assert.Equal(SharedCommand.ExitFailure, running.ExitCode);
        Assert.Contains("has the disk", running.Error, StringComparison.Ordinal);

        // The cluster knows the VM: refused unless --force.
        _hyperV.RemoveVm(vm.Id);
        _cluster.Result = new ClusterVmFound("Virtual Machine node-1", "Offline");
        Assert.Equal(SharedCommand.ExitFailure, (await Shared(args)).ExitCode);

        // This host's VMs can't be listed: refused unless --force.
        _cluster.Result = new ClusterVmNotFound();
        _hyperV.QueryError = "VMMS down (test)";
        Assert.Equal(SharedCommand.ExitFailure, (await Shared(args)).ExitCode);
        _hyperV.QueryError = null;

        var released = await Shared(args);
        Assert.Equal(SharedCommand.ExitSuccess, released.ExitCode);
        Assert.IsType<NoLease>((await _holders.ReadAsync(key, vm.Id, default)).Value);
        Assert.Contains(released.Audit.Events, e => e.Level == Serilog.Events.LogEventLevel.Warning && e.RenderMessage().Contains("release-lease", StringComparison.Ordinal));

        Assert.Equal(SharedCommand.ExitSuccess, (await Shared(args)).ExitCode); // nothing left: exit 0
    }

    [Fact]
    public async Task ReleaseLease_ACorruptHolderLease_IsNeverReleasedByHand()
    {
        var key = new SharedVolumeKey("_default", "pvc-a");
        Directory.CreateDirectory(SharedVolumeFiles.VolumeFolder(Root, key));
        var vm = Guid.NewGuid();
        File.WriteAllText(Path.Combine(SharedVolumeFiles.VolumeFolder(Root, key), SharedVolumeFiles.HolderLeaseFileName(vm)), "{ corrupt");

        Assert.Equal(SharedCommand.ExitFailure, (await Shared("release-lease", "--name", "pvc-a", "--holder", vm.ToString(), "--confirm", "--force")).ExitCode);
        Assert.Single(Directory.EnumerateFiles(SharedVolumeFiles.VolumeFolder(Root, key), "*.lease"));
    }

    [Fact]
    public async Task Show_PrintsTheRecordHoldersAttachmentsAndClusterRecord()
    {
        WriteRecord(Record());
        await _holders.TryAcquireAsync(Heartbeat, Guid.NewGuid(), "node0", default);

        var run = await Shared("show", "--o2hb");

        Assert.Equal(SharedCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("node0", run.Output, StringComparison.Ordinal);
        Assert.Contains("cluster hvocfs2, generation 5", run.Output, StringComparison.Ordinal);
        Assert.Contains("not attached to any VM on this host", run.Output, StringComparison.Ordinal);

        Assert.Equal(SharedCommand.ExitFailure, (await Shared("show", "--name", "pvc-none")).ExitCode);
    }
}
