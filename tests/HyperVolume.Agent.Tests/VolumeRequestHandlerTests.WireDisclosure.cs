using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The disclosure rule swept through every request type: success, and each failure whose host-side text names a path
/// (a WMI error quoting the file, a stat or lease failure quoting it, an unavailable root, a checkpoint chain). Every
/// reply goes through <see cref="WireDisclosure.Check(AgentResponse, string)"/> (the request helpers call it); the
/// assertions here also pin the codes, so a scenario can't silently turn into a different reply.
/// </summary>
public sealed partial class VolumeRequestHandlerTests
{
    /// <summary>What Hyper-V and the file system say on the host: paths under the real root and a typical CSV path.</summary>
    private string HostText(string name) =>
        $@"Failed for '{DiskPath(name)}' (C:\ClusterStorage\Volume1\hypervolume\_default\{name}.vhdx): The process cannot access the file";

    private ErrorResponse Refused(AgentResponse reply, ErrorCode code)
    {
        var error = Assert.IsType<ErrorResponse>(reply.Value);
        Assert.Equal(code, error.Code);
        return error;
    }

    [Fact]
    public void Guard_CatchesEveryForbiddenPattern()
    {
        // A positive control: the guard used by every request helper does fail on each kind of leak.
        var leaks = new[]
        {
            DiskPath("pvc-a"),
            @"D:\vhd\pvc-a.vhdx",
            @"\\?\Volume{0}\ClusterStorage\x",
            "/ClusterStorage/Volume1/pvc-a.vhdx",
        };
        foreach (var leak in leaks)
        {
            var reply = new AgentResponse(new ErrorResponse { Code = ErrorCode.HyperVError, Message = leak });
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WireDisclosure.Check(reply, _root.Path));
        }

        var fqdn = new HostIdentity().HostFqdn;
        if (fqdn.Contains('.', StringComparison.Ordinal))
        {
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => WireDisclosure.Check(
                new AgentResponse(new ErrorResponse { Code = ErrorCode.NotReady, Message = fqdn }), _root.Path));
        }
    }

    [Fact]
    public async Task Disclosure_Successes_CarryNoPaths()
    {
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", GiB)).Value);
        Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value);
        Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a")).Value); // already attached
        await Inventory();
        Assert.Equal("pvc-a.vhdx", (await Info("pvc-a")).AttachedFile);
        Assert.IsType<CapacityResponse>(await Capacity());
        Assert.Single((await ListPage()).Volumes);
        Assert.IsType<VolumeResponse>((await Resize("pvc-a", 2 * GiB)).Value);
        Assert.IsType<VolumeDetachedResponse>((await Detach("pvc-a")).Value);
        Assert.IsType<VolumeDeletedResponse>((await Delete("pvc-a")).Value);
    }

    [Fact]
    public async Task Disclosure_Handshake_WithDisksAndSyncWarnings_CarriesNoPaths()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        await Inventory();
        var sync = new FakeHostSync
        {
            Current = new HostSyncFindings([new HostConfigHash("HV02", "beef")], [new HostStorageId("HV03", Guid.NewGuid())]),
        };
        var handler = new HandshakeHandler(_rootState, _inventory, _poolFolders, new HostIdentity(), TestCluster.Configured, sync);

        var handshake = Assert.IsType<HandshakeResponse>(WireDisclosure.Check(handler.Handle(new HandshakeRequest(), As(_vm)), _root.Path).Value);

        Assert.Equal("pvc-a.vhdx", Assert.Single(handshake.AttachedDisks).AttachedFile);
        Assert.Equal(2, handshake.Warnings.Count);
        Assert.DoesNotContain(handshake.Warnings, w => w.Message.Contains("HV02", StringComparison.Ordinal) || w.Message.Contains("beef", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Disclosure_HyperVErrors_QuotingPaths_AreGenericOnTheWire_AndLoggedInFull()
    {
        var log = new ListLogger<VolumeRequestHandler>();
        var handler = NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), log: log);
        await Inventory();

        _hyperV.CreateError = HostText("pvc-a");
        var create = Refused(await WireDisclosure.Check(handler.CreateAsync(new CreateVolumeRequest { Name = "pvc-a", SizeBytes = GiB }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.HyperVError);
        Assert.Contains("pvc-a", create.Message, StringComparison.Ordinal);
        _hyperV.CreateError = null;

        await Create("pvc-a", GiB);
        _hyperV.AttachError = HostText("pvc-a");
        Refused(await WireDisclosure.Check(handler.AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.HyperVError);
        _hyperV.AttachError = null;

        await Attach("pvc-a");
        _hyperV.RemoveError = HostText("pvc-a");
        Refused(await WireDisclosure.Check(handler.DetachAsync(new DetachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.HyperVError);
        _hyperV.RemoveError = null;

        _hyperV.ResizeError = HostText("pvc-a");
        Refused(await WireDisclosure.Check(handler.ResizeAsync(new ResizeVolumeRequest { Name = "pvc-a", SizeBytes = 2 * GiB }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.HyperVError);
        _hyperV.ResizeError = null;

        _hyperV.QueryError = HostText("pvc-a");
        Refused(await Attach("pvc-a"), ErrorCode.HyperVError);
        Refused(await GetVolume("pvc-a"), ErrorCode.HyperVError);
        _hyperV.QueryError = null;

        // The agent log keeps the full text.
        Assert.True(log.Entries.Count(e => e.Message.Contains(DiskPath("pvc-a"), StringComparison.OrdinalIgnoreCase)) >= 4);
    }

    [Fact]
    public void HyperVFailure_GivesTheWmiCode_NeverTheText()
    {
        var error = VolumeRequestHandler.HyperVFailure("Hyper-V could not create volume _default/pvc-a",
            new HyperVError(@"Creating C:\ClusterStorage\Volume1\hypervolume\_default\pvc-a.vhdx: job ended in state 10, error 32768: failed", "job error 32768"));

        WireDisclosure.Check(new AgentResponse(error), _root.Path);
        Assert.Equal(ErrorCode.HyperVError, error.Code);
        Assert.Contains("_default/pvc-a", error.Message, StringComparison.Ordinal);
        Assert.Contains("job error 32768", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Disclosure_StatThatCantTell_QuotingAPath_IsGeneric()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        var reason = HostText("pvc-a");
        var handler = NewHandler(_volumeLocks, new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), _ => new VolumeFileStatFailed(reason));
        var pools = PoolHandlerWithStat(_ => new VolumeFileStatFailed(reason));

        Refused(await WireDisclosure.Check(handler.AttachAsync(new AttachVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.NotReady);
        Refused(await WireDisclosure.Check(handler.DeleteAsync(new DeleteVolumeRequest { Name = "pvc-a" }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.NotReady);
        Refused(await WireDisclosure.Check(handler.CreateAsync(new CreateVolumeRequest { Name = "pvc-a", SizeBytes = GiB }, As(_vm), CancellationToken.None), _root.Path), ErrorCode.NotReady);
        Refused(await GetVolume("pvc-a", handler: pools), ErrorCode.NotReady);
    }

    [Fact]
    public async Task Disclosure_RootUnavailable_IsGeneric_ForEveryRequest()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        _rootState.Available = false;

        foreach (var reply in new[]
                 {
                     await Create("pvc-b", GiB), await Attach("pvc-a"), await Detach("pvc-a"), await Resize("pvc-a", 2 * GiB),
                     await Delete("pvc-a"), await GetVolume("pvc-a"), await List(),
                     await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(_vm), CancellationToken.None), _root.Path),
                 })
        {
            Assert.Equal(VhdRootUnavailable.WireMessage, Refused(reply, ErrorCode.VhdRootUnavailable).Message);
        }
    }

    [Fact]
    public async Task Disclosure_QuotaSpaceAndInUse_NameTheVolume_NotItsPath()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Inventory();

        Refused(await Create("pvc-q", 2 * GiB, small), ErrorCode.QuotaExceeded);

        await Create("pvc-a", GiB);
        await Attach("pvc-a", other);
        Assert.Contains("node-2", Refused(await Attach("pvc-a"), ErrorCode.VolumeInUse).Message, StringComparison.Ordinal);
        Refused(await Delete("pvc-a"), ErrorCode.VolumeInUse);
        Refused(await Resize("pvc-a", 2 * GiB), ErrorCode.VolumeInUse);
        Refused(await GetVolume("pvc-missing"), ErrorCode.NotFound);
        Refused(await Attach("pvc-missing"), ErrorCode.NotFound);

        _disk.FreeBytes = _disk.TotalBytes / 20; // under the 10% reserve
        Refused(await Create("pvc-s", GiB), ErrorCode.InsufficientSpace);
        _disk.Error = HostText("pvc-s");
        Refused(await Create("pvc-s", GiB), ErrorCode.NotReady);
        Refused(await WireDisclosure.Check(_poolHandler.CapacityAsync(new CapacityRequest(), As(_vm), CancellationToken.None), _root.Path), ErrorCode.NotReady);
    }

    [Fact]
    public async Task Disclosure_CheckpointChain_NamesFilesOnly()
    {
        await Inventory();
        await Create("pvc-a", GiB);
        await Attach("pvc-a");
        var avhdx = _root.Combine(DefaultPool, $"pvc-a_{Guid.NewGuid().ToString().ToUpperInvariant()}.avhdx");
        File.WriteAllBytes(avhdx, new byte[1]);
        _hyperV.Parents[avhdx] = DiskPath("pvc-a");
        _hyperV.SetDisks(_vm.Id, FakeHyperVHost.Disk(avhdx, controller: 0, location: 1));
        var other = _hyperV.AddVm("node-2", VmState.Running);
        await Inventory();

        var chained = Refused(await Attach("pvc-a", other), ErrorCode.InCheckpointChain);
        Assert.Contains(Path.GetFileName(avhdx), chained.Message, StringComparison.OrdinalIgnoreCase);
        Refused(await Detach("pvc-a"), ErrorCode.InCheckpointChain);
        Refused(await Resize("pvc-a", 2 * GiB), ErrorCode.InCheckpointChain);
        Refused(await Delete("pvc-a", other), ErrorCode.InCheckpointChain);
        Assert.Equal(Path.GetFileName(avhdx), (await Info("pvc-a")).AttachedFile);
    }
}
