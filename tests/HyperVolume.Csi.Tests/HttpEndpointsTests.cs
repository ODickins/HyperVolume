extern alias driver;

using System.Diagnostics.Metrics;
using System.Net;
using Csi.V1;
using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace HyperVolume.Csi.Tests;

/// <summary><c>/readyz</c> and <c>/metrics</c> (design §12, M2) on the driver's HTTP port.</summary>
public sealed class HttpEndpointsTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };

    public void Dispose()
    {
        _http.Dispose();
        _folder.Dispose();
    }

    [LinuxFact]
    public async Task ResizerMode_IsReady_AndCountsCsiCalls_OnlyOnItsPort()
    {
        var port = RunningDriver.FreeTcpPort();
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer", "--http-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await new Identity.IdentityClient(driver.Channel).GetPluginInfoAsync(new GetPluginInfoRequest());
        await new Node.NodeClient(driver.Channel).NodeGetCapabilitiesAsync(new NodeGetCapabilitiesRequest());

        var ready = await _http.GetAsync($"http://127.0.0.1:{port}/readyz");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("ok\n", await ready.Content.ReadAsStringAsync());

        var metrics = await _http.GetAsync($"http://127.0.0.1:{port}/metrics");
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", metrics.Content.Headers.ContentType!.ToString());
        var text = await metrics.Content.ReadAsStringAsync();
        Assert.Contains("# TYPE hypervolume_csi_rpc_duration_seconds histogram", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_rpc_duration_seconds_count{code=\"OK\",method=\"GetPluginInfo\"} 1", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_rpc_duration_seconds_count{code=\"OK\",method=\"NodeGetCapabilities\"} 1", text, StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"http://127.0.0.1:{port}/")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await _http.PostAsync($"http://127.0.0.1:{port}/readyz", null)).StatusCode);
    }

    [LinuxFact]
    public async Task NodeMode_ReadyzFails_WithEveryReason_WhileTheAgentIsUnreachable_AndTheSelfCheckFails()
    {
        var port = RunningDriver.FreeTcpPort();
        await using var driver = await RunningDriver.StartAsync(
            _folder, "node", services => services.AddSingleton<IAgentTransport>(new UnixSocketAgentTransport(_folder.File("nothing.sock"))),
            "--http-port", port.ToString(System.Globalization.CultureInfo.InvariantCulture), "--kubelet-dir", _folder.Path,
            "--plugin-dir", Directory.CreateDirectory(_folder.File("plugin")).FullName);

        var ready = await _http.GetAsync($"http://127.0.0.1:{port}/readyz");
        var body = await ready.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Contains("agent: ", body, StringComparison.Ordinal);
        Assert.Contains("self-check: ", body, StringComparison.Ordinal);
        var metrics = await _http.GetStringAsync($"http://127.0.0.1:{port}/metrics");
        Assert.Contains("hypervolume_csi_ready 0", metrics, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_self_check_passed 0", metrics, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_agent_request_duration_seconds_count{request=\"handshake\",result=\"unreachable\"}", metrics, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void NodeReadiness_IsAgentReady_AndSelfCheckPassed_AndNoStorageIdChange()
    {
        var cache = new AgentHandshakeCache();
        var selfCheck = new SelfCheckState();
        var readiness = new NodeReadiness(cache, selfCheck);
        Assert.Equal(2, readiness.Check().Reasons.Count); // no handshake yet, self-check not run

        var storage = Guid.NewGuid();
        cache.Record(Handshake(storage), DateTimeOffset.UtcNow);
        selfCheck.Result = new SelfCheckPassed();
        Assert.True(readiness.Check().Ready);

        selfCheck.Result = new SelfCheckFailed(["no pods/ under /var/lib/kubelet", "/dev isn't the host's"]);
        Assert.Equal(["self-check: no pods/ under /var/lib/kubelet", "self-check: /dev isn't the host's"], readiness.Check().Reasons);

        selfCheck.Result = new SelfCheckPassed();
        var other = Guid.NewGuid();
        cache.Record(Handshake(other), DateTimeOffset.UtcNow);
        var reason = Assert.Single(readiness.Check().Reasons);
        Assert.Contains($"storage ID changed from {storage:D} to {other:D}", reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void NodeReadiness_FailsWhenNodeGetInfoWouldRefuseRegistration_NoScsiSlotsAndNothingAttached()
    {
        var cache = new AgentHandshakeCache();
        var selfCheck = new SelfCheckState { Result = new SelfCheckPassed() };
        var readiness = new NodeReadiness(cache, selfCheck, maxVolumesHeadroom: 1);
        var storage = Guid.NewGuid();

        // A Gen1 VM with no SCSI controller: 0 usable slots, nothing attached (seen on a real host, 2026-12-05).
        cache.Record(Handshake(storage) with { MaxManagedVolumes = 0, ManagedAttachedCount = 0 }, DateTimeOffset.UtcNow);
        var reason = Assert.Single(readiness.Check().Reasons);
        Assert.Equal("node registration: NodeGetInfo refuses it: no free SCSI slots on this VM (0 usable, headroom 1); add a SCSI controller", reason);

        // Disks attached: NodeGetInfo reports 1 so they can be unstaged, so the node is ready (the Node event says why).
        cache.Record(Handshake(storage) with { MaxManagedVolumes = 1, ManagedAttachedCount = 1 }, DateTimeOffset.UtcNow);
        Assert.True(readiness.Check().Ready);

        // A controller added back: ready again.
        cache.Record(Handshake(storage) with { MaxManagedVolumes = 64, ManagedAttachedCount = 0 }, DateTimeOffset.UtcNow);
        Assert.True(readiness.Check().Ready);
    }

    [LinuxFact]
    public void StorageIdChange_IsARealChangeOnly_AndClearsWhenTheOriginalReturns()
    {
        var cache = new AgentHandshakeCache();
        var original = Guid.NewGuid();
        var other = Guid.NewGuid();

        cache.Record(Handshake(null), DateTimeOffset.UtcNow);
        Assert.Null(cache.OriginalStorageId);
        cache.Record(Handshake(original), DateTimeOffset.UtcNow);
        Assert.Equal(original, cache.OriginalStorageId);
        Assert.Null(cache.StorageIdChange);

        cache.Record(Handshake(null), DateTimeOffset.UtcNow); // root unavailable: not ready, not a change
        Assert.Null(cache.StorageIdChange);
        Assert.False(cache.IsReady);

        var seen = DateTimeOffset.UtcNow;
        cache.Record(Handshake(other), seen);
        Assert.Equal(new StorageIdChange(original, other, seen), cache.StorageIdChange);
        cache.Record(Handshake(other), seen.AddMinutes(1));
        Assert.Equal(seen, cache.StorageIdChange!.SeenAtUtc);
        Assert.True(cache.IsReady); // the agent itself is fine; /readyz fails through NodeReadiness

        cache.Record(Handshake(original), DateTimeOffset.UtcNow);
        Assert.Null(cache.StorageIdChange);
    }

    [LinuxFact]
    public void Exporter_RendersCountersGaugesAndHistograms_WithSortedEscapedLabels()
    {
        using var exporter = new PrometheusExporter();
        using var meter = new Meter(CsiMetrics.MeterName);
        var counter = meter.CreateCounter<long>("hypervolume.csi.test.things", description: "Things");
        var histogram = meter.CreateHistogram<double>("hypervolume.csi.test.wait", "s", "Waits");
        var value = 3;
        meter.CreateObservableGauge("hypervolume.csi.test.level", () => value, description: "Level");
        using var foreign = new Meter("Something.Else");
        foreign.CreateCounter<long>("not.ours").Add(1);

        counter.Add(2, new KeyValuePair<string, object?>("b", "x\"y"), new KeyValuePair<string, object?>("a", "1"));
        counter.Add(3, new KeyValuePair<string, object?>("a", "1"), new KeyValuePair<string, object?>("b", "x\"y"));
        histogram.Record(0.02);
        histogram.Record(7);
        var text = exporter.Render();
        value = 4;
        var again = exporter.Render();

        Assert.Contains("# TYPE hypervolume_csi_test_things_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_things_total{a=\"1\",b=\"x\\\"y\"} 5\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE hypervolume_csi_test_level gauge\nhypervolume_csi_test_level 3\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_level 4\n", again, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_bucket{le=\"0.01\"} 0\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_bucket{le=\"0.025\"} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_bucket{le=\"10\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_bucket{le=\"+Inf\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_count 2\n", text, StringComparison.Ordinal);
        Assert.Contains("hypervolume_csi_test_wait_seconds_sum 7.02\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("not_ours", text, StringComparison.Ordinal);
    }

    private static HandshakeResponse Handshake(Guid? storageId) => new()
    {
        AgentVersion = "test",
        HostName = "h",
        CallerVmId = Guid.NewGuid(),
        InventoryReady = true,
        AttachedDisks = [],
        MaxManagedVolumes = 60,
        ManagedAttachedCount = 0,
        StorageId = storageId,
    };
}
