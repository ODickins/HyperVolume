using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;

namespace HyperVolume.Agent.Tests;

public sealed class CapacityAndSlotTests
{
    private const long GiB = 1024L * 1024 * 1024;

    // ---- Capacity maths ----

    private static CsvSpace Space(long totalGiB, long freeGiB, int reservePercent = 10) =>
        new(totalGiB * GiB, freeGiB * GiB, PoolCapacity.ReserveFor(totalGiB * GiB, reservePercent));

    [Fact]
    public void Allocatable_WithoutQuota_IsFreeMinusReserve() =>
        Assert.Equal(400 * GiB, PoolCapacity.Allocatable(Space(1000, 500), quotaBytes: null, usedVirtualBytes: 123 * GiB));

    [Theory]
    [InlineData(100, 30, 70)] // quota remaining is smaller
    [InlineData(1000, 30, 400)] // space is smaller
    [InlineData(100, 150, 0)] // over quota already: clamped
    public void Allocatable_WithQuota_IsTheSmaller(long quotaGiB, long usedGiB, long expectedGiB) =>
        Assert.Equal(expectedGiB * GiB, PoolCapacity.Allocatable(Space(1000, 500), quotaGiB * GiB, usedGiB * GiB));

    [Fact]
    public void Allocatable_FreeBelowReserve_IsZero() =>
        Assert.Equal(0, PoolCapacity.Allocatable(Space(1000, 50), null, 0));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 100)]
    [InlineData(50, 500)]
    public void Reserve_IsThePercentOfTotal(int percent, long expectedGiB) =>
        Assert.Equal(expectedGiB * GiB, PoolCapacity.ReserveFor(1000 * GiB, percent));

    [Fact]
    public void Check_QuotaComesFirst_ThenSpace()
    {
        var exceeded = Assert.IsType<QuotaExceeded>(PoolCapacity.Check(Space(1000, 0), 10 * GiB, 8 * GiB, 3 * GiB).Value);
        Assert.Equal((3 * GiB, 2 * GiB, 10 * GiB), (exceeded.RequestedBytes, exceeded.RemainingBytes, exceeded.QuotaBytes));

        var insufficient = Assert.IsType<InsufficientSpace>(PoolCapacity.Check(Space(1000, 100), 10 * GiB, 0, GiB).Value);
        Assert.Equal((GiB, 0L), (insufficient.RequestedBytes, insufficient.AvailableBytes));

        Assert.Equal(7 * GiB, Assert.IsType<AllocationAllowed>(PoolCapacity.Check(Space(1000, 500), 10 * GiB, 2 * GiB, GiB).Value).RemainingBytes);
        Assert.Null(Assert.IsType<AllocationAllowed>(PoolCapacity.Check(Space(1000, 500), null, 0, 5000 * GiB).Value).RemainingBytes);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(10, true)]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public void ReservePercent_IsValidatedAtLoad(int percent, bool valid)
    {
        var settings = ClusterSettings.Defaults() with { Capacity = new CapacityOptions { ReservePercent = percent } };

        var errors = SettingsValidator.Validate(settings);

        Assert.Equal(valid, !errors.Any(e => e.StartsWith("Capacity:ReservePercent", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReservePercent_IsReadFromClusterJson_AndSeededByDefault()
    {
        var loaded = ClusterSettingsLoader.FromJson("cluster.json", System.Text.Encoding.UTF8.GetBytes("""{ "schemaVersion": 1, "Capacity": { "ReservePercent": 25 } }"""));
        Assert.Equal(25, Assert.IsType<ClusterSettingsLoaded>(loaded.Value).Settings.Capacity.ReservePercent);

        var seeded = ClusterSettingsLoader.FromJson("cluster.json", System.Text.Encoding.UTF8.GetBytes(ClusterSettingsLoader.DefaultDocument()));
        Assert.Equal(10, Assert.IsType<ClusterSettingsLoaded>(seeded.Value).Settings.Capacity.ReservePercent);

        var invalid = ClusterSettingsLoader.FromJson("cluster.json", System.Text.Encoding.UTF8.GetBytes("""{ "schemaVersion": 1, "Capacity": { "ReservePercent": 60 } }"""));
        Assert.IsType<ClusterSettingsInvalid>(invalid.Value);
    }

    // ---- Slot choice ----

    private const string C0 = @"Microsoft:VM\SCSI-0\0";
    private const string C1 = @"Microsoft:VM\SCSI-1\0";
    private const string Ide = @"Microsoft:VM\IDE-0\0";

    [Fact]
    public void ChooseSlot_LowestFreeLocation() =>
        Assert.Equal((0, 2), CimHyperVHost.ChooseSlot([C0], [(C0, 0), (C0, 1), (C0, 3)]));

    [Fact]
    public void ChooseSlot_SkipsADvdDriveAtLocation1()
    {
        // OS disk at 0, DVD drive at 1: anything on the controller takes its location.
        Assert.Equal((0, 2), CimHyperVHost.ChooseSlot([C0], [(C0, 0), (C0, 1)]));
    }

    [Fact]
    public void ChooseSlot_UsesTheSecondControllerWhenTheFirstIsFull()
    {
        var full = Enumerable.Range(0, CimHyperVHost.ScsiLocationsPerController).Select(l => (C0, l));

        Assert.Equal((1, 0), CimHyperVHost.ChooseSlot([C0, C1], [.. full, (C1, 5)]));
    }

    [Fact]
    public void ChooseSlot_AllFull_IsNull_AndNoControllerIsAdded()
    {
        var full = Enumerable.Range(0, CimHyperVHost.ScsiLocationsPerController).SelectMany(l => new[] { (C0, l), (C1, l) });

        Assert.Null(CimHyperVHost.ChooseSlot([C0, C1], [.. full]));
        Assert.Null(CimHyperVHost.ChooseSlot([], []));
    }

    [Fact]
    public void ChooseSlot_IgnoresIde()
    {
        // IDE devices never block a SCSI location, and an IDE controller is never a candidate.
        Assert.Equal((0, 0), CimHyperVHost.ChooseSlot([C0], [(Ide, 0), (Ide, 1)]));
    }

    [Fact]
    public void SlotUsage_CountsDistinctLocationsOnTheVmsOwnScsiControllers()
    {
        var vm = Guid.NewGuid();
        var c0 = new ScsiController(vm, C0, 0, Guid.NewGuid());
        var c1 = new ScsiController(vm, C1, 1, Guid.NewGuid());
        var otherVms = new ScsiController(Guid.NewGuid(), @"Microsoft:OTHER\SCSI\0", 0, Guid.NewGuid());

        var usage = CimHyperVHost.SlotUsage([c0, c1], [(c0, 0), (c0, 1), (c0, 1), (c1, 7), (otherVms, 0)]);

        Assert.Equal((2, 3, 125), (usage.ControllerCount, usage.UsedSlots, usage.FreeSlots));
    }
}
