using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Tests.Support;
using HyperVolume.Protocol;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The independent review's findings on the agent side of plan 07, one test (or more) per fix.</summary>
public sealed class SharedReviewFixTests : IDisposable
{
    private const string Member = "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx";

    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static SharedClusterRecord Record(int port = 7777) => new()
    {
        ClusterName = "hvocfs2", Port = port, DeadThreshold = 61, IdleTimeoutMs = 60000, KeepaliveDelayMs = 2000, ReconnectDelayMs = 2000,
        FenceMethod = SharedFenceMethod.Reset, Generation = 0, NextNodeNumber = 0, Nodes = [],
    };

    // ---- 2: an unrecorded member is never detached ----

    [Fact]
    public async Task Detach_AMemberPathVolumeJsonDoesntRecord_IsRefused_AndNothingIsDetached()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var unrecorded = Path.Combine(_f.Folder("pvc-a"), Member);
        File.WriteAllText(unrecorded, "a checkpoint?");
        _f.HyperV.SetDisks(_f.Vm.Id, FakeHyperVHost.Disk(unrecorded, 0, 3));

        var refused = Assert.IsType<ErrorResponse>((await _f.Detach("pvc-a")).Value);
        Assert.Equal(ErrorCode.HyperVError, refused.Code);
        Assert.Contains(Member, refused.Message, StringComparison.Ordinal);
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.DoesNotContain(_f.SharedDisks.Calls, c => c.StartsWith("remove", StringComparison.Ordinal));
        Assert.Contains(_f.ServiceLog.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error && e.Message.Contains("doesn't record", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Detach_TheRecordedMember_IsDetached()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var member = Path.Combine(_f.Folder("pvc-a"), Assert.Single(_f.Record("pvc-a")!.Members));
        _f.HyperV.SetDisks(_f.Vm.Id, FakeHyperVHost.Disk(member, 0, 3));

        Assert.True(Assert.IsType<VolumeDetachedResponse>((await _f.Detach("pvc-a")).Value).WasAttached);
        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);
    }

    // ---- 3: the reset's holder-lease guard runs under volume.lock ----

    [Fact]
    public async Task ResetRecord_TakesVolumeLockBeforeItLooksAtTheHolderLeases()
    {
        await _f.InventoryAsync();
        var folder = SharedVolumeFiles.VolumeFolder(_f.Root, SharedVolumeKey.Heartbeat(Pool));
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool), SharedFileStore.Serialize(Record() with { Generation = 3 }));
        await _f.Holders.TryAcquireAsync(SharedVolumeKey.Heartbeat(Pool), Guid.NewGuid(), "node0", default);
        var held = Assert.IsType<SharedLockHeld>((await SharedFileStore.LockAsync(folder, default)).Value);

        var settings = Path.Combine(_f.Root, "..", Path.GetFileName(_f.Root) + "-agent.json");
        File.WriteAllText(settings, $$"""{ "Agent": { "VhdRoot": {{System.Text.Json.JsonSerializer.Serialize(_f.Root)}} } }""");
        var error = new StringWriter();
        var code = await SharedCommand.RunAsync(["ocfs2-reset-record", "--confirm"],
            new SharedCommandContext(settings, "hv01", _f.Time, () => true, _f.HyperV, new StringWriter(), error) { VolumeLockTimeout = TimeSpan.FromMilliseconds(200) });
        held.Handle.Dispose();
        File.Delete(settings);

        Assert.Equal(SharedCommand.ExitFailure, code);
        Assert.Contains("busy", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("holder leases", error.ToString(), StringComparison.Ordinal);
    }

    // ---- 4 / 5: three-way stats; a disk without a record is never deleted ----

    [Fact]
    public async Task Delete_WithoutVolumeJson_TreatsTheVhdsAndAnyMemberAsUnexpected()
    {
        await _f.InventoryAsync();
        Directory.CreateDirectory(_f.Folder("pvc-a"));
        File.WriteAllText(_f.DiskPath("pvc-a"), "vhds");
        Assert.Equal(SharedRefusalReason.SharedVolumeUnexpectedFiles, RefusedOf(await _f.Delete("pvc-a")).Reason);
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));

        File.Delete(_f.DiskPath("pvc-a"));
        File.WriteAllText(Path.Combine(_f.Folder("pvc-a"), Member), "member");
        Assert.Equal(SharedRefusalReason.SharedVolumeUnexpectedFiles, RefusedOf(await _f.Delete("pvc-a")).Reason);
        Assert.True(File.Exists(Path.Combine(_f.Folder("pvc-a"), Member)));
    }

    [Fact]
    public async Task Delete_AStatThatCantTell_IsNotReady_AndDeletesNothing()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var outcome = await SharedVolumeDeleter.DeleteAsync(_f.Root, _f.Key("pvc-a"), _ => Task.FromResult(new SharedAttachmentCheck(null, null)), default,
            stat: _ => new Volumes.VolumeFileStatFailed("I/O error (test)"));

        Assert.IsType<SharedDeleteNotReady>(outcome.Value);
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
    }

    // ---- 6: attached ⇒ a holder lease exists ----

    [Fact]
    public async Task Attach_AFailedCallThatStillAttached_KeepsTheHolderLease()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.SharedDisks.AttachThenFail = true;

        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Attach("pvc-a")));
        Assert.Single(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.IsType<LeaseFound>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);
    }

    [Fact]
    public async Task Reconciler_TakesAMissingHolderLease_OnlyUnderVolumeLock()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.SharedDisks.AttachSharedDiskAsync(_f.Vm.Id, _f.DiskPath("pvc-a"), default);
        using var reconciler = _f.NewReconciler();

        var held = Assert.IsType<SharedLockHeld>((await SharedFileStore.LockAsync(_f.Folder("pvc-a"), default)).Value);
        await reconciler.RunCycleAsync(default);
        Assert.IsType<NoLease>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);

        held.Handle.Dispose();
        await reconciler.RunCycleAsync(default);
        Assert.IsType<LeaseFound>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);
    }

    // ---- 7: no empty folders left behind ----

    [Fact]
    public async Task Put_ARefusedCreatingPut_CreatesNoFolder()
    {
        await _f.InventoryAsync();
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(Record(port: 0), 0)).Reason);
        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await _f.PutRecord(Record(), 5)));
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));

        Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(Record(), 0)).Value);
        Assert.True(File.Exists(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool)));
    }

    // ---- 9: slow settings lookups never under the volume's lock ----

    [Fact]
    public async Task Reconciler_RunsTheSettingsChecks_AfterReleasingTheVolumeLock()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        bool? freeDuringLookup = null;
        _f.ClusterSettings.DuringGet = async () =>
        {
            using var probe = await _f.SharedLocks.TryAcquireAsync(_f.Key("pvc-a"), TimeSpan.Zero, default);
            freeDuringLookup = probe is not null;
        };
        using var reconciler = _f.NewReconciler();

        await reconciler.RunCycleAsync(default);

        Assert.True(freeDuringLookup);
    }

    // ---- 10: volume.lock isn't held across the resize job ----

    [Fact]
    public async Task Resize_DropsVolumeLockForTheJob_AndRecordsTheSizeAfter()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        bool? lockFree = null;
        _f.SharedDisks.DuringResize = async () =>
        {
            var probe = await SharedFileStore.LockAsync(_f.Folder("pvc-a"), default, TimeSpan.FromMilliseconds(100));
            lockFree = probe.Value is SharedLockHeld;
            (probe.Value as SharedLockHeld)?.Handle.Dispose();
        };

        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Resize("pvc-a", 2 * GiB)).Value).Resized);
        Assert.True(lockFree);
        Assert.Equal(2 * GiB, _f.Record("pvc-a")!.SizeBytes);
    }

    // ---- 11: walks never follow a reparse point ----

    [Fact]
    public void Walks_SkipReparsePoints_AtEveryLevel()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "hypervolume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(elsewhere, "pvc-z"));
        File.WriteAllText(Path.Combine(elsewhere, "pvc-z", SharedVolumeFiles.RecordFileName), "{}");
        try
        {
            var pool = SharedVolumeFiles.PoolFolder(_f.Root, Pool);
            Directory.CreateDirectory(pool);
            Directory.CreateSymbolicLink(Path.Combine(pool, "pvc-z"), Path.Combine(elsewhere, "pvc-z"));
            Assert.True(SharedVolumeFiles.IsReparsePoint(Path.Combine(pool, "pvc-z")));

            // A linked volume folder is skipped (not counted, and its broken record doesn't fail the usage).
            Assert.Equal(new SharedUsageNow(0, 0), SharedPoolUsage.Measure(_f.Root, Pool).Value);
            Assert.Equal([], SharedVolumeFiles.SafeSubfolders(pool));

            // A linked pool folder: never walked (usage unknown, fail closed).
            Directory.CreateSymbolicLink(SharedVolumeFiles.PoolFolder(_f.Root, "linked"), elsewhere);
            Assert.IsType<SharedUsageUnknown>(SharedPoolUsage.Measure(_f.Root, "linked").Value);
            Assert.Null(SharedVolumeFiles.SafeSubfolders(SharedVolumeFiles.PoolFolder(_f.Root, "linked")));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }

    [Fact]
    public async Task SupportCollector_NeverFollowsAReparsePoint()
    {
        using var support = new SupportFixture();
        var elsewhere = Path.Combine(Path.GetTempPath(), "hypervolume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(elsewhere, "pvc-z"));
        File.WriteAllText(Path.Combine(elsewhere, "pvc-z", SharedVolumeFiles.RecordFileName), """{ "secret": "LINKED-CONTENT" }""");
        try
        {
            Directory.CreateDirectory(SharedVolumeFiles.SharedRoot(support.Root));
            Directory.CreateSymbolicLink(SharedVolumeFiles.PoolFolder(support.Root, "linked"), elsewhere);

            var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(support.Environment([new SharedVolumesCollector()])).RunAsync(new SupportOptions())).Value);
            var summary = File.ReadAllText(Path.Combine(written.Folder, "hypervolume", "shared.json"));
            Assert.DoesNotContain("linked", summary, StringComparison.Ordinal);
            Assert.False(Directory.Exists(Path.Combine(written.Folder, "hypervolume", "shared", "linked")));
        }
        finally
        {
            Directory.Delete(elsewhere, recursive: true);
        }
    }
}
