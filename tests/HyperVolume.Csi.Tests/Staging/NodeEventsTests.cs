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
    public async Task ExpansionRefused_IsThrottledPerVolumeAndAgentCode_AndCarriesThePv()
    {
        var refusals = new ExpansionRefusalEvents(_events);

        refusals.Refused("s/pvc-a", "pvc-a", "quotaExceeded", 2L << 30, "agent: quotaExceeded: over");
        refusals.Refused("s/pvc-a", "pvc-a", "quotaExceeded", 2L << 30, "agent: quotaExceeded: kubelet retried"); // throttled
        refusals.Refused("s/pvc-a", "pvc-a", "poolSuspended", 2L << 30, "agent: poolSuspended: another cause");   // new cause
        refusals.Refused("s/pvc-b", "pvc-b", "quotaExceeded", 2L << 30, "agent: quotaExceeded: another volume");

        await Sent(3);
        Assert.All(_sink.Events, e => Assert.Equal(NodeEventReasons.ExpansionRefused, e.Reason));
        Assert.Equal(["pvc-a", "pvc-a", "pvc-b"], _sink.Events.Select(e => e.PersistentVolume));
        Assert.StartsWith("HyperVolume: growing this volume to 2147483648 bytes was refused", _sink.Events.First().Message, StringComparison.Ordinal);
    }

    private static readonly string[] PvcJson =
    [
        """{"kind":"PersistentVolume","metadata":{"name":"pvc-a","uid":"pv-uid"},"spec":{"claimRef":{"kind":"PersistentVolumeClaim","namespace":"team","name":"data","uid":"pvc-uid"}}}""",
        """{"kind":"PersistentVolume","metadata":{"name":"pvc-a","uid":"pv-uid"},"spec":{}}""",
    ];

    private (KubernetesApi Api, FakeKubernetesHandler Handler, TempFolder Folder) VolumeApi(Func<string, HttpResponseMessage> pv)
    {
        var folder = new TempFolder();
        var token = folder.File("token");
        File.WriteAllText(token, "test-token");
        var handler = new FakeKubernetesHandler
        {
            Answer = (request, _) => Task.FromResult(request.RequestUri!.AbsolutePath.StartsWith("/api/v1/persistentvolumes/", StringComparison.Ordinal)
                ? pv(request.RequestUri.AbsolutePath)
                : FakeKubernetesHandler.Json(System.Net.HttpStatusCode.Created, "{}")),
        };
        return (new KubernetesApi(new Uri("https://10.43.0.1:443/"), token, handler, _clock), handler, folder);
    }

    private static System.Text.Json.JsonElement PostedEvent(FakeKubernetesHandler handler) =>
        System.Text.Json.JsonDocument.Parse(handler.Requests.Single(r => r.Method == "POST").Body!).RootElement;

    [LinuxFact]
    public async Task KubernetesSink_VolumeEvent_GoesToTheBoundPvc_InItsNamespace()
    {
        var (api, handler, folder) = VolumeApi(_ => FakeKubernetesHandler.Json(System.Net.HttpStatusCode.OK, PvcJson[0]));
        using var _ = folder;
        using var __ = api;

        var result = await new KubernetesNodeEvents("node-1", api).SendAsync(new NodeEvent(NodeEventReasons.ExpansionRefused, "m", "pvc-a"), _clock.GetUtcNow(), CancellationToken.None);

        Assert.IsType<NodeEventSent>(result.Value);
        Assert.Contains(handler.Requests, r => r is { Method: "GET", Path: "/api/v1/persistentvolumes/pvc-a" });
        var post = handler.Requests.Single(r => r.Method == "POST");
        Assert.Equal("/api/v1/namespaces/team/events", post.Path);
        var involved = PostedEvent(handler).GetProperty("involvedObject");
        Assert.Equal(("PersistentVolumeClaim", "data", "pvc-uid"), (involved.GetProperty("kind").GetString(), involved.GetProperty("name").GetString(), involved.GetProperty("uid").GetString()));

        // kubectl describe pvc filters events on involvedObject.namespace too: without it the event never shows (found on k3s).
        Assert.Equal("team", involved.GetProperty("namespace").GetString());
        Assert.Equal("ExpansionRefused", PostedEvent(handler).GetProperty("reason").GetString());
        Assert.DoesNotContain(handler.Requests, r => r.Path.StartsWith("/api/v1/nodes/", StringComparison.Ordinal)); // no Node lookup for a volume event
    }

    [LinuxTheory]
    [InlineData(false)] // the PV has no claim
    [InlineData(true)]  // the PV can't be read (403, gone)
    public async Task KubernetesSink_VolumeEvent_FallsBackToThePv_InDefault(bool forbidden)
    {
        var (api, handler, folder) = VolumeApi(_ => forbidden
            ? FakeKubernetesHandler.Json(System.Net.HttpStatusCode.Forbidden, """{"kind":"Status","message":"forbidden"}""")
            : FakeKubernetesHandler.Json(System.Net.HttpStatusCode.OK, PvcJson[1]));
        using var _ = folder;
        using var __ = api;

        var result = await new KubernetesNodeEvents("node-1", api).SendAsync(new NodeEvent(NodeEventReasons.ExpansionRefused, "m", "pvc-a"), _clock.GetUtcNow(), CancellationToken.None);

        Assert.IsType<NodeEventSent>(result.Value);
        Assert.Equal("/api/v1/namespaces/default/events", handler.Requests.Single(r => r.Method == "POST").Path);
        var involved = PostedEvent(handler).GetProperty("involvedObject");
        Assert.Equal(("PersistentVolume", "pvc-a"), (involved.GetProperty("kind").GetString(), involved.GetProperty("name").GetString()));
        Assert.Equal(forbidden ? null : "pv-uid", involved.TryGetProperty("uid", out var uid) ? uid.GetString() : null);
    }

    [LinuxFact]
    public void Build_NodeEvent_IsUnchanged()
    {
        var built = KubernetesNodeEvents.Build("node-1", "node-uid", new NodeEvent("R", "m"), _clock.GetUtcNow());

        Assert.Equal(("node-1.hypervolume.", "default"), (built.Metadata.GenerateName, built.Metadata.Namespace));
        Assert.Equal(new KubernetesObjectReference("v1", "Node", "node-1", "node-uid"), built.InvolvedObject);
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
