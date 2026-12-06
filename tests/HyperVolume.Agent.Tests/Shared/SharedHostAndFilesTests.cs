using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The VHD Set guard (plan 07 D2): path guards before any Hyper-V call, and its own breaker.</summary>
public sealed class GuardedSharedDiskHostTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly CountingSharedHost _inner = new();

    public void Dispose() => _root.Dispose();

    private GuardedSharedDiskHost Guard(TimeProvider? time = null) =>
        new(_inner, new FakeRootState(_root.Path), TimeSpan.FromSeconds(30), time ?? TimeProvider.System, new ListLogger<GuardedSharedDiskHost>());

    private string Shared(params string[] parts) => Path.Combine([_root.Path, "_shared", .. parts]);

    private static AttachedVirtualDisk Disk(string path) => FakeHyperVHost.Disk(path);

    [Fact]
    public async Task AttachSharedDisk_OnlyForASharedVolumesDiskVhds()
    {
        var guard = Guard();
        string[] refused =
        [
            Path.Combine(_root.Path, "_default", "pvc-a.vhdx"),
            Shared("_default", "pvc-a", "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"),
            Shared("_default", "pvc-a", "other.vhds"),
            Shared("_default", "disk.vhds"),
            Shared("_default", "pvc-a", "nested", "disk.vhds"),
            Shared("_default", "PVC_BAD", "disk.vhds"),
            Shared("_keys", "pvc-a", "disk.vhds"),
            Path.Combine(Path.GetTempPath(), "_shared", "_default", "pvc-a", "disk.vhds"),
        ];
        foreach (var path in refused)
        {
            Assert.IsType<HyperVError>((await guard.AttachSharedDiskAsync(Guid.NewGuid(), path, default)).Value);
        }

        Assert.Empty(_inner.Calls);

        Assert.IsType<AttachedVirtualDisk>((await guard.AttachSharedDiskAsync(Guid.NewGuid(), Shared("_default", "pvc-a", "disk.vhds"), default)).Value);
        Assert.IsType<AttachedVirtualDisk>((await guard.AttachSharedDiskAsync(Guid.NewGuid(), Shared("prod", "_o2hb", "disk.vhds"), default)).Value);
        Assert.Equal(2, _inner.Calls.Count);
    }

    [Fact]
    public async Task RemoveSharedDisk_OnlyTheVhdsOrItsRecordedMember_UnderShared_NeverAnyOtherAvhdx()
    {
        const string member = "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx";
        var guard = Guard();
        Assert.IsType<HyperVError>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Path.Combine(_root.Path, "_default", "pvc-a.vhdx")), [member], default)).Value);
        Assert.IsType<HyperVError>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Path.Combine(_root.Path, "_default", "pvc-a_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx")), [member], default)).Value);
        Assert.IsType<HyperVError>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Shared("_default", "pvc-a", "snapshot.avhdx")), [member], default)).Value);

        // A member-shaped file volume.json doesn't record: refused (a checkpoint or backup product may have added it).
        Assert.IsType<HyperVError>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Shared("_default", "pvc-a", member)), [], default)).Value);
        Assert.IsType<HyperVError>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Shared("_default", "pvc-a", member)), ["disk_11111111-1111-1111-1111-111111111111.avhdx"], default)).Value);
        Assert.Empty(_inner.Calls);

        Assert.IsType<DiskRemoved>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Shared("_default", "pvc-a", "disk.vhds")), [], default)).Value);
        Assert.IsType<DiskRemoved>((await guard.RemoveSharedDiskAsync(Guid.NewGuid(), Disk(Shared("_default", "pvc-a", member)), [member.ToLowerInvariant()], default)).Value);
    }

    [Fact]
    public async Task OtherCalls_OnlyUnderShared()
    {
        var guard = Guard();
        var outside = Path.Combine(_root.Path, "_default", "pvc-a.vhdx");
        Assert.IsType<HyperVError>((await guard.CreateVhdSetAsync(outside, 1, default)).Value);
        Assert.IsType<HyperVError>((await guard.ResizeVhdSetAsync(outside, 1, default)).Value);
        Assert.IsType<HyperVError>((await guard.GetVhdSetInfoAsync(outside, default)).Value);
        Assert.IsType<HyperVError>((await guard.GetVhdSetMembersAsync(outside, default)).Value);
        Assert.IsType<HyperVError>((await guard.ValidateSharedStorageAsync(outside, default)).Value);
        Assert.Empty(_inner.Calls);
    }

    [Fact]
    public async Task Resize_ReadsTheLiveSizeFirst_AndNeverShrinks()
    {
        var guard = Guard();
        var disk = Shared("_default", "pvc-a", "disk.vhds");
        _inner.Size = 2L << 30;

        var shrink = Assert.IsType<HyperVError>((await guard.ResizeVhdSetAsync(disk, 1L << 30, default)).Value);
        Assert.Contains("shrink", shrink.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("resize", _inner.Calls);

        _inner.InfoError = new HyperVError("in use elsewhere (test)", "returned 32768");
        var unread = Assert.IsType<HyperVError>((await guard.ResizeVhdSetAsync(disk, 3L << 30, default)).Value);
        Assert.Equal("returned 32768", unread.WmiCode);
        Assert.DoesNotContain("resize", _inner.Calls);

        _inner.InfoError = null;
        Assert.IsType<VirtualDiskResized>((await guard.ResizeVhdSetAsync(disk, 2L << 30, default)).Value); // same size: no shrink
        Assert.IsType<VirtualDiskResized>((await guard.ResizeVhdSetAsync(disk, 3L << 30, default)).Value);
        Assert.Equal(2, _inner.Calls.Count(c => c == "resize"));
    }

    [Fact]
    public async Task AStuckCall_TripsOnlyThisGuardsBreaker()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch) { ControlsTimers = true };
        var guard = Guard(time);
        _inner.Hang = true;
        var stuck = guard.GetVhdSetInfoAsync(Shared("_default", "pvc-a", "disk.vhds"), default);
        while (time.PendingTimers == 0)
        {
            await Task.Delay(5);
        }

        time.Advance(TimeSpan.FromSeconds(36));
        Assert.True(Assert.IsType<HyperVError>((await stuck).Value).TimedOut);
        Assert.Equal(1, guard.StuckCalls);

        // A probe is allowed; while it hangs the next call is refused at once.
        var probe = guard.GetVhdSetInfoAsync(Shared("_default", "pvc-a", "disk.vhds"), default);
        Assert.True(Assert.IsType<HyperVError>((await guard.GetVhdSetInfoAsync(Shared("_default", "pvc-a", "disk.vhds"), default)).Value).TimedOut);

        // An exclusive guard over another host is unaffected (its own instance).
        var exclusive = new GuardedHyperVHost(new FakeHyperVHost(), TimeSpan.FromSeconds(30), time, new ListLogger<GuardedHyperVHost>());
        Assert.IsType<VirtualMachineList>((await exclusive.GetVirtualMachinesAsync(default)).Value);
        Assert.Equal(0, exclusive.StuckCalls);

        _inner.Release();
        await probe;
    }

    private sealed class CountingSharedHost : ISharedDiskHost
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Calls { get; } = [];

        public bool Hang { get; set; }

        public long Size { get; set; } = 1;

        public HyperVError? InfoError { get; set; }

        public void Release() => _gate.TrySetResult();

        private async Task<T> Answer<T>(string call, T result)
        {
            lock (Calls)
            {
                Calls.Add(call);
            }

            if (Hang)
            {
                await _gate.Task;
            }

            return result;
        }

        public Task<VhdSetCreateResult> CreateVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken) => Answer("create", (VhdSetCreateResult)new VhdSetCreated(path, sizeBytes));

        public Task<VhdSetMembersResult> GetVhdSetMembersAsync(string path, CancellationToken cancellationToken) => Answer("members", (VhdSetMembersResult)new VhdSetMembers([path]));

        public Task<SharedStorageResult> ValidateSharedStorageAsync(string path, CancellationToken cancellationToken) => Answer("validate", (SharedStorageResult)new SharedStorageSupported());

        public Task<DiskAttachResult> AttachSharedDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => Answer("attach", (DiskAttachResult)FakeHyperVHost.Disk(path));

        public Task<DiskRemovalResult> RemoveSharedDiskAsync(Guid vmId, AttachedVirtualDisk disk, IReadOnlyCollection<string> recordedMembers, CancellationToken cancellationToken) => Answer("remove", (DiskRemovalResult)new DiskRemoved());

        public Task<DiskResizeResult> ResizeVhdSetAsync(string path, long sizeBytes, CancellationToken cancellationToken) => Answer("resize", (DiskResizeResult)new VirtualDiskResized(path, sizeBytes));

        public Task<VirtualDiskInfoResult> GetVhdSetInfoAsync(string path, CancellationToken cancellationToken) => Answer("info", InfoError is { } error ? (VirtualDiskInfoResult)error : new VirtualDiskInfo(path, VirtualDiskType.Dynamic, null, Size));

        public Task<CriticalErrorActionResult> GetCriticalErrorActionAsync(Guid vmId, CancellationToken cancellationToken) => Answer("critical", (CriticalErrorActionResult)new CriticalErrorActionRead(VmCriticalErrorAction.None));
    }
}

/// <summary>Cluster settings decisions (plan 07 D2), as a table.</summary>
public sealed class ClusterVmSettingsRulesTests
{
    public static TheoryData<string, int, int, int, int, string?> Rows() => new()
    {
        { "shut down, live, priority at the threshold", ClusterVmSettingsRules.OfflineActionShutDown, 4, 2000, 2000, null },
        { "shut down (forced)", ClusterVmSettingsRules.OfflineActionShutDownForced, 4, 3000, 2000, null },
        { "OfflineAction Save (the default)", ClusterVmSettingsRules.OfflineActionSave, 4, 3000, 2000, "OfflineAction" },
        { "OfflineAction Turn off", ClusterVmSettingsRules.OfflineActionTurnOff, 4, 3000, 2000, "OfflineAction" },
        { "DefaultMoveType quick", ClusterVmSettingsRules.OfflineActionShutDown, ClusterVmSettingsRules.MoveTypeQuick, 3000, 2000, "DefaultMoveType" },
        { "DefaultMoveType the cluster default (quick)", ClusterVmSettingsRules.OfflineActionShutDown, ClusterVmSettingsRules.MoveTypeClusterDefault, 3000, 2000, "DefaultMoveType" },
        { "priority below MoveTypeThreshold (Low under Medium)", ClusterVmSettingsRules.OfflineActionShutDown, 4, 1000, 2000, "Priority" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void Decision(string why, int offlineAction, int moveType, int priority, int threshold, string? refusedSetting)
    {
        var verdict = ClusterVmSettingsRules.Check(new ClusterVmSettings(offlineAction, moveType, priority, threshold)).Value;
        if (refusedSetting is null)
        {
            Assert.True(verdict is ClusterSettingsAcceptable, why);
        }
        else
        {
            Assert.Equal(refusedSetting, Assert.IsType<ClusterSettingsRefused>(verdict).Setting);
        }
    }

    [Fact]
    public async Task NotClustered_IsFine_AndALookupFailure_IsNotReady()
    {
        using var f = new SharedFixture();
        await f.InventoryAsync();
        await f.Create("pvc-a");
        Assert.False(Assert.IsType<SharedNodeStatusResponse>((await f.NodeStatus()).Value).Clustered);

        f.ClusterSettings.Results[f.Vm.Id] = new ClusterSettingsLookupFailed("timed out (test)");
        Assert.Equal(ErrorCode.NotReady, SharedFixture.CodeOf(await f.NodeStatus()));
        Assert.Equal(ErrorCode.NotReady, SharedFixture.CodeOf(await f.Attach("pvc-a")));

        f.ClusterSettings.Results[f.Vm.Id] = new ClusterVmSettingsFound(new ClusterVmSettings(ClusterVmSettingsRules.OfflineActionSave, 4, 3000, 2000));
        var status = Assert.IsType<SharedNodeStatusResponse>((await f.NodeStatus()).Value);
        Assert.True(status.Clustered);
        Assert.False(status.ClusterSettingsOk);
        Assert.StartsWith("OfflineAction", status.ClusterProblem, StringComparison.Ordinal);
    }
}

/// <summary>Layout, records, holder leases, pool in-use checks and the cluster settings section (plan 07 D1, D3, D4, D9).</summary>
public sealed class SharedFilesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Path;

    [Fact]
    public void ParseDisk_KnowsTheVhdsAndItsMember_AndNothingElse()
    {
        var folder = Path.Combine(Root, "_shared", "_default", "pvc-a");
        Assert.Equal(new SharedDiskPath(new SharedVolumeKey("_default", "pvc-a"), false), SharedVolumeFiles.ParseDisk(Root, Path.Combine(folder, "disk.vhds")));
        Assert.Equal(new SharedDiskPath(new SharedVolumeKey("_default", "pvc-a"), true), SharedVolumeFiles.ParseDisk(Root, Path.Combine(folder, "disk_6f1c9b9e-34b5-4b8e-9e0f-0c7e3a1b2c3d.avhdx")));
        Assert.Equal(new SharedVolumeKey("prod", "_o2hb"), SharedVolumeFiles.ParseDisk(Root, Path.Combine(Root, "_shared", "prod", "_o2hb", "DISK.VHDS"))!.Key);
        Assert.Null(SharedVolumeFiles.ParseDisk(Root, Path.Combine(Root, "_default", "pvc-a.vhdx")));
        Assert.Null(SharedVolumeFiles.ParseDisk(Root, Path.Combine(Root, "_shared", "_keys", "pvc-a", "disk.vhds")));
        Assert.Null(SharedVolumeFiles.ParseDisk(Root, Path.Combine(Root, "_shared", "_default", "_other", "disk.vhds")));
        Assert.Null(SharedVolumeFiles.ParseDisk(Root, Path.Combine(folder, "volume.json")));
    }

    [Fact]
    public void Record_ThreeWayRead_AndAtomicWrite()
    {
        var key = new SharedVolumeKey("_default", "pvc-a");
        var folder = Path.Combine(Root, "_shared", "_default", "pvc-a");
        var path = Path.Combine(folder, SharedVolumeFiles.RecordFileName);
        Assert.IsType<SharedRecordAbsent>(SharedFileStore.ReadRecord(path, key).Value);

        Directory.CreateDirectory(folder);
        var record = new SharedVolumeRecord
        {
            Pool = "_default", Name = "pvc-a", Kind = SharedRecordKind.Ocfs2, SizeBytes = 1, Members = [], Slots = 8,
            CreatedUtc = DateTimeOffset.UnixEpoch, AgentVersion = "t", State = SharedRecordState.Creating,
        };
        Assert.Null(SharedFileStore.WriteRecord(path, record));
        Assert.Equal(SharedRecordState.Creating, Assert.IsType<SharedRecordFound>(SharedFileStore.ReadRecord(path, key).Value).Record.State);
        Assert.Contains("\"state\": \"creating\"", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Null(SharedFileStore.WriteRecord(path, record with { State = SharedRecordState.Ready }));
        Assert.True(Assert.IsType<SharedRecordFound>(SharedFileStore.ReadRecord(path, key).Value).Record.IsReady);
        Assert.Equal([SharedVolumeFiles.RecordFileName], Directory.EnumerateFiles(folder).Select(Path.GetFileName));

        Assert.IsType<SharedRecordUnreadable>(SharedFileStore.ReadRecord(path, new SharedVolumeKey("_default", "pvc-b")).Value);
        File.WriteAllText(path, "{ torn");
        Assert.IsType<SharedRecordUnreadable>(SharedFileStore.ReadRecord(path, key).Value);
        File.WriteAllBytes(path, new byte[SharedVolumeRecord.MaxBytes + 1]);
        Assert.IsType<SharedRecordUnreadable>(SharedFileStore.ReadRecord(path, key).Value);
    }

    [Fact]
    public async Task VolumeLock_NeverCreatesTheFolder_AndGoesWithItsHandle()
    {
        var folder = Path.Combine(Root, "_shared", "_default", "pvc-a");
        Assert.IsType<SharedLockFolderMissing>((await SharedFileStore.LockAsync(folder, default)).Value);
        Assert.False(Directory.Exists(folder));

        Directory.CreateDirectory(folder);
        var held = Assert.IsType<SharedLockHeld>((await SharedFileStore.LockAsync(folder, default)).Value);
        Assert.True(File.Exists(Path.Combine(folder, SharedVolumeFiles.LockFileName)));
        held.Handle.Dispose();
        Assert.False(File.Exists(Path.Combine(folder, SharedVolumeFiles.LockFileName)));
    }

    [Fact]
    public async Task HolderLease_OwnerMustBeTheVmItIsNamedAfter_AndListingIsThreeWay()
    {
        var root = new FakeRootState(Root);
        var time = ManualTimeProvider.AtDefaultStart();
        var store = new HolderLeaseStore(root, Opt.Of(new LeasesOptions()), new HostIdentity(), time, new ListLogger<HolderLeaseStore>());
        var key = new SharedVolumeKey("_default", "pvc-a");
        var folder = Path.Combine(Root, "_shared", "_default", "pvc-a");
        Directory.CreateDirectory(folder);
        var vm = Guid.NewGuid();

        Assert.Equal(AcquireKind.Created, Assert.IsType<LeaseAcquired>((await store.TryAcquireAsync(key, vm, "node-1", default)).Value).Kind);
        Assert.Equal(AcquireKind.AlreadyOwned, Assert.IsType<LeaseAcquired>((await store.TryAcquireAsync(key, vm, "node-1", default)).Value).Kind);

        var other = Guid.NewGuid();
        File.Copy(Path.Combine(folder, SharedVolumeFiles.HolderLeaseFileName(vm)), Path.Combine(folder, SharedVolumeFiles.HolderLeaseFileName(other)));
        Assert.IsType<LeaseCorrupt>((await store.ReadAsync(key, other, default)).Value);

        var listed = Assert.IsType<HolderLeasesListed>(store.List(key).Value);
        Assert.Equal(2, listed.Files.Count);
        Assert.Single(listed.Files, f => f.State.Value is LeaseCorrupt);

        Assert.Empty(Assert.IsType<HolderLeasesListed>(store.List(new SharedVolumeKey("_default", "pvc-none")).Value).Files);
        root.Available = false;
        Assert.IsType<HolderLeasesUnlisted>(store.List(key).Value);
    }

    [Fact]
    public void PoolInUse_SharedAbsent_IsExactlyAsBefore_AndPresent_CountsAsInUse()
    {
        var pool = Path.Combine(Root, "prod");
        Directory.CreateDirectory(pool);
        Assert.Null(PoolKeyStore.InUse(pool));

        Directory.CreateDirectory(Path.Combine(Root, "_shared", "prod"));
        Assert.Null(PoolKeyStore.InUse(pool)); // an empty folder holds no volume

        Directory.CreateDirectory(Path.Combine(Root, "_shared", "prod", "pvc-a"));
        Assert.Contains("shared volume folder", PoolKeyStore.InUse(pool), StringComparison.Ordinal);
        Assert.Null(PoolKeyStore.InUse(Path.Combine(Root, "other")));
    }

    [Fact]
    public void ReservedFolders_IncludeShared()
    {
        Assert.Contains("_shared", VolumeFiles.ReservedFolders);
        Assert.Null(VolumeFiles.PoolFolderOrNull("_shared"));
    }

    [Fact]
    public void SharedVolumesSection_IsOptional_Validated_AndBound()
    {
        static ClusterSettingsLoadResult Load(string json) => ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(json));

        Assert.False(Assert.IsType<ClusterSettingsLoaded>(Load("""{ "schemaVersion": 1 }""").Value).Settings.SharedVolumes.Enabled);
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "schemaVersion": 1, "SharedVolumes": { "Enabled": true } }""").Value);
        Assert.True(loaded.Settings.SharedVolumes.Enabled);
        Assert.Empty(loaded.UnknownKeys);
        Assert.IsType<ClusterSettingsInvalid>(Load("""{ "schemaVersion": 1, "SharedVolumes": true }""").Value);
        Assert.IsType<ClusterSettingsInvalid>(Load("""{ "schemaVersion": 1, "SharedVolumes": { "Enabled": "maybe" } }""").Value);
    }

    [Fact]
    public async Task PoolRemove_CountsSharedVolumes_AndIsUnchangedWithoutThem()
    {
        var configPath = ClusterConfigManager.SharedPath(Root);
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        const string config = """{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod" }, { "Name": "test" } ] } }""";
        File.WriteAllText(configPath, config);
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        Directory.CreateDirectory(Path.Combine(Root, "test"));
        Directory.CreateDirectory(Path.Combine(Root, "_shared", "prod", "_o2hb"));
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");

        async Task<(int Code, string Error)> Remove(string pool)
        {
            var error = new StringWriter();
            using var log = new Serilog.LoggerConfiguration().CreateLogger();
            var code = await PoolCommand.RunAsync(["remove", pool], new PoolCommandContext(settingsPath, "hv01", TimeProvider.System, () => true, new FakeHyperVHost(),
                new FakeAclVerifier(), log, new StringWriter(), error, "admin") { QuotaLockTimeout = TimeSpan.FromSeconds(1) });
            return (code, error.ToString());
        }

        var refused = await Remove("prod");
        Assert.Equal(PoolCommand.ExitFailure, refused.Code);
        Assert.Contains("still has shared volumes", refused.Error, StringComparison.Ordinal);
        Assert.Equal(PoolCommand.ExitSuccess, (await Remove("test")).Code);
    }
}
