using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 8 of plan 07 (lows), a test per fix.</summary>
public sealed class SharedReviewRound8Tests : IDisposable
{
    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private SharedVolumeKey Key => _f.Key("pvc-a");

    private async Task<Lease?> LeaseOf(Guid vmId) =>
        (await _f.Holders.ReadAsync(Key, vmId, default)).Value is LeaseFound found ? found.Lease : null;

    private PendingSharedAttaches PastTheWindow()
    {
        var pending = new PendingSharedAttaches(_f.Time);
        _f.Time.Advance(PendingSharedAttaches.PendingFor);
        return pending;
    }

    private Task<AgentResponse> Attach(SharedVolumeService service) =>
        _f.Check(service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None));

    private Task<AgentResponse> Detach(SharedVolumeService service) =>
        _f.Check(service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a" }, _f.As(), CancellationToken.None));

    // ---- 1: an attach is refused when a recorded call ended after its first listing ----

    [Fact]
    public async Task Attach_ARecordedCallThatEndedAfterTheListing_IsNotReady_WithoutCallingHyperV()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        _f.HyperV.AfterNextVmQuery = () =>
        {
            // Ends at once with a definite answer: not pending, but the listing may not show its disk yet.
            pending.Add(Key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(new HyperVError("refused (test)")));
            return Task.CompletedTask;
        };

        Assert.Equal(ErrorCode.NotReady, CodeOf(await Attach(service)));
        Assert.False(pending.IsPending(Key, _f.Vm.Id));
        Assert.DoesNotContain($"attach {_f.Vm.Id}", _f.SharedDisks.Calls);

        Assert.IsType<SharedVolumeAttachedResponse>((await Attach(service)).Value);
    }

    // ---- 4: a blocked attach says why and until when ----

    [Fact]
    public async Task Attach_Blocked_LogsTheReasonAndTheEnd_AndTheWireSaysUntilWhen()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        pending.Add(Key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(HyperVError.Timeout("job wait ran out (test)")));
        var until = _f.Time.GetUtcNow() + PendingSharedAttaches.PendingFor;
        var block = pending.PendingUntil(Key, _f.Vm.Id)!;
        Assert.Equal(until, block.UntilUtc);
        Assert.Contains("job wait ran out (test)", block.Reason, StringComparison.Ordinal);

        var reply = await Attach(service);
        var stamp = until.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains($"blocked until {stamp}", Assert.IsType<ErrorResponse>(reply.Value).Message, StringComparison.Ordinal);
        Assert.Contains(_f.ServiceLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("job wait ran out (test)", StringComparison.Ordinal) && e.Message.Contains(stamp, StringComparison.Ordinal));

        // A running call: no end time yet.
        var running = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(Key, _f.Vm.Id, running.Task);
        Assert.Null(pending.PendingUntil(Key, _f.Vm.Id)!.UntilUtc);
        Assert.Null(PastTheWindow().PendingUntil(Key, _f.Vm.Id));
    }

    // ---- 2: detach of a volume whose folder is confirmed missing ----

    [Fact]
    public async Task Detach_InTheStartupWindow_OfAVolumeWithNoFolder_IsSuccess()
    {
        await _f.InventoryAsync();
        var service = _f.NewService(pending: new PendingSharedAttaches(_f.Time));
        Assert.False(Directory.Exists(_f.Folder("pvc-a")));

        Assert.False(Assert.IsType<VolumeDetachedResponse>((await Detach(service)).Value).WasAttached);
    }

    // ---- 3: no shortcut while the pair is pending ----

    [Fact]
    public async Task Detach_WithNoLeaseAndNothingAttached_IsNotReady_WhileThePairIsPending()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var service = _f.NewService(pending: pending);
        var running = new TaskCompletionSource<DiskAttachResult>();
        pending.Add(Key, _f.Vm.Id, running.Task);

        Assert.Equal(ErrorCode.NotReady, CodeOf(await Detach(service)));

        running.SetResult(new NoFreeScsiSlot(1, 64));
        Assert.False(Assert.IsType<VolumeDetachedResponse>((await Detach(service)).Value).WasAttached);
    }

    // ---- 5: the noFreeSlot roll-back uses the snapshot taken before the first listing ----

    [Fact]
    public async Task Attach_NoFreeSlotRollBack_KeepsTheLease_WhenARecordedCallEndedSinceTheFirstListing()
    {
        var pending = PastTheWindow();
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.HyperV.LocationsPerController = 1;
        var service = _f.NewService(pending: pending);
        _f.SharedDisks.DuringAttach = () =>
        {
            _f.SharedDisks.DuringAttach = null;
            pending.Add(Key, _f.Vm.Id, Task.FromResult<DiskAttachResult>(new NoFreeScsiSlot(1, 64)));
        };

        Assert.Equal(ErrorCode.NoFreeSlot, CodeOf(await Attach(service)));
        Assert.NotNull(await LeaseOf(_f.Vm.Id));

        // Without such an end, the roll-back releases the lease it took.
        await _f.Holders.ReleaseAsync(Key, _f.Vm.Id, default);
        Assert.Equal(ErrorCode.NoFreeSlot, CodeOf(await Attach(service)));
        Assert.Null(await LeaseOf(_f.Vm.Id));
    }
}
