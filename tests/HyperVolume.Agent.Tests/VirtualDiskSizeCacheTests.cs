using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;

namespace HyperVolume.Agent.Tests;

/// <summary>The size cache retries a failed read once (seen on a real host: 32768 for a VHDX being written), never a timeout.</summary>
public sealed class VirtualDiskSizeCacheTests
{
    private const string Path = @"C:\root\_default\pvc-a.vhdx";
    private readonly FakeHyperVHost _hyperV = new();

    [Fact]
    public async Task AFailedRead_IsRetriedOnce_AndTheSecondAnswerIsUsed()
    {
        _hyperV.VirtualSizes[Path] = 5L << 30;
        _hyperV.TransientSizeErrors[Path] = 1;

        var result = await new VirtualDiskSizeCache(_hyperV).GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None);

        Assert.Equal(5L << 30, Assert.IsType<VirtualDiskSize>(result.Value).VirtualSizeBytes);
        Assert.Equal(2, _hyperV.SizeQueries);
    }

    [Fact]
    public async Task TwoFailures_AreReported_AndNothingIsCached()
    {
        _hyperV.TransientSizeErrors[Path] = 2;
        var cache = new VirtualDiskSizeCache(_hyperV);

        Assert.IsType<HyperVError>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);
        Assert.Equal(2, _hyperV.SizeQueries);

        // Readable now: asked again (a failure is never cached), and the answer is cached for that last-write time.
        Assert.IsType<VirtualDiskSize>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);
        Assert.IsType<VirtualDiskSize>((await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);
        Assert.Equal(3, _hyperV.SizeQueries);
    }

    [Fact]
    public async Task AFileThatKeepsFailingUnchanged_IsRetriedOnlyTheFirstTime_ButAChangedFileIsRetriedAgain()
    {
        _hyperV.SizeErrors.Add(Path);
        var cache = new VirtualDiskSizeCache(_hyperV);

        await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None);
        Assert.Equal(2, _hyperV.SizeQueries);
        await cache.GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None);
        Assert.Equal(3, _hyperV.SizeQueries);
        await cache.GetAsync(Path, DateTime.UnixEpoch.AddSeconds(1), CancellationToken.None);
        Assert.Equal(5, _hyperV.SizeQueries);
    }

    [Fact]
    public async Task ATimeout_IsNotRetried()
    {
        _hyperV.SizeTimeouts.Add(Path);

        var error = Assert.IsType<HyperVError>((await new VirtualDiskSizeCache(_hyperV).GetAsync(Path, DateTime.UnixEpoch, CancellationToken.None)).Value);

        Assert.True(error.TimedOut);
        Assert.Equal(1, _hyperV.SizeQueries);
    }
}

/// <summary>A caller the inventory doesn't include is told why: "not yet", or Hyper-V not answering (stuck VMMS).</summary>
public sealed class NotInInventoryMessageTests
{
    [Fact]
    public void WhileHyperVAnswers_ItSaysNotYet() =>
        Assert.Equal(Auth.RequestAuthoriser.NotInInventoryMessage, Auth.RequestAuthoriser.NotInInventory(new LeaseHoldState()));

    [Fact]
    public void WhileThisHostCantListItsVms_ItSaysHyperVIsntAnswering()
    {
        var holds = new LeaseHoldState();
        holds.SetUnavailableSince(DateTimeOffset.UnixEpoch);

        var message = Auth.RequestAuthoriser.NotInInventory(holds);

        Assert.Equal(Auth.RequestAuthoriser.HyperVUnavailableNotInInventoryMessage, message);
        Assert.DoesNotContain("inventory", message, StringComparison.Ordinal);
    }

    [Fact]
    public void AfterAStartWhoseFirstListingFailed_ItSaysHyperVIsntAnswering_BeforeTheAlarm()
    {
        var holds = new LeaseHoldState();
        holds.Publish(LeaseHolds.None with { Seeded = true });
        Assert.Equal(Auth.RequestAuthoriser.HyperVUnavailableNotInInventoryMessage, Auth.RequestAuthoriser.NotInInventory(holds));

        holds.Publish(LeaseHolds.None with { ListedUtc = DateTimeOffset.UnixEpoch });
        Assert.Equal(Auth.RequestAuthoriser.NotInInventoryMessage, Auth.RequestAuthoriser.NotInInventory(holds));
    }
}
