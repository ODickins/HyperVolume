extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

public sealed class FakeNodeVolumes : INodeVolumesSource
{
    public NodeVolumesResult Answer { get; set; } = new VolumesInUse(new HashSet<string>());

    public int Calls { get; private set; }

    public Task<NodeVolumesResult> GetVolumesInUseAsync(CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(Answer);
    }
}

/// <summary>The orphan report: attached per the agent, not mounted, not locked, not in volumesInUse → Warning + metric; nothing else.</summary>
public sealed class OrphanCheckTests : IAsyncLifetime
{
    private StagingHarness _h = null!;
    private FakeNodeVolumes _node = null!;
    private CsiMetrics _metrics = null!;
    private OrphanCheck _check = null!;
    private readonly FakeEventSink _sink = new();
    private NodeEvents _events = null!;

    public async Task InitializeAsync()
    {
        _h = StagingHarness.Start();
        _node = new FakeNodeVolumes();
        _metrics = new CsiMetrics();
        _events = new NodeEvents(_sink, _metrics, NodeEventOptions.Default, TimeProvider.System, _h.Logger<NodeEvents>());
        await _events.StartAsync(CancellationToken.None);
        _check = new OrphanCheck(
            _h.Cache, _node, _h.Guest, _h.Mounter, _h.Locks, _h.Operations, _metrics, OrphanCheckOptions.Default, TimeProvider.System,
            _h.Logger<OrphanCheck>(), _events);
        _h.AddVolume("pvc-a");
        _h.Model.AttachDirectly(_h.Model.Volume(PoolName, "pvc-a")!, VmA);
        await _h.RefreshHandshake();
    }

    public async Task DisposeAsync()
    {
        await _events.StopAsync(CancellationToken.None);
        _events.Dispose();
        _metrics.Dispose();
        _check.Dispose();
        await _h.DisposeAsync();
    }

    private string Id => _h.VolumeId("pvc-a");

    private Task<IReadOnlyList<string>?> Run() => _check.RunOnceAsync(CancellationToken.None);

    [LinuxFact]
    public async Task AttachedButUnused_IsReported_AndNothingIsTouched()
    {
        Assert.Equal([Id], await Run());
        await Eventually(() => _sink.Events.Count == 1, "the OrphanedVolume event");
        Assert.Equal(NodeEventReasons.OrphanedVolume, _sink.Events.Single().Reason);
        Assert.Contains(Id, _sink.Events.Single().Message, StringComparison.Ordinal);
        Assert.Equal([Id], await Run());
        await Task.Delay(50);
        Assert.Single(_sink.Events); // throttled: once per volume per 30 minutes

        Assert.Equal(1, _metrics.CurrentOrphans);
        Assert.Contains(_h.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains(Id, StringComparison.Ordinal) && e.Contains("Runbook", StringComparison.Ordinal));
        Assert.Equal(VmA, _h.Model.Volume(PoolName, "pvc-a")!.AttachedTo);
        Assert.Empty(_h.Agent.Received(DetachVolumeRequest.TypeName));
        Assert.Empty(_h.Mounter.Calls);
    }

    [LinuxFact]
    public async Task Mounted_IsNotAnOrphan()
    {
        _h.Guest.Locate(_h.Model.Vms[VmA].ControllerVmbusId(0), _h.Model.Volume(PoolName, "pvc-a")!.ControllerLocation);
        _h.Mounter.Add("/var/lib/kubelet/plugins/kubernetes.io/csi/x/globalmount", _h.Guest.NumberOf("pvc-a"));

        Assert.Empty((await Run())!);
        Assert.Equal(0, _metrics.CurrentOrphans);
    }

    [LinuxFact]
    public async Task InVolumesInUse_IsNotAnOrphan()
    {
        _node.Answer = new VolumesInUse(new HashSet<string> { OrphanRules.VolumesInUseName("csi.hypervolume.io", Id) });

        Assert.Empty((await Run())!);
    }

    [LinuxFact]
    public async Task LockHeldByAnotherProcess_IsNotAnOrphan()
    {
        var other = new VolumeLocks(_h.PluginDir, TimeProvider.System);
        using var held = Assert.IsType<VolumeLock>((await other.AcquireAsync(Id, CancellationToken.None)).Value);

        Assert.Empty((await Run())!);
    }

    [LinuxFact]
    public async Task LockFileThatNobodyHolds_DoesntCount()
    {
        var other = new VolumeLocks(_h.PluginDir, TimeProvider.System);
        Assert.IsType<VolumeLock>((await other.AcquireAsync(Id, CancellationToken.None)).Value).Dispose();

        Assert.Equal([Id], await Run());
    }

    [LinuxFact]
    public async Task StageInFlight_IsNotAnOrphan()
    {
        _h.Formatter.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.AddVolume("pvc-b");
        var stage = _h.Stage(_h.VolumeId("pvc-b"), _h.Staging());
        await Eventually(() => !_h.Formatter.Calls.IsEmpty, "mkfs to start");
        await _h.RefreshHandshake();

        Assert.Equal([Id], await Run()); // pvc-b is attached but its stage holds the lock

        _h.Formatter.Gate.SetResult();
        Assert.Equal(CsiStatus.Ok, await Within(stage));
    }

    [LinuxFact]
    public async Task MountTableUnreadable_ReportsNothing()
    {
        _h.Mounter.TableUnavailable = true;

        Assert.Empty((await Run())!);
    }

    [LinuxFact]
    public async Task NodeUnreadable_SkipsTheCycle_WarningOnce()
    {
        _node.Answer = new NodeLookupFailed("403 Forbidden");

        Assert.Null(await Run());
        Assert.Null(await Run());

        Assert.Single(_h.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("403", StringComparison.Ordinal));
        Assert.False(_check.Disabled);
    }

    [LinuxFact]
    public async Task NotInACluster_DisablesTheCheck()
    {
        _node.Answer = new NotInCluster("no service account");

        Assert.Null(await Run());

        Assert.True(_check.Disabled);
        Assert.Contains(_h.Logs.Entries, e => e.Contains("Orphan check disabled", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task AgentNotReady_Skips_WithoutAskingKubernetes()
    {
        _h.Cache.Record(new driver::HyperVolume.Csi.Agent.AgentTransportFailure(driver::HyperVolume.Csi.Agent.AgentTransportFailureKind.Unreachable, "down"), DateTimeOffset.UtcNow);

        Assert.Null(await Run());
        Assert.Equal(0, _node.Calls);
    }

    [LinuxFact]
    public async Task OutsideACluster_TheKubernetesSourceSaysSo()
    {
        using var api = KubernetesApi.InCluster(null, null, "/nonexistent/token", "/nonexistent/ca.crt", TimeProvider.System);
        Assert.IsType<NotInCluster>((await new KubernetesNodeVolumes(null, api).GetVolumesInUseAsync(CancellationToken.None)).Value);
        Assert.IsType<NotInCluster>((await new KubernetesNodeVolumes("node-1", api).GetVolumesInUseAsync(CancellationToken.None)).Value);
    }
}
