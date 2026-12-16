using System.Diagnostics.Metrics;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
using HyperVolume.Protocol;
using Microsoft.Extensions.Hosting;

namespace HyperVolume.Csi.Staging;

/// <summary>
/// Node mode's <c>/readyz</c> (design §12): ready = the readiness loop's last handshake succeeded (inventory ready, a
/// storage ID), the startup self-check passed, the node's storage ID hasn't changed since the driver started, and
/// NodeGetInfo wouldn't refuse registration (<see cref="Rules.NodeInfoRules.MaxVolumesPerNode"/>: no free SCSI slots and
/// nothing attached). Probe (liveness) stays process-only.
/// </summary>
/// <remarks>
/// The registration check was added after a real host (2026-12-05): a Gen1 node VM with no SCSI controller had
/// NodeGetInfo refused and its registrar restarting, while <c>/readyz</c> still answered ok because the agent was fine.
/// </remarks>
public sealed class NodeReadiness(
    AgentHandshakeCache handshakes, SelfCheckState selfCheck, int maxVolumesHeadroom = Rules.NodeInfoRules.DefaultHeadroom, KubeletPathGuard? kubeletPaths = null)
    : IReadinessCheck
{
    public ReadinessReport Check()
    {
        var reasons = new List<string>();
        var readiness = handshakes.Readiness;
        if (!readiness.IsReady)
        {
            reasons.Add($"agent: {readiness.Reason}");
        }

        switch (selfCheck.Result?.Value)
        {
            case null:
                reasons.Add("self-check: not run yet");
                break;
            case SelfCheckFailed failed:
                reasons.AddRange(failed.Problems.Select(p => $"self-check: {p}"));
                break;
        }

        if (readiness.IsReady
            && handshakes.Current is { MaxManagedVolumes: { } max } current
            && Rules.NodeInfoRules.MaxVolumesPerNode(max, current.ManagedAttachedCount ?? 0, maxVolumesHeadroom).Value is Rules.RegistrationRefused refused)
        {
            reasons.Add($"node registration: NodeGetInfo refuses it: {refused.Status.Message}");
        }

        if (kubeletPaths?.Mismatch is { } mismatch)
        {
            reasons.Add($"kubelet directory: {mismatch}");
        }

        if (handshakes.StorageIdChange is { } change)
        {
            reasons.Add($"storage ID changed from {change.Original:D} to {change.Current:D} since the driver started (runbook: storage-ID change)");
        }

        return reasons.Count == 0 ? ReadinessReport.Ok : new ReadinessReport(false, reasons);
    }
}

/// <summary>
/// Node-mode state gauges on the <see cref="CsiMetrics.MeterName"/> meter, read at scrape time from the cached handshake,
/// the self-check and the connection pool: readiness, storage-ID change, handshake warnings (by code), SCSI slots, the
/// pool's quota and usage, agent connections. A hosted service only so that it exists from startup.
/// </summary>
public sealed class NodeStateMetrics : IHostedService, IDisposable
{
    private readonly Meter _meter;

    public NodeStateMetrics(AgentHandshakeCache handshakes, SelfCheckState selfCheck, NodeReadiness readiness, AgentConnectionPool pool, IMeterFactory meters)
    {
        _meter = meters.Create(CsiMetrics.MeterName);
        _meter.CreateObservableGauge("hypervolume.csi.ready", () => readiness.Check().Ready ? 1 : 0, description: "1 when /readyz answers ok");
        _meter.CreateObservableGauge("hypervolume.csi.agent.ready", () => handshakes.IsReady ? 1 : 0, description: "1 when the readiness loop's last handshake succeeded with an inventory and a storage ID");
        _meter.CreateObservableGauge("hypervolume.csi.self_check.passed", () => selfCheck.Passed ? 1 : 0, description: "1 when the startup self-check passed");
        _meter.CreateObservableGauge("hypervolume.csi.storage_id.changed", () => handshakes.StorageIdChange is null ? 0 : 1, description: "1 when the node's storage ID differs from the one at startup");
        _meter.CreateObservableGauge(
            "hypervolume.csi.handshake.warnings",
            () => Enum.GetValues<HandshakeWarningCode>().Select(code => new Measurement<int>(
                handshakes.Current?.Warnings.Count(w => w.Code == code) ?? 0, new KeyValuePair<string, object?>("code", Rules.ErrorMapping.WireName(code)))),
            description: "Warnings in the last handshake, by code (checkpointsEnabled, hasCheckpoints, configOutOfSync, storageIdMismatch)");
        _meter.CreateObservableGauge("hypervolume.csi.scsi.free_slots", () => Observe(handshakes.Current?.Handshake.ScsiFreeSlots), description: "Free SCSI locations on this VM (last handshake)");
        _meter.CreateObservableGauge("hypervolume.csi.volumes.attached", () => Observe(handshakes.Current?.ManagedAttachedCount), description: "HyperVolume disks attached to this VM (last handshake)");
        _meter.CreateObservableGauge("hypervolume.csi.volumes.max", () => Observe(handshakes.Current?.MaxManagedVolumes), description: "HyperVolume disks this VM can hold (last handshake)");
        _meter.CreateObservableGauge<double>(
            "hypervolume.csi.pool.quota", () => ObserveBytes(handshakes.Current?.Handshake.Pool?.QuotaGB), "By", "The pool's quota (absent when the pool has none)");
        _meter.CreateObservableGauge<double>(
            "hypervolume.csi.pool.used_virtual", () => ObserveBytes(handshakes.Current?.Handshake.Pool?.UsedVirtualGB), "By", "Sum of the pool's volumes' virtual sizes (last handshake)");
        _meter.CreateObservableGauge("hypervolume.csi.agent.connections", () => pool.Status.Idle + pool.Status.Busy, description: "Open connections to the agent");
        _meter.CreateObservableGauge("hypervolume.csi.agent.waiting", () => pool.Status.Waiting, description: "Agent requests waiting for a connection");
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        // The factory owns and disposes the meter.
    }

    private static IEnumerable<Measurement<long>> Observe(int? value) => value is { } v ? [new Measurement<long>(v)] : [];

    private static IEnumerable<Measurement<double>> ObserveBytes(double? gib) => gib is { } g ? [new Measurement<double>(g * 1024 * 1024 * 1024)] : [];

    private static IEnumerable<Measurement<double>> ObserveBytes(long? gib) => gib is { } g ? [new Measurement<double>(g * 1024d * 1024 * 1024)] : [];
}
