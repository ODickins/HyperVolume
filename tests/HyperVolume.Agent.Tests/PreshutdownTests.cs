using System.Reflection;
using System.ServiceProcess;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// Plan 06 amendment 4 (a): the service accepts PRESHUTDOWN. ServiceBase has no API for it, so the agent extends its
/// accepted controls by reflection; this guards against a runtime that renames the field (the pinning itself is tested
/// in <see cref="HoldAndPinReconcilerTests"/>; the SCM side only on a Windows host).
/// </summary>
public sealed class PreshutdownTests
{
    [Logs.WindowsOnlyFact] // elsewhere System.ServiceProcess is a not-supported stub without the field
    public void ServiceBase_StillHasTheAcceptedControlsField()
    {
        var field = typeof(ServiceBase).GetField("_acceptedCommands", BindingFlags.Instance | BindingFlags.NonPublic);

        Assert.NotNull(field);
        Assert.Equal(typeof(int), field.FieldType);
    }

    [Logs.WindowsOnlyFact]
    public void TryAcceptPreshutdown_AddsTheAcceptFlag_KeepingTheOthers()
    {
        using var service = new ServiceBase { CanStop = true, CanShutdown = true };
        var field = typeof(ServiceBase).GetField("_acceptedCommands", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var before = (int)field.GetValue(service)!;

        Assert.True(AgentServiceLifetime.TryAcceptPreshutdown(service));

        var after = (int)field.GetValue(service)!;
        Assert.Equal(before | AgentServiceLifetime.ServiceAcceptPreshutdown, after);
        Assert.NotEqual(0, before);
    }
}
