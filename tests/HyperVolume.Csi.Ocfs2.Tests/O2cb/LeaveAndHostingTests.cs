using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

public sealed class LeaveTests
{
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly FakeConfigfs _configfs = new();
    private readonly FakeNodeHost _host = new("vm-0", "10.0.0.1");
    private readonly FakeEvents _events = new();

    public LeaveTests()
    {
        _configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", 1, "10.0.0.2", 7777, false)], "ABC", active: true);
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        agent.CreateAsync(SharedVolumeRef.Heartbeat, 1L << 30, 1, TestIds.StorageId, CancellationToken.None).Wait();
        agent.AttachAsync(SharedVolumeRef.Heartbeat, TestIds.StorageId, CancellationToken.None).Wait();
    }

    private ClusterLeaver Leaver(params Ocfs2Mount[] mounts) =>
        new(new FakeScanner(mounts), _configfs, _host, new ModelSharedAgent(_model, TestIds.Vm1), _events, Log.For<ClusterLeaver>());

    private FakeSharedVolume Heartbeat => _model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!;

    [LinuxFact]
    public async Task NothingMounted_TearsDownInOrder_RemovesTheUnit_DetachesTheHeartbeat()
    {
        var outcome = await Leaver().LeaveAsync("hvocfs2", TestIds.StorageId, CancellationToken.None);

        Assert.IsType<LeftCluster>(outcome.Value);
        Assert.Equal(["cluster/hvocfs2/heartbeat/ABC", "cluster/hvocfs2/node/vm-0", "cluster/hvocfs2/node/vm-1", "cluster/hvocfs2"], _configfs.Removed);
        Assert.Contains("remove unit", _host.Calls);
        Assert.Empty(Heartbeat.AttachedTo);
    }

    [LinuxFact]
    public async Task AMountInAnotherNamespace_Stays_AndTouchesNothing()
    {
        var outcome = await Leaver(new Ocfs2Mount("mnt:[4026532999]", "/data", "/dev/sdc", 777)).LeaveAsync("hvocfs2", TestIds.StorageId, CancellationToken.None);

        Assert.IsType<StayedInCluster>(outcome.Value);
        Assert.Empty(_configfs.Removed);
        Assert.NotEmpty(Heartbeat.AttachedTo);
        Assert.DoesNotContain("remove unit", _host.Calls);
    }

    [LinuxFact]
    public async Task Ebusy_RefusesTheLeave_NeverForced_AndKeepsTheHeartbeatDisk()
    {
        _configfs.BusyOn.Add("cluster/hvocfs2/heartbeat/ABC");

        var outcome = await Leaver().LeaveAsync("hvocfs2", TestIds.StorageId, CancellationToken.None);

        Assert.Contains("nothing forced", Assert.IsType<LeaveRefused>(outcome.Value).Reason);
        Assert.Empty(_configfs.Removed);
        Assert.NotEmpty(Heartbeat.AttachedTo);
        Assert.True(_events.Has(Kubernetes.Ocfs2EventReasons.Leave));
    }

    [LinuxFact]
    public async Task HostShuttingDown_LeavesTheUnitInPlace()
    {
        _host.Stopping = true;
        Assert.IsType<LeftCluster>((await Leaver().LeaveAsync("hvocfs2", TestIds.StorageId, CancellationToken.None)).Value);
        Assert.DoesNotContain("remove unit", _host.Calls);
    }

    [LinuxFact]
    public async Task UnknownStorageId_LeavesTheHeartbeatDiskAttached_Harmlessly()
    {
        var outcome = await Leaver().LeaveAsync("hvocfs2", null, CancellationToken.None);
        Assert.Contains("harmless", Assert.IsType<LeftCluster>(outcome.Value).Detail);
        Assert.NotEmpty(Heartbeat.AttachedTo);
    }

    [LinuxFact]
    public async Task AnotherCluster_IsLeftAlone()
    {
        _configfs.AddCluster("legacy", [new ConfigfsNode("x", 0, "10.0.0.9", 7777, true)], "DEF", active: true);
        Assert.IsType<LeftCluster>((await Leaver().LeaveAsync("hvocfs2", TestIds.StorageId, CancellationToken.None)).Value);
        Assert.Contains("cluster/legacy", _configfs.Dirs);
    }

    [LinuxFact]
    public void ProcScanner_ReadsThisMachinesNamespaces()
    {
        var scan = new ProcMountScanner().Scan();
        Assert.All(scan.Mounts, m => Assert.NotEmpty(m.Target));
    }
}

public sealed class HostingTests
{
    [LinuxFact]
    public void Metrics_HaveTheirOwnPrefix_AndNeverTheExistingDriversSeries()
    {
        using var exporter = new Ocfs2PrometheusExporter();
        using var metrics = new Ocfs2Metrics();
        metrics.RecordRpc("NodeStageVolume", "OK", TimeSpan.FromMilliseconds(5));
        metrics.RecordAgentRequest("attachSharedVolume", "ok", TimeSpan.FromMilliseconds(5));
        metrics.RecordEvent("Ocfs2Ready");
        metrics.SetReady(true);

        var text = exporter.Render();

        Assert.Contains("hypervolume_ocfs2_rpc_duration_seconds_bucket", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_ocfs2_agent_request_duration_seconds_count{request=\"attachSharedVolume\",result=\"ok\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_ocfs2_events_total{reason=\"Ocfs2Ready\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_ocfs2_ready 1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hypervolume_csi_", text, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void TheExistingExporter_NeverSeesOcfs2Series()
    {
        using var existing = new PrometheusExporter();
        using var metrics = new Ocfs2Metrics();
        metrics.RecordRpc("NodeStageVolume", "OK", TimeSpan.FromMilliseconds(5));
        Assert.DoesNotContain("ocfs2", existing.Render(), StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task ResizerMode_ServesReadyz_AndMetrics_WithoutHypervolumeCsiSeries()
    {
        var dir = ShortDir();
        var port = FreePort();
        var options = new Ocfs2Options { Mode = Ocfs2Mode.Resizer, SocketPath = Path.Combine(dir, "c.sock"), HttpPort = port };
        await using var app = Ocfs2App.Build(options, logging => logging.ClearProviders());
        await app.StartAsync();
        try
        {
            using var http = new HttpClient();
            Assert.Equal("ok\n", await http.GetStringAsync($"http://127.0.0.1:{port}/readyz"));
            var metrics = await http.GetStringAsync($"http://127.0.0.1:{port}/metrics");
            Assert.Contains("hypervolume_ocfs2_ready", metrics, StringComparison.Ordinal);
            Assert.DoesNotContain("hypervolume_csi_", metrics, StringComparison.Ordinal);
            Assert.Null(app.Services.GetService(typeof(CsiMetrics)));
            Assert.Null(app.Services.GetService(typeof(AgentConnectionPool))); // key-less: never opens vsock
            Assert.True(File.Exists(options.SocketPath));
        }
        finally
        {
            await app.StopAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    [LinuxFact]
    public void NodeMode_WiresItsOwnServices_NeverTheExistingDriversMetrics()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Ocfs2App.AddNodeServices(services, new Ocfs2Options { Mode = Ocfs2Mode.Node, KeyFile = "/k", NodeName = "n" });
        Assert.DoesNotContain(services, s => s.ServiceType == typeof(CsiMetrics));
        Assert.Contains(services, s => s.ServiceType == typeof(ISharedAgentClient));
        Assert.Contains(services, s => s.ServiceType == typeof(O2cbManager));
    }

    internal static string ShortDir()
    {
        var root = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } run && Directory.Exists(run) ? run : "/tmp";
        return Directory.CreateDirectory(Path.Combine(root, "hvo-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class OptionsTests
{
    private static Ocfs2OptionsResult Load(params string[] args) => Ocfs2OptionsLoader.Load(args, []);

    [LinuxFact]
    public void Node_Defaults()
    {
        var options = Assert.IsType<Ocfs2Options>(Load("--mode", "node", "--key-file", "/k").Value);
        Assert.Equal(("/csi/csi.sock", "/var/lib/kubelet/plugins/ocfs2.hypervolume.io", 9821, 8), (options.SocketPath, options.PluginDir, options.HttpPort, options.MaxVolumesPerNode));
        Assert.Equal(O2cbSeed.Default, options.Seed);
        Assert.Equal("/var/lib/kubelet/plugins/ocfs2.hypervolume.io/locks/ocfs2-node", options.NodeLockPath);
    }

    [LinuxFact]
    public void Resizer_NeedsNoKey() => Assert.IsType<Ocfs2Options>(Load("--mode=resizer").Value);

    [LinuxTheory]
    [InlineData("--mode", "bogus")]
    [InlineData("--mode", "node")]                                          // no key file
    [InlineData("--mode", "resizer", "--cluster-name", "far-too-long-cluster-name")]
    [InlineData("--mode", "resizer", "--network-cidr", "fd00::/64")]
    [InlineData("--mode", "resizer", "--keepalive-ms", "70000")]           // ≥ idle timeout
    [InlineData("--mode", "resizer", "--unknown", "1")]
    [InlineData("--mode", "resizer", "--mode", "node")]
    public void Invalid(params string[] args) => Assert.IsType<Ocfs2OptionsInvalid>(Load(args).Value);

    [LinuxFact]
    public void Environment_AndDownwardApi()
    {
        var options = Assert.IsType<Ocfs2Options>(Ocfs2OptionsLoader.Load([], [
            new("HYPERVOLUME_OCFS2_MODE", "node"), new("HYPERVOLUME_OCFS2_KEY_FILE", "/k"), new("NODE_NAME", "n1"), new("HOST_IP", "10.0.0.5"),
            new("POD_NAMESPACE", "hypervolume-system"), new("HYPERVOLUME_OCFS2_DEAD_THRESHOLD", "91")]).Value);
        Assert.Equal(("n1", "10.0.0.5", "hypervolume-system", 91), (options.NodeName, options.HostIp, options.Namespace, options.Seed.DeadThreshold));
    }
}

/// <summary>The real <see cref="SharedAgentClient"/> over the fake agent's socket (codec, pool, key) end to end.</summary>
public sealed class SharedAgentClientWireTests : IAsyncLifetime
{
    private readonly string _dir = HostingTests.ShortDir();
    private FakeAgentServer _server = null!;
    private AgentConnectionPool _pool = null!;
    private SharedAgentClient _client = null!;
    private Ocfs2Metrics _metrics = null!;

    public Task InitializeAsync()
    {
        var model = TestIds.Model();
        _server = new FakeAgentServer(model, TimeProvider.System, _dir);
        var socket = _server.Listen(TestIds.Vm1);
        var keyFile = Path.Combine(_dir, "key");
        File.WriteAllText(keyFile, TestIds.Key);
        var options = new AgentClientOptions();
        _pool = new AgentConnectionPool(new UnixSocketAgentTransport(socket), new AgentKeyReader(keyFile, TimeProvider.System, options.InvalidKeyRetryInterval),
            options, TimeProvider.System, NullLogger<AgentConnectionPool>.Instance);
        _metrics = new Ocfs2Metrics();
        _client = new SharedAgentClient(_pool, options, _metrics);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _pool.DisposeAsync();
        await _server.DisposeAsync();
        _metrics.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    [LinuxFact]
    public async Task CreateAttachClaimFormatDone_OverTheWire()
    {
        var volume = SharedVolumeRef.Data("pvc-1");
        Assert.True(Ocfs2ErrorMapping.TryGet(await _client.CreateAsync(volume, 2L << 30, 4, TestIds.StorageId, default), out var created, out _));
        Assert.True(created.Created);
        Assert.True(Ocfs2ErrorMapping.TryGet(await _client.AttachAsync(volume, TestIds.StorageId, default), out var attached, out _));
        Assert.Equal((false, 1L, true), (attached.Formatted, attached.Claim!.Generation, attached.Claim.Ours));
        Assert.True(Ocfs2ErrorMapping.TryGet(await _client.FormatAsync(volume, 1, SharedFormatAction.Renew, "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c", false, TestIds.StorageId, default), out _, out _));
        Assert.True(Ocfs2ErrorMapping.TryGet(await _client.FormatAsync(volume, 1, SharedFormatAction.Done, "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c", false, TestIds.StorageId, default), out var done, out _));
        Assert.Equal((true, "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c"), (done.Formatted, done.FsUuid));
        Assert.False(Ocfs2ErrorMapping.TryGet(await _client.FormatAsync(volume, 7, SharedFormatAction.Renew, null, false, TestIds.StorageId, default), out _, out var conflict));
        Assert.True(Ocfs2ErrorMapping.Is(conflict, ErrorCode.LeaseConflict));
    }

    [LinuxFact]
    public async Task ClusterRecord_CompareAndSwap_OverTheWire()
    {
        var record = ClusterRecordRules.NewRecord(O2cbSeed.Default);
        Assert.True(Ocfs2ErrorMapping.TryGet(await _client.PutClusterRecordAsync(record, 0, TestIds.StorageId, default), out var stored, out _));
        Assert.Equal(1, stored.Record!.Generation);
        Assert.False(Ocfs2ErrorMapping.TryGet(await _client.PutClusterRecordAsync(record, 0, TestIds.StorageId, default), out _, out var conflict));
        Assert.True(Ocfs2ErrorMapping.Is(conflict, ErrorCode.LeaseConflict));
        var changed = record with { ClusterName = "other", Generation = 2 };
        Assert.False(Ocfs2ErrorMapping.TryGet(await _client.PutClusterRecordAsync(changed, 1, TestIds.StorageId, default), out _, out var refused));
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, Assert.IsType<SharedRefusedResponse>(refused.Value).Reason);
    }

    [LinuxFact]
    public async Task StorageIdMismatch_IsRefused_BeforeAnythingIsTouched()
    {
        Assert.False(Ocfs2ErrorMapping.TryGet(await _client.CreateAsync(SharedVolumeRef.Data("pvc-x"), 1L << 30, 8, Guid.NewGuid().ToString("D"), default), out _, out var failure));
        Assert.True(Ocfs2ErrorMapping.Is(failure, ErrorCode.StorageIdMismatch));
    }
}
