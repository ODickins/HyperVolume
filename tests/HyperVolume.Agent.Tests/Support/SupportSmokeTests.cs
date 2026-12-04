using HyperVolume.Agent.Auth;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>
/// The real collectors on the CI runner (amendment 14: windows-2025, elevated, no Hyper-V role, no service, no root, no
/// cluster): no collector ends <c>failed</c>; the host collectors are <c>ok</c>. A collector that asks Hyper-V or the
/// failover cluster (roles the runner doesn't have) may also end <c>timedOut</c>: on a runner without them those WMI
/// namespaces sometimes fail fast (skipped) and sometimes hang past the collector's timeout, which says nothing about our
/// code (seen on the v0.1.0-rc.2 release run). Everything else must be <c>ok</c> or <c>skipped</c>.
/// </summary>
public sealed class SupportSmokeTests
{
    [WindowsElevatedFact]
    public async Task RealCollectors_OnThisHost_AreOkOrSkipped()
    {
        using var temp = new TempDirectory();
        var settings = temp.Combine("agent.json");
        File.WriteAllText(settings, $$"""{ "Logging": { "Directory": {{System.Text.Json.JsonSerializer.Serialize(temp.Combine("logs"))}} } }""");
        var names = new WindowsPoolKeyAclVerifier();
        var env = new SupportEnvironment(
            settings,
            Environment.MachineName,
            temp.Combine("data"),
            TimeProvider.System,
            new SupportSystem(new MiCimQuery(), new WindowsRegistryReader(), new WindowsEventLogSource(), new WindowsAclReader(names), new WindowsHostInfo()),
            new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance)),
            new PathAclVerifier(), // the temp folders aren't SYSTEM + Administrators only
            new PlainPoolFolderCreator(),
            new PlainFileCreator(),
            new Win32DiskSpaceProbe());

        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(env).RunAsync(new SupportOptions())).Value);
        Assert.All(written.Collectors, c => Assert.True(
            c.Status is CollectorStatus.Ok or CollectorStatus.Skipped || (c.Status is CollectorStatus.TimedOut && NeedsAbsentRole(c.Name)),
            $"{c.Name}: {c.Status} {c.Error}"));
        var status = written.Collectors.ToDictionary(c => c.Name, c => c.Status);
        foreach (var ok in new[] { "host.os", "host.hotfixes", "host.hardware", "host.storage", "host.network", "host.time", "host.dotnet", "eventlog.hypervolume", "eventlog.system" })
        {
            Assert.Equal(CollectorStatus.Ok, status[ok]);
        }

        foreach (var skipped in new[] { "hypervolume.config", "hypervolume.pools", "hypervolume.view", "hypervolume.keys" })
        {
            Assert.Equal(CollectorStatus.Skipped, status[skipped]);
        }
    }

    /// <summary>Collectors that query Hyper-V or the failover cluster, which the CI runner doesn't have.</summary>
    private static bool NeedsAbsentRole(string collector) =>
        collector.StartsWith("hyperv.", StringComparison.Ordinal) || collector == "cluster"
        || collector is "eventlog.hyperv-vmms" or "eventlog.hyperv-worker" or "eventlog.hyperv-storagevsp" or "eventlog.failoverclustering";
}
