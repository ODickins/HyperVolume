extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>NodeGetVolumeStats and NodeGetVolumeHealth against the fake agent's guest view, the fake mounter and a fake statvfs.</summary>
public sealed class VolumeStatsProviderTests : IAsyncLifetime
{
    private StagingHarness _h = null!;
    private string _staging = null!;
    private readonly FakeHealthProbe _probe = new();
    private VolumeStatsProvider _stats = null!;

    public async Task InitializeAsync()
    {
        _h = StagingHarness.Start();
        _staging = _h.Staging();
        _stats = new VolumeStatsProvider(_h.Mounter, _probe, _h.Guest, _h.Cache, NullLogger<VolumeStatsProvider>.Instance);
        _id = _h.VolumeId("pvc-a");
        _h.AddVolume("pvc-a");
        Assert.Equal(CsiStatus.Ok, await _h.Stage(Id, _staging));
        await _h.RefreshHandshake();
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private string _id = null!;

    private string Id => _id;

    private async Task<IReadOnlyList<VolumeHealthEntry>> Health(string publish = "", string staging = "") =>
        Assert.IsType<VolumeHealthReport>((await _stats.GetHealthAsync(Id, publish, staging, CancellationToken.None)).Value).Entries;

    [LinuxFact]
    public async Task Stats_AreStatvfsBytesAndInodes()
    {
        var usage = Assert.IsType<FilesystemUsage>((await _stats.GetStatsAsync(Id, _staging, CancellationToken.None)).Value);

        Assert.Equal(_probe.Usage, usage);
        Assert.Equal(_staging, Assert.Single(_probe.Stats));
    }

    [LinuxFact]
    public async Task Stats_Validation_InvalidArgumentFirst_ThenNotFound()
    {
        async Task<StatusCode> Code(string id, string path) => Assert.IsType<CsiStatus>((await _stats.GetStatsAsync(id, path, CancellationToken.None)).Value).Code;

        Assert.Equal(StatusCode.InvalidArgument, await Code("", "some/path"));
        Assert.Equal(StatusCode.InvalidArgument, await Code(Id, ""));
        Assert.Equal(StatusCode.NotFound, await Code("bogus", "some/path"));
        Assert.Equal(StatusCode.NotFound, await Code(Id, "some/path"));
        Assert.Equal(StatusCode.NotFound, await Code(Id, _h.Folder.File("missing")));
        Assert.Equal(StatusCode.NotFound, await Code(Id, _h.Staging("not-mounted")));
        Assert.Empty(_probe.Stats);
    }

    [LinuxFact]
    public async Task Stats_ShutDownFilesystem_IsInternal_OtherwiseUnavailableWithoutTheTable()
    {
        _probe.Failure = new FilesystemStatFailed(5, "Input/output error");
        var status = Assert.IsType<CsiStatus>((await _stats.GetStatsAsync(Id, _staging, CancellationToken.None)).Value);
        Assert.Equal(StatusCode.Internal, status.Code);
        Assert.Contains("I/O errors", status.Message, StringComparison.Ordinal);

        _h.Mounter.TableUnavailable = true;
        Assert.Equal(StatusCode.Unavailable, Assert.IsType<CsiStatus>((await _stats.GetStatsAsync(Id, _staging, CancellationToken.None)).Value).Code);
    }

    [LinuxFact]
    public async Task Health_Healthy_FromThePath_OrFromTheCachedPlacement()
    {
        Assert.Empty(await Health(staging: _staging));
        Assert.Empty(await Health());
        Assert.Equal(0, _h.Requests(HyperVolume.Protocol.GetVolumeRequest.TypeName));
    }

    [LinuxFact]
    public async Task Health_DeviceGone_IsInaccessible()
    {
        _probe.Missing.Add(_h.Guest.NumberOf("pvc-a"));

        var entry = Assert.Single(await Health(staging: _staging));

        Assert.Equal((VolumeHealthStatus.Inaccessible, "DeviceMissing"), (entry.Status, entry.Reason));
    }

    [LinuxFact]
    public async Task Health_ReadOnlyEverywhere_IsDegraded_AReadOnlyPublishAloneIsNot()
    {
        var target = _h.Staging("target");
        _h.Mounter.Add(target, _h.Guest.NumberOf("pvc-a"), options: "ro,relatime");
        Assert.Empty(await Health(publish: target));

        await _h.Mounter.UnmountAsync(_staging, CancellationToken.None);
        _h.Mounter.Add(_staging, _h.Guest.NumberOf("pvc-a"), options: "ro,relatime"); // the kernel remounted it ro
        Assert.Equal("FilesystemReadOnly", Assert.Single(await Health(publish: target)).Reason);
    }

    [LinuxFact]
    public async Task Health_IoError_IsInaccessible()
    {
        _probe.Failure = new FilesystemStatFailed(5, "Input/output error");

        Assert.Equal("FilesystemIoError", Assert.Single(await Health(staging: _staging)).Reason);
    }

    [LinuxFact]
    public async Task Health_CheckpointChain_FromTheCachedHandshake()
    {
        _h.Model.Volume(AgentHarness.PoolName, "pvc-a")!.InCheckpointChain = true;
        await _h.RefreshHandshake();

        Assert.Contains(await Health(staging: _staging), e => e.Reason == "InCheckpointChain");
    }

    [LinuxFact]
    public async Task Health_StorageIdChanged_IsDegraded()
    {
        _h.Model.StorageId = Guid.NewGuid();
        await _h.RefreshHandshake();

        Assert.Contains(await Health(staging: _staging), e => e.Reason == "StorageIdChanged");
    }

    [LinuxFact]
    public async Task Health_NotHere_NothingKnown_NoEntries_MalformedIsNotFound()
    {
        Assert.Empty(Assert.IsType<VolumeHealthReport>((await _stats.GetHealthAsync(_h.VolumeId("pvc-elsewhere"), "", "", CancellationToken.None)).Value).Entries);
        Assert.Equal(StatusCode.NotFound, Assert.IsType<CsiStatus>((await _stats.GetHealthAsync("bogus", "", "", CancellationToken.None)).Value).Code);
        Assert.Equal(StatusCode.InvalidArgument, Assert.IsType<CsiStatus>((await _stats.GetHealthAsync("", "", "", CancellationToken.None)).Value).Code);
    }
}

/// <summary>A fixed <c>statvfs</c> answer (or failure) and a set of devices the kernel no longer has.</summary>
public sealed class FakeHealthProbe : IVolumeHealthProbe
{
    public FilesystemUsage Usage { get; } = new(10L << 30, 8L << 30, 2L << 30, 1000, 900, 100, false);

    public FilesystemStatFailed? Failure { get; set; }

    public HashSet<DeviceNumber> Missing { get; } = [];

    public List<string> Stats { get; } = [];

    public FilesystemStatResult Stat(string path)
    {
        Stats.Add(path);
        return Failure is { } failure ? failure : Usage;
    }

    public bool DeviceExists(DeviceNumber device) => !Missing.Contains(device);
}
