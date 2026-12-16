extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using HyperVolume.Protocol;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// A DaemonSet rendered for the wrong kubelet root directory: NodeStage and NodePublish refuse before doing anything,
/// <c>/readyz</c> fails and a Node event names the preset (MicroK8s with the chart defaults, 2026-12-16).
/// </summary>
public sealed class KubeletPathGuardTests : IAsyncLifetime
{
    private const string Snap = "/var/snap/microk8s/common/var/lib/kubelet";

    private StagingHarness _h = null!;
    private CsiMetrics _metrics = null!;
    private readonly FakeEventSink _sink = new();
    private NodeEvents _events = null!;

    public async Task InitializeAsync()
    {
        _h = StagingHarness.Start();
        _metrics = new CsiMetrics();
        _events = new NodeEvents(_sink, _metrics, NodeEventOptions.Default, TimeProvider.System, _h.Logger<NodeEvents>());
        await _events.StartAsync(CancellationToken.None);
        _h.AddVolume("pvc-a");
        await _h.RefreshHandshake();
    }

    public async Task DisposeAsync()
    {
        await _events.StopAsync(CancellationToken.None);
        _events.Dispose();
        _metrics.Dispose();
        await _h.DisposeAsync();
    }

    private KubeletPathGuard Guard(string kubeletDir) => new(kubeletDir, _h.Logger<KubeletPathGuard>(), _events);

    private NodeStager StagerWith(KubeletPathGuard guard) => new(
        _h.Agent.Client, _h.Cache, _h.Guest, _h.Inspector, _h.Formatter, _h.Mounter, _h.Probe, _h.Teardown, _h.Operations,
        DiskIdentityPolicy.Warn, StagingHarness.FastTimings, _h.Time, _h.Logger<NodeStager>(), _events, guard);

    [LinuxFact]
    public async Task NodeStage_OutsideTheKubeletDir_RefusesBeforeAttaching()
    {
        var guard = Guard("/var/lib/kubelet");
        var stager = StagerWith(guard);

        var status = await stager.StageAsync(
            new StageRequest(_h.VolumeId("pvc-a"), Snap + "/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount", NodePublisherTests.Capability()),
            CancellationToken.None);

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("values.microk8s.yaml", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Agent.Received(AttachVolumeRequest.TypeName));
        Assert.Null(_h.Model.Volume(PoolName, "pvc-a")!.AttachedTo);
        Assert.NotNull(guard.Mismatch);
        await Eventually(() => _sink.Events.Count == 1, "the KubeletDirMismatch event");
        Assert.Equal(NodeEventReasons.KubeletDirMismatch, _sink.Events.Single().Reason);
    }

    [LinuxFact]
    public async Task NodeStage_UnderTheKubeletDir_Stages()
    {
        var staging = _h.Staging();
        var guard = Guard(Path.GetDirectoryName(staging)!);

        Assert.Equal(CsiStatus.Ok, await StagerWith(guard).StageAsync(new StageRequest(_h.VolumeId("pvc-a"), staging, NodePublisherTests.Capability()), CancellationToken.None));
        Assert.Null(guard.Mismatch);
    }

    [LinuxFact]
    public async Task NodePublish_OutsideTheKubeletDir_Refuses_WithoutLookingAtMounts()
    {
        var guard = Guard("/var/lib/kubelet");
        var publisher = new NodePublisher(_h.Mounter, "/var/lib/kubelet", _h.Logger<NodePublisher>(), guard);

        var status = await publisher.PublishAsync(
            new PublishRequest(_h.VolumeId("pvc-a"), "/var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount", Snap + "/pods/uid/volumes/kubernetes.io~csi/pvc-a/mount", NodePublisherTests.Capability(), false),
            CancellationToken.None);

        Assert.Equal(StatusCode.FailedPrecondition, status.Code);
        Assert.Contains("target_path", status.Message, StringComparison.Ordinal);
        Assert.Empty(_h.Mounter.Calls);
    }

    [LinuxFact]
    public void TheFirstMismatch_FailsReadiness_IsLoggedOnce_AndStays()
    {
        var guard = Guard("/var/lib/kubelet");
        var readiness = new NodeReadiness(_h.Cache, new SelfCheckState { Result = new driver::HyperVolume.Csi.Devices.SelfCheckPassed() }, kubeletPaths: guard);
        Assert.True(readiness.Check().Ready);

        Assert.NotNull(guard.Check("staging_target_path", Snap + "/plugins/a"));
        Assert.NotNull(guard.Check("target_path", Snap + "/pods/b"));
        Assert.Null(guard.Check("target_path", "/var/lib/kubelet/pods/c"));

        var reason = Assert.Single(readiness.Check().Reasons);
        Assert.StartsWith($"kubelet directory: kubelet's staging_target_path {Snap}/plugins/a", reason, StringComparison.Ordinal);
        Assert.Single(_h.Logs.Entries, e => e.StartsWith("Error", StringComparison.Ordinal) && e.Contains("Kubelet directory mismatch", StringComparison.Ordinal));
    }
}
