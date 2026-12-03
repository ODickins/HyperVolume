extern alias driver;

using System.Collections.Concurrent;
using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>Records every event; can answer "disabled" or "failed".</summary>
public sealed class FakeEventSink : INodeEventSink
{
    public ConcurrentQueue<NodeEvent> Events { get; } = new();

    public NodeEventResult Answer { get; set; } = new NodeEventSent();

    public Task<NodeEventResult> SendAsync(NodeEvent nodeEvent, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Events.Enqueue(nodeEvent);
        return Task.FromResult(Answer);
    }
}

/// <summary>Design §12: the driver's Node events, throttled per condition; what triggers each.</summary>
public sealed class NodeEventsTests : IAsyncLifetime
{
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly FakeEventSink _sink = new();
    private readonly CsiMetrics _metrics = new();
    private NodeEvents _events = null!;

    public async Task InitializeAsync()
    {
        _events = new NodeEvents(_sink, _metrics, NodeEventOptions.Default, _clock, NullLogger<NodeEvents>.Instance);
        await _events.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _events.StopAsync(CancellationToken.None);
        _events.Dispose();
        _metrics.Dispose();
    }

    private Task Sent(int count) => Eventually(() => _events.Sent == count && _sink.Events.Count == count, $"{count} event(s) sent");

    [LinuxFact]
    public async Task SameCondition_OncePerThrottleWindow_OtherConditionsIndependently()
    {
        Assert.True(_events.Report(NodeEventReasons.OrphanedVolume, "vol-1", "one"));
        Assert.False(_events.Report(NodeEventReasons.OrphanedVolume, "vol-1", "one again"));
        Assert.True(_events.Report(NodeEventReasons.OrphanedVolume, "vol-2", "another volume"));
        Assert.True(_events.Report(NodeEventReasons.SelfCheckFailed, "", "self-check"));
        await Sent(3);

        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.False(_events.Report(NodeEventReasons.OrphanedVolume, "vol-1", "still"));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(_events.Report(NodeEventReasons.OrphanedVolume, "vol-1", "after 30 minutes"));
        await Sent(4);

        Assert.Equal(["one", "another volume", "self-check", "after 30 minutes"], _sink.Events.Select(e => e.Message));
    }

    [LinuxFact]
    public async Task Disabled_OrFailing_DropsEvents_WithoutThrowing()
    {
        _sink.Answer = new NodeEventsDisabled("not in a pod");
        _events.Report(NodeEventReasons.SelfCheckFailed, "", "x");
        _sink.Answer = new NodeEventFailed("forbidden");
        _events.Report(NodeEventReasons.OrphanedVolume, "v", "y");
        await Eventually(() => _sink.Events.Count == 2, "both attempted");
        Assert.Equal(0, _events.Sent);
    }

    [LinuxFact]
    public void KubernetesEvent_IsAWarningOnTheNode_InDefault_FromTheDriver()
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        var built = KubernetesNodeEvents.Build("node-1", "uid-1", new NodeEvent(NodeEventReasons.StorageIdChanged, new string('m', 2000)), now);

        Assert.Equal("default", built.Metadata.Namespace);
        Assert.Equal("node-1.hypervolume.", built.Metadata.GenerateName);
        Assert.Equal(("v1", "Node", "node-1", "uid-1"), (built.InvolvedObject.ApiVersion, built.InvolvedObject.Kind, built.InvolvedObject.Name, built.InvolvedObject.Uid));
        Assert.Equal(("Warning", "StorageIdChanged"), (built.Type, built.Reason));
        Assert.Equal(("csi.hypervolume.io", "node-1"), (built.Source.Component, built.Source.Host));
        Assert.Equal(("csi.hypervolume.io", "node-1"), (built.ReportingComponent, built.ReportingInstance));
        Assert.Equal(1024, built.Message.Length);
        Assert.Equal(("2026-12-03T10:00:00Z", "2026-12-03T10:00:00Z", 1), (built.FirstTimestamp, built.LastTimestamp, built.Count));
    }

    [LinuxFact]
    public async Task KubernetesSink_OutsideACluster_IsDisabled()
    {
        using var api = KubernetesApi.InCluster(null, null, "/nonexistent/token", "/nonexistent/ca.crt", TimeProvider.System);
        Assert.IsType<NodeEventsDisabled>((await new KubernetesNodeEvents(null, api).SendAsync(new NodeEvent("R", "m"), DateTimeOffset.UtcNow, CancellationToken.None)).Value);
        Assert.IsType<NodeEventsDisabled>((await new KubernetesNodeEvents("node-1", api).SendAsync(new NodeEvent("R", "m"), DateTimeOffset.UtcNow, CancellationToken.None)).Value);
    }
}

/// <summary>What the readiness loop's handshakes turn into: storage-ID change, handshake warnings, no free SCSI slots.</summary>
public sealed class NodeConditionWatcherTests : IAsyncLifetime
{
    private AgentHarness _agent = null!;
    private readonly AgentHandshakeCache _cache = new();
    private readonly FakeEventSink _sink = new();
    private readonly CsiMetrics _metrics = new();
    private NodeEvents _events = null!;
    private NodeConditionWatcher _watcher = null!;

    public async Task InitializeAsync()
    {
        _agent = AgentHarness.Start();
        _events = new NodeEvents(_sink, _metrics, NodeEventOptions.Default, TimeProvider.System, NullLogger<NodeEvents>.Instance);
        await _events.StartAsync(CancellationToken.None);
        _watcher = new NodeConditionWatcher(_cache, _events, NullLogger<NodeConditionWatcher>.Instance);
        await _watcher.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _watcher.StopAsync(CancellationToken.None);
        await _events.StopAsync(CancellationToken.None);
        _events.Dispose();
        _metrics.Dispose();
        await _agent.DisposeAsync();
    }

    private async Task Handshake() => _cache.Record(await _agent.Client.HandshakeAsync(), DateTimeOffset.UtcNow);

    private Task Reasons(params string[] reasons) =>
        Eventually(() => _sink.Events.Select(e => e.Reason).Order().SequenceEqual(reasons.Order()), $"events {string.Join(", ", reasons)}");

    [LinuxFact]
    public async Task Healthy_NoEvents()
    {
        await Handshake();
        await Handshake();
        await Task.Delay(100);
        Assert.Empty(_sink.Events);
    }

    [LinuxFact]
    public async Task StorageIdChange_IsAnEvent_OncePerNewId()
    {
        await Handshake();
        _agent.Model.StorageId = Guid.NewGuid();
        await Handshake();
        await Handshake();

        await Reasons(NodeEventReasons.StorageIdChanged);
        Assert.Contains(_agent.Model.StorageId!.Value.ToString("D"), _sink.Events.Single().Message, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task CheckpointWarnings_AreEvents_WithWhatToDo()
    {
        _agent.Model.Vms[VmA].CheckpointsEnabled = true;
        _agent.Model.Vms[VmA].HasCheckpoints = true;
        await Handshake();

        await Reasons(NodeEventReasons.CheckpointWarning, NodeEventReasons.CheckpointWarning);
        Assert.Contains(_sink.Events, e => e.Message.Contains("Set-VM -CheckpointType Disabled", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task NoFreeScsiSlots_IsAnEvent()
    {
        _agent.Model.Vms[VmA].SlotsPerController = 1; // LUN 0 holds the OS disk
        _agent.Model.Vms[VmA].MaxManagedVolumes = 0;
        await Handshake();

        await Reasons(NodeEventReasons.NoFreeScsiSlots);
    }
}
