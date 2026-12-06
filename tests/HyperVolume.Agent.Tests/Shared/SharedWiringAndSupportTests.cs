using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Plan 07's DI wiring and the support snapshot's <c>_shared</c> collector.</summary>
public sealed class SharedWiringAndSupportTests : IDisposable
{
    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    [Fact]
    public void TheSharedServices_Resolve_AndTheListingHostIsLazy()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AgentHost.AddAgentServices(services, new SettingsLoaded("agent.json", FileExists: true, AgentSettings.Defaults()));
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<SharedVolumeRequestHandler>());
        Assert.IsType<GuardedSharedDiskHost>(provider.GetRequiredService<ISharedDiskHost>());
        Assert.False(provider.GetRequiredService<SharedHyperVListing>().Created);
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SharedVolumeReconciler));
        Assert.NotNull(provider.GetRequiredService<RequestDispatcher>());
    }

    [Fact]
    public async Task AnAgentBuiltWithoutTheSharedServices_AnswersInternalError_AndTouchesNothing()
    {
        var handler = new SharedVolumeRequestHandler();
        var reply = await handler.CreateAsync(new Protocol.CreateSharedVolumeRequest { Name = "pvc-a", SizeBytes = 1, Slots = 1 }, new CallerContext(Guid.NewGuid(), "_default"), default);
        Assert.Equal(Protocol.ErrorCode.InternalError, Assert.IsType<Protocol.ErrorResponse>(reply.Value).Code);
    }

    [Fact]
    public async Task WithoutShared_TheManifestIsUnchanged()
    {
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment()).RunAsync(new SupportOptions())).Value);
        Assert.Equal(SupportSnapshot.DefaultCollectors().Select(c => c.Name), written.Collectors.Select(c => c.Name));
        Assert.Empty(SharedVolumesCollector.IfPresent(_f.Root));
    }

    [Fact]
    public async Task WithShared_TheCollectorAddsMetadataOnly_NeverDiskData()
    {
        var folder = SharedVolumeFiles.VolumeFolder(_f.Root, new SharedVolumeKey("_default", "pvc-a"));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, SharedVolumeFiles.DiskFileName), "DISK-DATA-MUST-NOT-APPEAR");
        File.WriteAllText(Path.Combine(folder, "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"), "MEMBER-DATA-MUST-NOT-APPEAR");
        File.WriteAllText(Path.Combine(folder, SharedVolumeFiles.RecordFileName), """{ "schemaVersion": 1, "pool": "_default", "name": "pvc-a", "kind": "ocfs2", "sizeBytes": 1 }""");
        File.WriteAllText(Path.Combine(folder, SharedVolumeFiles.HolderLeaseFileName(Guid.NewGuid())), """{ "pool": "_default", "volumeId": "pvc-a" }""");

        Assert.Single(SharedVolumesCollector.IfPresent(_f.Root));
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment()).RunAsync(new SupportOptions())).Value);
        Assert.Equal([.. SupportSnapshot.DefaultCollectors().Select(c => c.Name), "hypervolume.shared"], written.Collectors.Select(c => c.Name));
        Assert.Equal(CollectorStatus.Ok, written.Collectors.Single(c => c.Name == "hypervolume.shared").Status);

        var summary = File.ReadAllText(Path.Combine(written.Folder, "hypervolume", "shared.json"));
        Assert.Contains("disk.vhds", summary, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(written.Folder, "hypervolume", "shared", "_default", "pvc-a", SharedVolumeFiles.RecordFileName)));
        var everything = string.Join("\n", Directory.EnumerateFiles(written.Folder, "*", SearchOption.AllDirectories).Where(p => !p.EndsWith(".zip", StringComparison.Ordinal)).Select(File.ReadAllText));
        Assert.DoesNotContain("DISK-DATA-MUST-NOT-APPEAR", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("MEMBER-DATA-MUST-NOT-APPEAR", everything, StringComparison.Ordinal);
    }
}
