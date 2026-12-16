extern alias driver;

using driver::HyperVolume.Csi.Provisioning;
using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Protocol;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Provisioning;

/// <summary>GetCapacity (capacity tracking) through <see cref="VolumeProvisioner"/> against the fake agent.</summary>
public sealed class GetCapacityTests : IAsyncLifetime
{
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024L * MiB;

    private ProvisioningHarness _h = null!;

    public async Task InitializeAsync() => _h = await ProvisioningHarness.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private Task<GetCapacityResult> Ask(V1.Topology? topology = null) =>
        _h.Provisioner.GetCapacityAsync(new CapacityQuery(topology, []), CancellationToken.None);

    private V1.Topology Segment(string storage)
    {
        var topology = new V1.Topology();
        topology.Segments[CreateVolumeRules.TopologyKey] = storage;
        return topology;
    }

    [LinuxFact]
    public async Task NoQuota_TheCsvSpaceBeyondTheReserve_AnySizeSchedules()
    {
        _h.Model.CsvFreeBytes = 300 * GiB;
        _h.Model.ReserveBytes = 20 * GiB;

        var answer = Assert.IsType<CapacityAnswer>((await Ask(Segment(_h.StorageId))).Value);

        Assert.Equal(new CapacityAnswer(280 * GiB, Sizes.AgentMaximumBytes), answer);
        Assert.Equal(1, _h.Requests(CapacityRequest.TypeName));
    }

    [LinuxFact]
    public async Task AQuota_CapsTheLargestVolume_AtWhatIsLeft()
    {
        _h.Model.Pools[AgentHarness.PoolName].QuotaBytes = 10 * GiB;
        _h.AddVolume("pvc-a", 4 * GiB);

        var answer = Assert.IsType<CapacityAnswer>((await Ask()).Value);

        Assert.Equal(new CapacityAnswer(6 * GiB, 6 * GiB), answer);
    }

    [LinuxFact]
    public async Task AFullCsv_IsNothing()
    {
        _h.Model.CsvFreeBytes = 5 * GiB;
        _h.Model.ReserveBytes = 10 * GiB;

        Assert.Equal(CapacityAnswer.None, (await Ask()).Value);
    }

    [LinuxFact]
    public async Task AnotherSegment_IsNothing_WithoutAskingTheAgent()
    {
        Assert.Equal(CapacityAnswer.None, (await Ask(Segment("17869c92-0000-4000-8000-000000000000"))).Value);
        Assert.Equal(0, _h.Requests(CapacityRequest.TypeName));
    }

    [LinuxFact]
    public async Task AgentNotReady_IsUnavailable()
    {
        await using var h = await ProvisioningHarness.StartAsync(ready: false);

        var status = Assert.IsType<CsiStatus>((await h.Provisioner.GetCapacityAsync(new CapacityQuery(null, []), CancellationToken.None)).Value);

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.Equal(0, h.Requests(CapacityRequest.TypeName));
    }

    [LinuxFact]
    public async Task AnAgentError_MapsThroughTheTable()
    {
        _h.Agent.Server.Faults.FailNextWith(CapacityRequest.TypeName, ErrorCode.VhdRootUnavailable);

        var status = Assert.IsType<CsiStatus>((await Ask()).Value);

        Assert.Equal(StatusCode.Unavailable, status.Code);
        Assert.StartsWith("agent: vhdRootUnavailable", status.Message, StringComparison.Ordinal);
    }
}
