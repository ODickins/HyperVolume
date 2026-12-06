using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>Agent-side review round 2 of plan 07, a test per fix.</summary>
public sealed class SharedReviewRound2Tests : IDisposable
{
    private const string Member = "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx";

    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    // ---- 1: resize never decides from a stale record ----

    [Fact]
    public async Task Resize_WhenTheLiveSizeCantBeRead_IsNotReady_EvenWithAStaleRecord()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");

        // An earlier resize grew the set to 4 GiB, but its record update was lost: volume.json still says 1 GiB.
        _f.SharedDisks.Sizes[_f.DiskPath("pvc-a")] = 4 * GiB;
        _f.SharedDisks.InfoError = "in use on another host (test)";

        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Resize("pvc-a", 2 * GiB)));
        Assert.DoesNotContain(_f.SharedDisks.Calls, c => c.StartsWith("resize", StringComparison.Ordinal));
        Assert.Equal(4 * GiB, _f.SharedDisks.Sizes[_f.DiskPath("pvc-a")]);

        // Readable again: the live size decides (a lower request is a shrink, refused).
        _f.SharedDisks.InfoError = null;
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await _f.Resize("pvc-a", 2 * GiB)));
    }

    // ---- 2: the offline reset also refuses while a VM here has _o2hb ----

    [Fact]
    public async Task ResetRecord_IsRefusedWhileAVmHereHasTheHeartbeatVolumeAttached()
    {
        await _f.InventoryAsync();
        var heartbeat = SharedVolumeKey.Heartbeat(Pool);
        Directory.CreateDirectory(SharedVolumeFiles.VolumeFolder(_f.Root, heartbeat));
        File.WriteAllBytes(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool), SharedFileStore.Serialize(new SharedClusterRecord
        {
            ClusterName = "hvocfs2", Port = 7777, DeadThreshold = 61, IdleTimeoutMs = 60000, KeepaliveDelayMs = 2000, ReconnectDelayMs = 2000,
            FenceMethod = SharedFenceMethod.Reset, Generation = 3, NextNodeNumber = 1, Nodes = [new SharedClusterNode("node0", "k8s-0", Guid.NewGuid(), "10.0.0.10", 0)],
        }));
        var node = _f.AddVm("node-0", VmState.Off, FakeHyperVHost.Disk(SharedVolumeFiles.DiskPath(_f.Root, heartbeat)));

        async Task<(int Code, string Error)> Reset()
        {
            var settings = Path.Combine(_f.Root, "..", Path.GetFileName(_f.Root) + "-agent.json");
            File.WriteAllText(settings, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(_f.Root)}} } }""");
            var error = new StringWriter();
            var code = await SharedCommand.RunAsync(["ocfs2-reset-record", "--confirm"], new SharedCommandContext(settings, "hv01", _f.Time, () => true, _f.HyperV, new StringWriter(), error));
            File.Delete(settings);
            return (code, error.ToString());
        }

        var refused = await Reset();
        Assert.Equal(SharedCommand.ExitFailure, refused.Code);
        Assert.Contains("node-0", refused.Error, StringComparison.Ordinal);
        Assert.Single(Assert.IsType<ClusterRecordFound>(SharedFileStore.ReadClusterRecord(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool)).Value).Record.Nodes);

        _f.HyperV.QueryError = "VMMS down (test)";
        Assert.Equal(SharedCommand.ExitFailure, (await Reset()).Code);
        _f.HyperV.QueryError = null;

        _f.HyperV.RemoveVm(node.Id);
        Assert.Equal(SharedCommand.ExitSuccess, (await Reset()).Code);
        Assert.Empty(Assert.IsType<ClusterRecordFound>(SharedFileStore.ReadClusterRecord(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool)).Value).Record.Nodes);
    }

    // ---- 3: a retried create that meets "unsupported" rolls back what an earlier attempt left ----

    [Fact]
    public async Task Create_RetryThatMeetsUnsupported_RemovesTheCreatingRecordAndItsFiles()
    {
        await _f.InventoryAsync();
        _f.SharedDisks.Validate = _ => new HyperVError("validation call failed (test)");
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Create("pvc-a")));
        Assert.Equal(SharedRecordState.Creating, _f.Record("pvc-a")!.State);
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));

        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported("no persistent reservations (test)");
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.Create("pvc-a")).Reason);
        Assert.Null(_f.Record("pvc-a"));
        Assert.Equal([SharedVolumeFiles.LockFileName], Directory.Exists(_f.Folder("pvc-a"))
            ? Directory.EnumerateFiles(_f.Folder("pvc-a")).Select(Path.GetFileName).Where(n => n != SharedVolumeFiles.LockFileName).Append(SharedVolumeFiles.LockFileName)
            : [SharedVolumeFiles.LockFileName]);
        Assert.False(File.Exists(_f.DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Create_AReadyVolume_IsNeverRolledBack()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported("no (test)");

        Assert.False(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
        Assert.True(_f.Record("pvc-a")!.IsReady);
    }

    // ---- 4: the _shared stat is single-flight ----

    [Fact]
    public async Task Reconciler_AHungSharedStat_IsNeverStartedTwice()
    {
        var time = new ManualTimeProvider(_f.Time.GetUtcNow()) { ControlsTimers = true };
        var gate = new ManualResetEventSlim();
        var started = 0;
        using var reconciler = new SharedVolumeReconciler(
            Opt.Of(_f.ReconcilerOptions), Opt.Of(_f.LeaseOptions), _f.SharedOptions, _f.RootState, _f.ClusterConfig, _f.Listing, _f.SharedDisks, _f.Holders,
            _f.SharedLocks, TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterSettings, _f.ClusterVms, new SharedVolumeInventory(), time, new ListLogger<SharedVolumeReconciler>())
        {
            SharedFolderStat = _ =>
            {
                Interlocked.Increment(ref started);
                gate.Wait(TimeSpan.FromSeconds(20));
                return new Volumes.VolumeFileNotFound();
            },
        };

        for (var cycle = 0; cycle < 3; cycle++)
        {
            var run = reconciler.RunCycleAsync(default);
            while (time.PendingTimers == 0)
            {
                await Task.Delay(5);
            }

            time.Advance(SharedVolumeReconciler.StatTimeout);
            await run;
        }

        Assert.Equal(1, started);
        gate.Set();
        Assert.False(_f.Listing.Created);
    }

    // ---- 5: an unreadable critical error action is logged ----

    [Fact]
    public async Task Reconciler_AnUnreadableCriticalErrorAction_IsAWarning_Suppressed()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        _f.SharedDisks.CriticalErrorActions[_f.Vm.Id] = VmCriticalErrorAction.Unknown;
        var log = new ListLogger<SharedVolumeReconciler>();
        using var reconciler = _f.NewReconciler(log);

        await reconciler.RunCycleAsync(default);
        _f.Time.Advance(SharedVolumeReconciler.SettingsCacheFor);
        await reconciler.RunCycleAsync(default);

        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("can't be read", StringComparison.Ordinal) && e.Message.Contains("critical error action", StringComparison.Ordinal));
    }

    // ---- 6: pool remove checks _shared\<pool> even without the exclusive folder ----

    [Fact]
    public async Task PoolRemove_ChecksSharedVolumes_EvenWhenThePoolFolderIsMissing()
    {
        var configPath = ClusterConfigManager.SharedPath(_f.Root);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(configPath, """{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod" }, { "Name": "test" } ] } }""");
        Directory.CreateDirectory(Path.Combine(_f.Root, "_shared", "prod", "pvc-s"));
        var settingsPath = Path.Combine(_f.Root, "..", Path.GetFileName(_f.Root) + "-pool-agent.json");
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(_f.Root)}} } }""");
        try
        {
            async Task<(int Code, string Error)> Remove(string pool)
            {
                var error = new StringWriter();
                using var log = new Serilog.LoggerConfiguration().CreateLogger();
                var code = await PoolCommand.RunAsync(["remove", pool], new PoolCommandContext(settingsPath, "hv01", TimeProvider.System, () => true, new FakeHyperVHost(),
                    new FakeAclVerifier(), log, new StringWriter(), error, "admin") { QuotaLockTimeout = TimeSpan.FromSeconds(1) });
                return (code, error.ToString());
            }

            Assert.False(Directory.Exists(Path.Combine(_f.Root, "prod")));
            var refused = await Remove("prod");
            Assert.Equal(PoolCommand.ExitFailure, refused.Code);
            Assert.Contains("still has shared volumes", refused.Error, StringComparison.Ordinal);

            // Neither folder: exactly as before.
            Assert.Equal(PoolCommand.ExitSuccess, (await Remove("test")).Code);
        }
        finally
        {
            File.Delete(settingsPath);
        }
    }

    // ---- 7: each message kind has its own throttle ----

    [Fact]
    public async Task ThrottledWarnings_OfDifferentKinds_AreBothLogged_ForTheSameVm()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.ClusterSettings.Results[_f.Vm.Id] = new ClusterSettingsLookupFailed("RPC (test)");
        await _f.Attach("pvc-a");
        _f.ClusterSettings.Results.Remove(_f.Vm.Id);
        File.WriteAllText(SharedVolumeFiles.RecordPath(_f.Root, _f.Key("pvc-a")), "{ broken");
        await _f.Attach("pvc-a");

        Assert.Contains(_f.ServiceLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("failover cluster settings", StringComparison.Ordinal));
        Assert.Contains(_f.ServiceLog.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("volume.json of shared volume", StringComparison.Ordinal));
    }

    // ---- 8: async reads and writes (Task.Delay retries) ----

    [Fact]
    public async Task AsyncFileStoreAndHolderLeaseReads_MatchTheSyncOnes()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Attach("pvc-a");
        var path = SharedVolumeFiles.RecordPath(_f.Root, _f.Key("pvc-a"));

        Assert.Equal(SharedFileStore.Serialize(_f.Record("pvc-a")!),
            SharedFileStore.Serialize(Assert.IsType<SharedRecordFound>((await SharedFileStore.ReadRecordAsync(path, _f.Key("pvc-a"))).Value).Record));
        Assert.Null(await SharedFileStore.WriteRecordAsync(path, _f.Record("pvc-a")! with { Slots = 9 }));
        Assert.Equal(9, _f.Record("pvc-a")!.Slots);
        var listed = Assert.IsType<HolderLeasesListed>((await _f.Holders.ListAsync(_f.Key("pvc-a"))).Value);
        Assert.Equal(_f.Vm.Id, Assert.Single(listed.Files).VmId);
        Assert.Equal(new SharedUsageNow(GiB, 1), (await SharedPoolUsage.MeasureAsync(_f.Root, Pool)).Value);
    }

    // ---- 9: the reconciler's Off path never detaches an unrecorded member ----

    [Fact]
    public async Task Reconciler_OffVmWithAnUnrecordedMember_IsNotDetached_AndAnErrorIsLogged()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var unrecorded = Path.Combine(_f.Folder("pvc-a"), Member);
        File.WriteAllText(unrecorded, "a checkpoint?");
        var off = _f.AddVm("node-off", VmState.Off, FakeHyperVHost.Disk(unrecorded, 0, 3));
        await _f.InventoryAsync();
        var log = new ListLogger<SharedVolumeReconciler>();
        using var reconciler = _f.NewReconciler(log);

        await reconciler.RunCycleAsync(default);

        Assert.Single(_f.HyperV.Get(off.Id).Disks);
        Assert.DoesNotContain(_f.SharedDisks.Calls, c => c.StartsWith("remove", StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("doesn't record", StringComparison.Ordinal));

        // The recorded member is detached when Hyper-V reports it.
        var member = Path.Combine(_f.Folder("pvc-a"), Assert.Single(_f.Record("pvc-a")!.Members));
        _f.HyperV.SetDisks(off.Id, FakeHyperVHost.Disk(member, 0, 3));
        await reconciler.RunCycleAsync(default);
        Assert.Empty(_f.HyperV.Get(off.Id).Disks);
    }
}
