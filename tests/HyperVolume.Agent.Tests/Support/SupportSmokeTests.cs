using HyperVolume.Agent.Auth;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>
/// The real collectors on the CI runner (amendment 14: windows-2025, elevated, no Hyper-V role, no service, no root, no
/// cluster): every collector ends <c>ok</c> or <c>skipped</c>, never <c>failed</c> or <c>timedOut</c>.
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
        Assert.All(written.Collectors, c => Assert.True(c.Status is CollectorStatus.Ok or CollectorStatus.Skipped, $"{c.Name}: {c.Status} {c.Error}"));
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
}
