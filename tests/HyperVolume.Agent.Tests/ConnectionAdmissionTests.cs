using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Sockets;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>R2-001: one VM (any pod on it, keyless included) must not be able to take every connection slot on the host.</summary>
public sealed class ConnectionAdmissionTests
{
    private readonly ManualTimeProvider _clock = ManualTimeProvider.AtDefaultStart();
    private readonly ListLogger<ConnectionAdmission> _log = new();

    private ConnectionAdmission Admission(int perVm = AgentOptions.DefaultMaxConnectionsPerVm) =>
        new(new AgentOptions { MaxConnectionsPerVm = perVm }, _clock, _log);

    [Fact]
    public void OneVmHoldingEverySlotItCan_LeavesRoomForAnotherVm()
    {
        var admission = Admission();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var results = Enumerable.Range(0, ConnectionAdmission.MaxConcurrentConnections).Select(_ => admission.TryAdmit(a).Value).ToList();

        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, results.Count(r => r is ConnectionAdmitted));
        Assert.Equal(AgentOptions.DefaultMaxConnectionsPerVm, admission.OpenFor(a));
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(b).Value);

        admission.Release(a);
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(a).Value);
        Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
    }

    [Fact]
    public void HostWideLimit_StillApplies()
    {
        var admission = Admission(perVm: ConnectionAdmission.MaxConcurrentConnections);
        for (var i = 0; i < ConnectionAdmission.MaxConcurrentConnections; i++)
        {
            Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(Guid.NewGuid()).Value);
        }

        var late = Guid.NewGuid();
        Assert.Contains("on this host", Assert.IsType<ConnectionRefused>(admission.TryAdmit(late).Value).Reason, StringComparison.Ordinal);
        Assert.Equal(0, admission.OpenFor(late));
    }

    [Fact]
    public void ReleasingAVmThatHoldsNothing_FreesNoSlot()
    {
        var admission = Admission(perVm: 1);
        var a = Guid.NewGuid();
        Assert.IsType<ConnectionAdmitted>(admission.TryAdmit(a).Value);

        admission.Release(Guid.NewGuid());

        Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
    }

    [Fact]
    public void Refusals_AreLoggedAtMostOnceAMinutePerVm_WithASuppressedCount()
    {
        var admission = Admission(perVm: 1);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        admission.TryAdmit(a);
        admission.TryAdmit(b);

        for (var i = 0; i < 100; i++)
        {
            Assert.IsType<ConnectionRefused>(admission.TryAdmit(a).Value);
        }

        admission.TryAdmit(b);
        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Warning));

        _clock.Advance(TimeSpan.FromMinutes(1));
        admission.TryAdmit(a);

        var warnings = _log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Contains(a.ToString(), warnings[2].Message, StringComparison.Ordinal);
        Assert.Contains("99 similar", warnings[2].Message, StringComparison.Ordinal);
    }
}

public sealed class VmLogThrottleTests
{
    [Fact]
    public void QuietVms_ArePruned_EvenIfTheySuppressedSomething()
    {
        // R2-010: an entry with a suppressed count was kept until that VM logged again.
        var clock = ManualTimeProvider.AtDefaultStart();
        var throttle = new VmLogThrottle(clock);
        var vms = Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()).ToList();
        foreach (var vm in vms)
        {
            Assert.True(throttle.ShouldLog(vm, out _));
            Assert.False(throttle.ShouldLog(vm, out _)); // suppressed: 1
        }

        clock.Advance(VmLogThrottle.Interval);
        Assert.True(throttle.ShouldLog(Guid.NewGuid(), out _));

        Assert.Equal(1, throttle.TrackedVms);
    }

    [Fact]
    public void ARecentlyLoggedVm_KeepsItsSuppressedCount()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var throttle = new VmLogThrottle(clock);
        var vm = Guid.NewGuid();
        throttle.ShouldLog(vm, out _);
        throttle.ShouldLog(vm, out _);
        throttle.ShouldLog(vm, out _);
        foreach (var other in Enumerable.Range(0, 100).Select(_ => Guid.NewGuid()))
        {
            throttle.ShouldLog(other, out _);
        }

        clock.Advance(VmLogThrottle.Interval);
        Assert.True(throttle.ShouldLog(vm, out var suppressed));

        Assert.Equal(2, suppressed);
    }
}
