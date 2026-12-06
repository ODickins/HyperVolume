using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Shared;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;
using static HyperVolume.Agent.Tests.Shared.SharedFixture;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The shared-volume requests (plan 07 D3, D6-D9). Every reply goes through the disclosure check.</summary>
public sealed class SharedVolumeServiceTests : IDisposable
{
    private readonly SharedFixture _f = new();

    public void Dispose() => _f.Dispose();

    private async Task<SharedVolumeAttachedResponse> Attached(string name, VirtualMachine? vm = null) =>
        Assert.IsType<SharedVolumeAttachedResponse>((await _f.Attach(name, vm)).Value);

    // ---- prelude ----

    [Theory]
    [InlineData("PVC-Upper")]
    [InlineData("_o2hb")]
    [InlineData("../escape")]
    public async Task InvalidNames_AreRefused_AndNothingIsCreated(string name)
    {
        await _f.InventoryAsync();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await _f.Create(name)));
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));
    }

    [Fact]
    public async Task NamesOver85Characters_AreRefused()
    {
        await _f.InventoryAsync();
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await _f.Create("p" + new string('a', 85))));
        Assert.IsType<SharedVolumeResponse>((await _f.Create("p" + new string('a', 84))).Value);
    }

    [Fact]
    public async Task NoClusterSettings_RefusesMutatingRequests_First()
    {
        await _f.InventoryAsync();
        _f.ClusterConfig.Current = _f.ClusterConfig.Current with { Source = ClusterConfigSource.None };
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, CodeOf(await _f.Create("pvc-a")));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, CodeOf(await _f.Attach("pvc-a")));
        Assert.Equal(ErrorCode.ClusterConfigUnavailable, CodeOf(await _f.Delete("pvc-a")));
        Assert.Empty(_f.SharedDisks.Calls);
    }

    [Fact]
    public async Task ExpectedStorageId_Mismatch_TouchesNothing_OnEveryRequest()
    {
        await _f.InventoryAsync();
        _f.RootState.Marker = new StorageMarker(Guid.NewGuid(), DateTimeOffset.UnixEpoch, "hv01");
        var other = Guid.NewGuid().ToString();
        var caller = _f.As();
        AgentResponse[] replies =
        [
            await _f.Check(_f.Service.CreateAsync(new CreateSharedVolumeRequest { Name = "pvc-a", SizeBytes = GiB, Slots = 8, ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.AttachAsync(new AttachSharedVolumeRequest { Name = "pvc-a", ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.FormatAsync(new FormatSharedVolumeRequest { Name = "pvc-a", Generation = 1, Action = SharedFormatAction.Renew, ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.DetachAsync(new DetachSharedVolumeRequest { Name = "pvc-a", ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.ResizeAsync(new ResizeSharedVolumeRequest { Name = "pvc-a", SizeBytes = GiB, ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.DeleteAsync(new DeleteSharedVolumeRequest { Name = "pvc-a", ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.GetAsync(new GetSharedVolumeRequest { Name = "pvc-a", ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.GetSizeAsync(new GetSharedVolumeSizeRequest { Name = "pvc-a", ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.GetNodeStatusAsync(new GetSharedNodeStatusRequest { ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.GetClusterRecordAsync(new GetSharedClusterRecordRequest { ExpectedStorageId = other }, caller, default)),
            await _f.Check(_f.Service.PutClusterRecordAsync(new PutSharedClusterRecordRequest { Record = Record(), ExpectedGeneration = 0, ExpectedStorageId = other }, caller, default)),
        ];

        Assert.All(replies, r => Assert.Equal(ErrorCode.StorageIdMismatch, CodeOf(r)));
        Assert.Empty(_f.SharedDisks.Calls);
        Assert.Equal(0, _f.HyperV.VmQueries - 1); // only the inventory's own listing
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));
    }

    // ---- create ----

    [Fact]
    public async Task Create_MakesTheSet_RecordsMembers_AndIsIdempotent()
    {
        await _f.InventoryAsync();
        var created = Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a", GiB + 1)).Value);
        Assert.True(created.Created);
        Assert.Equal(GiB + 1024 * 1024, created.SizeBytes);

        var record = _f.Record("pvc-a")!;
        Assert.Equal(SharedRecordState.Ready, record.State);
        var member = Assert.Single(record.Members);
        Assert.True(SharedVolumeFiles.IsMemberFileName(member));
        Assert.Equal(8, record.Slots);
        Assert.Equal("{SET-pvc-a}", record.VirtualDiskId);
        Assert.False(record.Formatted);

        Assert.False(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a", GiB + 1)).Value).Created);
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(await _f.Create("pvc-a", 2 * GiB)));
        Assert.Single(_f.SharedDisks.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_IsGatedByTheOptIn_AndAttachOfAnExistingVolumeIsNot()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = false });

        var refused = RefusedOf(await _f.Create("pvc-b"));
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, refused.Reason);
        Assert.False(Directory.Exists(_f.Folder("pvc-b")));

        Assert.IsType<SharedVolumeAttachedResponse>((await _f.Attach("pvc-a")).Value);
    }

    [Fact]
    public async Task Create_OnStorageWithoutPersistentReservations_RemovesWhatItMade()
    {
        await _f.InventoryAsync();
        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported("not a CSV (test)");

        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.Create("pvc-a")).Reason);
        Assert.False(File.Exists(_f.DiskPath("pvc-a")));
        Assert.Null(_f.Record("pvc-a"));

        // Every file this create made is gone, and the (then empty) folder it made too: nothing blocks 'pool remove'.
        Assert.False(Directory.Exists(_f.Folder("pvc-a")));
        Assert.Null(SharedVolumeFiles.PoolInUse(_f.Root, Pool));
    }

    [Fact]
    public async Task Create_FolderJobErrorFallsBackToTheVhds_AndOnlyTheVhdsResultDecides()
    {
        await _f.InventoryAsync();

        // Hyper-V refusing a folder argument as a failed job looks like "unsupported": the .vhds is asked, and decides.
        _f.SharedDisks.Validate = path => path.EndsWith(SharedVolumeFiles.DiskFileName, StringComparison.Ordinal)
            ? new SharedStorageSupported()
            : new SharedStorageUnsupported("job error 32768 (test)");
        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        Assert.Equal(["validate pvc-a", "validate disk.vhds"], _f.SharedDisks.Calls.Where(c => c.StartsWith("validate", StringComparison.Ordinal)));

        // The .vhds unsupported: rolled back, whatever the folder said.
        _f.SharedDisks.Validate = path => path.EndsWith(SharedVolumeFiles.DiskFileName, StringComparison.Ordinal)
            ? new SharedStorageUnsupported("no persistent reservations (test)")
            : new SharedStorageSupported();
        _f.SharedDisks.Calls.Clear();
        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-b")).Value).Created); // the folder said supported
        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported("no (test)");
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.Create("pvc-c")).Reason);
        Assert.False(Directory.Exists(_f.Folder("pvc-c")));
    }

    [Fact]
    public async Task Create_ARefusedCreate_LeavesNoFolderBehind_AndTheLimitsComeFirst()
    {
        var small = _f.AddVm("small-1");
        await _f.InventoryAsync();
        Assert.Equal(ErrorCode.QuotaExceeded, CodeOf(await _f.Create("pvc-big", 4 * GiB, small)));
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));

        _f.SharedDisks.CreateError = "VHD Set create failed (test)";
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Create("pvc-a")));
        Assert.True(File.Exists(SharedVolumeFiles.RecordPath(_f.Root, _f.Key("pvc-a")))); // 'creating' is kept for the retry
    }

    [Fact]
    public async Task Create_ARetriedCreateOfAnExistingVolume_AnswersWhileTheOptInIsOff()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = false });

        Assert.False(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        Assert.Equal(ErrorCode.AlreadyExists, CodeOf(await _f.Create("pvc-a", 2 * GiB)));
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.Create("pvc-b")).Reason);
    }

    [Fact]
    public async Task Create_AStatThatCantTell_IsNotReady_AndTouchesNothing()
    {
        await _f.InventoryAsync();
        var failing = new SharedVolumeService(_f.RootState, _f.Inventory, _f.PoolFolders, new PlainPoolFolderCreator(), _f.Listing, _f.SharedDisks, _f.Holders, _f.SharedLocks,
            new Volumes.PoolLocks(), new Pools.PoolQuotaLock(new ListLogger<Pools.PoolQuotaLock>()),
            new Pools.LivePoolSettings(TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterConfig, new ListLogger<Pools.LivePoolSettings>()), _f.VmLocks,
            new Pools.PoolCapacity(_f.DiskSpace, Opt.Of(new Configuration.CapacityOptions()), new Reconciliation.VirtualDiskSizeCache(_f.HyperV)), Opt.Of(new Configuration.CapacityOptions()),
            _f.SharedOptions, _f.ClusterConfig, _f.ClusterSettings, _f.Time, new ListLogger<SharedVolumeService>())
        {
            StatFile = _ => new VolumeFileStatFailed("The semaphore timeout period has expired. (test)", 121),
        };

        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Check(failing.CreateAsync(new CreateSharedVolumeRequest { Name = "pvc-a", SizeBytes = GiB, Slots = 8 }, _f.As(), default))));
        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Check(failing.PutClusterRecordAsync(new PutSharedClusterRecordRequest { Record = Record(), ExpectedGeneration = 0 }, _f.As(), default))));
        Assert.Empty(_f.SharedDisks.Calls);
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));
    }

    [Fact]
    public async Task Create_ValidatesTheFolder_ThenTheVhds_WhenHyperVRefusesAFolder()
    {
        await _f.InventoryAsync();
        _f.SharedDisks.Validate = path => path.EndsWith(SharedVolumeFiles.DiskFileName, StringComparison.Ordinal) ? new SharedStorageSupported() : new HyperVError("folder argument refused (test)");

        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        Assert.Equal(["validate pvc-a", "validate disk.vhds"], _f.SharedDisks.Calls.Where(c => c.StartsWith("validate", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Create_RetryOnCreating_CompletesIt()
    {
        await _f.InventoryAsync();
        _f.SharedDisks.MembersError = "in use (test)";
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Create("pvc-a")));
        Assert.Equal(SharedRecordState.Creating, _f.Record("pvc-a")!.State);
        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Attach("pvc-a")));

        _f.SharedDisks.MembersError = null;
        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a")).Value).Created);
        Assert.Equal(SharedRecordState.Ready, _f.Record("pvc-a")!.State);
        Assert.Single(_f.SharedDisks.Calls, c => c.StartsWith("create", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_MoreThanOneMember_IsLeftCreating()
    {
        await _f.InventoryAsync();
        _f.SharedDisks.ExtraMembers.Add(Path.Combine(_f.Root, "elsewhere", "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"));
        Assert.Equal(ErrorCode.HyperVError, CodeOf(await _f.Create("pvc-a")));
        Assert.Equal(SharedRecordState.Creating, _f.Record("pvc-a")!.State);
    }

    [Fact]
    public async Task Create_CountsSharedUsage_AgainstThePoolLimits()
    {
        var small = _f.AddVm("small-1");
        await _f.InventoryAsync();

        // QuotaGB 3, MaxVolumes 2 (exclusive + shared).
        Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-a", 2 * GiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, CodeOf(await _f.Create("pvc-b", 2 * GiB, small)));
        Assert.IsType<SharedVolumeResponse>((await _f.Create("pvc-b", GiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, CodeOf(await _f.Create("pvc-c", 3 * 1024 * 1024, small)));

        // The heartbeat volume counts against nothing.
        Assert.IsType<SharedVolumeResponse>((await _f.CreateHeartbeat(small)).Value);
    }

    [Fact]
    public async Task Create_InASuspendedPool_IsPoolSuspended()
    {
        _f.Pools.Default.Suspended = true;
        await _f.InventoryAsync();
        Assert.Equal(ErrorCode.PoolSuspended, CodeOf(await _f.Create("pvc-a")));
    }

    // ---- attach ----

    [Fact]
    public async Task Attach_TakesAHolderLease_AndClaimsTheFirstFormat()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");

        var attached = await Attached("pvc-a");
        Assert.False(attached.AlreadyAttached);
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), attached.ControllerVmbusId);
        Assert.Equal(1, attached.ControllerLocation);
        Assert.Equal(GiB, attached.VirtualSizeBytes);
        Assert.Equal(8, attached.Slots);
        Assert.False(attached.Formatted);
        Assert.Equal(new SharedFormatClaim(1, _f.Time.GetUtcNow() + SharedFormatClaims.ClaimLifetime, Ours: true), attached.Claim);
        Assert.IsType<LeaseFound>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);

        var again = await Attached("pvc-a");
        Assert.True(again.AlreadyAttached);
        Assert.Equal(1, again.Claim!.Generation);
    }

    [Fact]
    public async Task Attach_ManyNodes_ShareTheVolume_OnlyTheFirstOwnsTheClaim()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");

        Assert.True((await Attached("pvc-a")).Claim!.Ours);
        var second = await Attached("pvc-a", node2);
        Assert.False(second.Claim!.Ours);
        Assert.Equal(1, second.Claim.Generation);
        Assert.Equal(2, Assert.IsType<HolderLeasesListed>(_f.Holders.List(_f.Key("pvc-a")).Value).Files.Count);
    }

    [Fact]
    public async Task Attach_MissingVolume_IsNotFound_AndTakesNoLease()
    {
        await _f.InventoryAsync();
        Assert.Equal(ErrorCode.NotFound, CodeOf(await _f.Attach("pvc-none")));
        Assert.False(Directory.Exists(_f.Folder("pvc-none")));
    }

    [Fact]
    public async Task Attach_VmSettings_AreCheckedFirst_InOrder()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");

        _f.SharedDisks.CriticalErrorActions[_f.Vm.Id] = VmCriticalErrorAction.Pause;
        Assert.Equal(SharedRefusalReason.VmCriticalErrorPause, RefusedOf(await _f.Attach("pvc-a")).Reason);

        _f.SharedDisks.CriticalErrorActions[_f.Vm.Id] = VmCriticalErrorAction.None;
        _f.HyperV.SetStopAction(_f.Vm.Id, VmAutomaticStopAction.Save);
        Assert.Equal(SharedRefusalReason.VmStopActionSave, RefusedOf(await _f.Attach("pvc-a")).Reason);

        _f.HyperV.SetStopAction(_f.Vm.Id, VmAutomaticStopAction.ShutDown);
        _f.ClusterSettings.Results[_f.Vm.Id] = new ClusterVmSettingsFound(new ClusterVmSettings(ClusterVmSettingsRules.OfflineActionSave, 4, 3000, 2000));
        var cluster = RefusedOf(await _f.Attach("pvc-a"));
        Assert.Equal(SharedRefusalReason.VmClusterSavePath, cluster.Reason);
        Assert.Contains("OfflineAction", cluster.Message, StringComparison.Ordinal);

        _f.ClusterSettings.Results[_f.Vm.Id] = new ClusterSettingsLookupFailed("RPC unavailable (test)");
        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Attach("pvc-a")));

        _f.ClusterSettings.Results[_f.Vm.Id] = new ClusterVmSettingsFound(new ClusterVmSettings(ClusterVmSettingsRules.OfflineActionShutDown, 4, 3000, 2000));
        _f.HyperV.Checkpoints[_f.Vm.Id] = new VmCheckpoints(1, CheckpointType.Standard);
        Assert.Equal(ErrorCode.VmHasCheckpoints, CodeOf(await _f.Attach("pvc-a")));

        Assert.DoesNotContain(_f.SharedDisks.Calls, c => c.StartsWith("attach", StringComparison.Ordinal));
        Assert.IsType<HolderLeasesListed>(_f.Holders.List(_f.Key("pvc-a")).Value);
        Assert.Empty(((HolderLeasesListed)_f.Holders.List(_f.Key("pvc-a")).Value!).Files);

        _f.HyperV.Checkpoints.Remove(_f.Vm.Id);
        Assert.IsType<SharedVolumeAttachedResponse>((await _f.Attach("pvc-a")).Value);
    }

    [Fact]
    public async Task Attach_NoFreeSlot_ReleasesTheLeaseItTook()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.HyperV.LocationsPerController = 1;

        Assert.Equal(ErrorCode.NoFreeSlot, CodeOf(await _f.Attach("pvc-a")));
        Assert.IsType<NoLease>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);
    }

    [Fact]
    public async Task Attach_HyperVFailure_ReleasesTheLease_ButATimeoutKeepsIt()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");

        _f.SharedDisks.AttachError = new HyperVError("job failed at C:\\ClusterStorage\\Volume1 (test)", "job error 32768");
        var failed = Assert.IsType<ErrorResponse>((await _f.Attach("pvc-a")).Value);
        Assert.Equal(ErrorCode.HyperVError, failed.Code);
        Assert.Contains("job error 32768", failed.Message, StringComparison.Ordinal);
        Assert.IsType<NoLease>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);

        _f.SharedDisks.AttachError = HyperVError.Timeout("stuck (test)");
        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Attach("pvc-a")));
        Assert.IsType<LeaseFound>((await _f.Holders.ReadAsync(_f.Key("pvc-a"), _f.Vm.Id, default)).Value);
    }

    [Fact]
    public async Task Attach_UsesTheRecordedSize_WhenHyperVCantReadAnInUseSet()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.SharedDisks.InfoError = "in use on another host (test)";

        var attached = await Attached("pvc-a");
        Assert.Equal(GiB, attached.VirtualSizeBytes);
        Assert.Equal("{SET-pvc-a}", attached.VirtualDiskId);
    }

    [Fact]
    public async Task Attach_SharedAndExclusive_ShareTheVmLock_AndNeverTheSameSlot()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.Create("pvc-b");
        _f.HyperV.AttachDelay = TimeSpan.FromMilliseconds(50);

        var exclusive = new Handlers.VolumeRequestHandler(_f.RootState, _f.Inventory, _f.PoolFolders, _f.HyperV,
            new LeaseStore(_f.RootState, Opt.Of(_f.LeaseOptions), new Hosting.HostIdentity(), _f.Time, new ListLogger<LeaseStore>()),
            _f.VolumeLocks, new PoolLocks(), new Pools.PoolQuotaLock(new ListLogger<Pools.PoolQuotaLock>()),
            new Pools.LivePoolSettings(TestPools.Catalog(_f.Pools, _f.ReconcilerOptions), _f.ClusterConfig, new ListLogger<Pools.LivePoolSettings>()),
            _f.VmLocks, new Pools.PoolCapacity(_f.DiskSpace, Opt.Of(new Configuration.CapacityOptions()), new Reconciliation.VirtualDiskSizeCache(_f.HyperV)),
            Opt.Of(new Configuration.CapacityOptions()), _f.ClusterConfig, _f.Time, new ListLogger<Handlers.VolumeRequestHandler>());
        Assert.IsType<VolumeResponse>((await exclusive.CreateAsync(new CreateVolumeRequest { Name = "pvc-x", SizeBytes = GiB }, _f.As(), default)).Value);

        var replies = await Task.WhenAll(
            _f.Attach("pvc-a"),
            exclusive.AttachAsync(new AttachVolumeRequest { Name = "pvc-x" }, _f.As(), default),
            _f.Attach("pvc-b"));

        var locations = _f.HyperV.Get(_f.Vm.Id).Disks.Select(d => d.ControllerLocation).ToList();
        Assert.Equal(3, locations.Count);
        Assert.Equal(locations.Count, locations.Distinct().Count());
        Assert.All(replies, r => Assert.IsNotType<ErrorResponse>(r.Value));
    }

    // ---- format ----

    [Fact]
    public async Task Format_OnlyTheCurrentClaim_MayAct_AndDoneIsRecorded()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var claim = (await Attached("pvc-a")).Claim!;
        await Attached("pvc-a", node2);

        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await _f.Format("pvc-a", claim.Generation, SharedFormatAction.Renew, vm: node2)));
        var renewed = Assert.IsType<SharedVolumeFormatResponse>((await _f.Format("pvc-a", claim.Generation, SharedFormatAction.Renew, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c")).Value);
        Assert.Equal("0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", renewed.Claim!.Uuid);

        var done = Assert.IsType<SharedVolumeFormatResponse>((await _f.Format("pvc-a", claim.Generation, SharedFormatAction.Done, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c")).Value);
        Assert.True(done.Formatted);
        Assert.True(_f.Record("pvc-a")!.Formatted);

        var mounting = await Attached("pvc-a", node2);
        Assert.True(mounting.Formatted);
        Assert.Equal("0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", mounting.FsUuid);
        Assert.Null(mounting.Claim);
    }

    [Fact]
    public async Task Claims_AreNotVoided_ByHolderLeaseLoss()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var claim = (await Attached("pvc-a")).Claim!;
        await _f.Holders.ReleaseAsync(_f.Key("pvc-a"), _f.Vm.Id, default);

        Assert.IsType<SharedVolumeFormatResponse>((await _f.Format("pvc-a", claim.Generation, SharedFormatAction.Renew)).Value);
    }

    [Fact]
    public async Task AnExpiredClaim_GoesToTheNextAttacher_WithAHigherGeneration()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var first = (await Attached("pvc-a")).Claim!;
        await _f.Format("pvc-a", first.Generation, SharedFormatAction.Renew, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c");

        _f.Time.Advance(TimeSpan.FromMinutes(23));
        var second = (await Attached("pvc-a", node2)).Claim!;
        Assert.True(second.Ours);
        Assert.Equal(first.Generation + 1, second.Generation);
        Assert.Equal("0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", second.PreviousUuid);
        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await _f.Format("pvc-a", first.Generation, SharedFormatAction.Done, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c")));
    }

    // ---- detach / resize / get ----

    [Fact]
    public async Task Detach_RemovesOnlyTheCallersDisk_AndReleasesItsOwnLease()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await Attached("pvc-a");
        await Attached("pvc-a", node2);

        var detached = Assert.IsType<VolumeDetachedResponse>((await _f.Detach("pvc-a")).Value);
        Assert.True(detached.WasAttached);
        Assert.Empty(_f.HyperV.Get(_f.Vm.Id).Disks);
        Assert.Single(_f.HyperV.Get(node2.Id).Disks);
        var holders = Assert.IsType<HolderLeasesListed>(_f.Holders.List(_f.Key("pvc-a")).Value);
        Assert.Equal(node2.Id, Assert.Single(holders.Files).VmId);

        Assert.False(Assert.IsType<VolumeDetachedResponse>((await _f.Detach("pvc-a")).Value).WasAttached);
    }

    [Fact]
    public async Task Resize_NeedsAHolder_GrowsOnly_AndRecordsTheSize()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        Assert.Equal(ErrorCode.VolumeInUse, CodeOf(await _f.Resize("pvc-a", 2 * GiB)));

        await Attached("pvc-a");
        Assert.Equal(ErrorCode.InvalidArgument, CodeOf(await _f.Resize("pvc-a", GiB / 2)));
        Assert.True(Assert.IsType<SharedVolumeResponse>((await _f.Resize("pvc-a", 2 * GiB)).Value).Resized);
        Assert.Equal(2 * GiB, _f.Record("pvc-a")!.SizeBytes);
        Assert.Equal(2 * GiB, Assert.IsType<SharedVolumeSizeResponse>((await _f.GetSize("pvc-a")).Value).SizeBytes);
    }

    [Fact]
    public async Task Resize_Idempotent_StillRaisesTheRecordedSize_ToTheLiveSize()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await Attached("pvc-a");
        _f.SharedDisks.Sizes[_f.DiskPath("pvc-a")] = 2 * GiB; // grown, but the reply was lost before the record

        Assert.False(Assert.IsType<SharedVolumeResponse>((await _f.Resize("pvc-a", 2 * GiB)).Value).Resized);
        Assert.Equal(2 * GiB, _f.Record("pvc-a")!.SizeBytes);
    }

    [Fact]
    public async Task GetSize_ReadsOnlyTheRecord()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var queries = _f.HyperV.VmQueries;
        var calls = _f.SharedDisks.Calls.Count;

        Assert.Equal(GiB, Assert.IsType<SharedVolumeSizeResponse>((await _f.GetSize("pvc-a")).Value).SizeBytes);
        Assert.Equal(queries, _f.HyperV.VmQueries);
        Assert.Equal(calls, _f.SharedDisks.Calls.Count);
        Assert.Equal(ErrorCode.NotFound, CodeOf(await _f.GetSize("pvc-none")));
    }

    [Fact]
    public async Task Get_ReportsHoldersAndTheCallersPlacement()
    {
        var node2 = _f.AddVm("node-2");
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await Attached("pvc-a", node2);

        var info = Assert.IsType<SharedVolumeInfoResponse>((await _f.Get("pvc-a")).Value);
        Assert.False(info.AttachedToCaller);
        Assert.Null(info.Placement);
        Assert.Equal([node2.Id], info.HolderVmIds);

        await Attached("pvc-a");
        info = Assert.IsType<SharedVolumeInfoResponse>((await _f.Get("pvc-a")).Value);
        Assert.True(info.AttachedToCaller);
        Assert.Equal(FakeHyperVHost.ControllerVmbusIdFor(0), info.Placement!.ControllerVmbusId);
        Assert.Equal(2, info.HolderVmIds.Count);
        Assert.Equal(ErrorCode.NotFound, CodeOf(await _f.Get("pvc-none")));
    }

    [Fact]
    public async Task NodeStatus_ReportsSettings_AndTheCallersSharedDisks()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.CreateHeartbeat();
        await Attached("pvc-a");
        Assert.IsType<SharedVolumeAttachedResponse>((await _f.AttachHeartbeat()).Value);
        _f.HyperV.SetStopAction(_f.Vm.Id, VmAutomaticStopAction.ShutDown);

        var status = Assert.IsType<SharedNodeStatusResponse>((await _f.NodeStatus()).Value);
        Assert.Equal(VmCriticalErrorAction.None, status.CriticalErrorAction);
        Assert.Equal(VmStopAction.ShutDown, status.AutomaticStopAction);
        Assert.False(status.Clustered);
        Assert.Equal(2, status.SharedDisks.Count);
        Assert.Contains(status.SharedDisks, d => d.Kind == SharedVolumeKind.O2hb && d.Name is null);
        Assert.Contains(status.SharedDisks, d => d.Name == "pvc-a" && d.SizeBytes == GiB);
    }

    // ---- delete ----

    [Fact]
    public async Task Delete_IsRefusedWhileAnyHolderLeaseFileExists_LiveExpiredOrCorrupt()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await Attached("pvc-a");
        await _f.Detach("pvc-a");

        var lease = Path.Combine(_f.Folder("pvc-a"), SharedVolumeFiles.HolderLeaseFileName(Guid.NewGuid()));
        File.WriteAllText(lease, "{ corrupt");
        Assert.Equal(ErrorCode.VolumeInUse, CodeOf(await _f.Delete("pvc-a")));
        File.Delete(lease);

        // An expired lease of a VM long gone still blocks: only its own host's reconciler or 'shared release-lease' frees it.
        await _f.Holders.TryAcquireAsync(_f.Key("pvc-a"), Guid.NewGuid(), "gone", default);
        _f.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(ErrorCode.VolumeInUse, CodeOf(await _f.Delete("pvc-a")));
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_IsRefusedWhileAVmHereHasIt_InAnyState()
    {
        var off = _f.AddVm("node-off", VmState.Off);
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        await _f.SharedDisks.AttachSharedDiskAsync(off.Id, _f.DiskPath("pvc-a"), default);

        Assert.Equal(ErrorCode.VolumeInUse, CodeOf(await _f.Delete("pvc-a")));
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_RemovesVhdsFirst_ThenMembers_RecordAndFolder()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var log = _f.ServiceLog;

        Assert.True(Assert.IsType<VolumeDeletedResponse>((await _f.Delete("pvc-a")).Value).Deleted);
        Assert.False(Directory.Exists(_f.Folder("pvc-a")));
        var line = Assert.Single(log.Entries, e => e.Message.StartsWith("Deleted shared volume", StringComparison.Ordinal)).Message;
        Assert.True(line.IndexOf(SharedVolumeFiles.DiskFileName, StringComparison.Ordinal) < line.IndexOf("disk_", StringComparison.Ordinal), line);

        // Already gone: still deleted, and the folder is never created.
        Assert.True(Assert.IsType<VolumeDeletedResponse>((await _f.Delete("pvc-a")).Value).Deleted);
        Assert.False(Directory.Exists(_f.Folder("pvc-a")));
    }

    [Fact]
    public async Task Delete_UnexpectedFiles_AreRefused_AndNothingIsDeleted()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        File.WriteAllText(Path.Combine(_f.Folder("pvc-a"), "disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"), "a checkpoint?");

        var refused = RefusedOf(await _f.Delete("pvc-a"));
        Assert.Equal(SharedRefusalReason.SharedVolumeUnexpectedFiles, refused.Reason);
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_HalfDeleted_IsFinished()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        File.Delete(_f.DiskPath("pvc-a"));

        Assert.True(Assert.IsType<VolumeDeletedResponse>((await _f.Delete("pvc-a")).Value).Deleted);
        Assert.False(Directory.Exists(_f.Folder("pvc-a")));
    }

    [Fact]
    public async Task Delete_ListingFailure_IsNotReady()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        _f.HyperV.QueryError = "VMMS down at C:\\ProgramData (test)";

        Assert.Equal(ErrorCode.NotReady, CodeOf(await _f.Delete("pvc-a")));
        Assert.True(File.Exists(_f.DiskPath("pvc-a")));
    }

    [Fact]
    public async Task Delete_TwoHandlersRacing_OnOneFolder_BothSucceed_AndTheFolderIsGone()
    {
        await _f.InventoryAsync();
        await _f.Create("pvc-a");
        var other = _f.NewService(new SharedVolumeLocks());

        var replies = await Task.WhenAll(
            _f.Delete("pvc-a"),
            _f.Check(other.DeleteAsync(new DeleteSharedVolumeRequest { Name = "pvc-a" }, _f.As(), default)));

        Assert.All(replies, r => Assert.True(r.Value is VolumeDeletedResponse { Deleted: true } || CodeOf(r) == ErrorCode.NotReady, r.ToString()));
        Assert.False(File.Exists(_f.DiskPath("pvc-a")));
    }

    // ---- cluster record ----

    private static SharedClusterRecord Record(params SharedClusterNode[] nodes) => new()
    {
        ClusterName = "hvocfs2",
        Port = 7777,
        DeadThreshold = 61,
        IdleTimeoutMs = 60000,
        KeepaliveDelayMs = 2000,
        ReconnectDelayMs = 2000,
        FenceMethod = SharedFenceMethod.Reset,
        Generation = 0,
        NextNodeNumber = nodes.Length,
        Nodes = nodes,
    };

    [Fact]
    public async Task ClusterRecord_CreateGetPut_WithCompareAndSwap()
    {
        await _f.InventoryAsync();
        Assert.Null(Assert.IsType<SharedClusterRecordResponse>((await _f.GetRecord()).Value).Record);

        var created = Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(Record(), 0)).Value).Record!;
        Assert.Equal(1, created.Generation);

        var joined = created with { NextNodeNumber = 1, Nodes = [new SharedClusterNode("node1", "k8s-node-1", _f.Vm.Id, "10.0.0.11", 0)] };
        Assert.Equal(2, Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(joined, 1)).Value).Record!.Generation);
        Assert.Equal(ErrorCode.LeaseConflict, CodeOf(await _f.PutRecord(joined, 1)));

        var stored = Assert.IsType<SharedClusterRecordResponse>((await _f.GetRecord()).Value).Record!;
        Assert.Equal(_f.Vm.Id, Assert.Single(stored.Nodes).VmId);

        var refused = RefusedOf(await _f.PutRecord(stored with { Port = 1 }, 2));
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, refused.Reason);
    }

    [Fact]
    public async Task ClusterRecord_FirstPut_IsRefusedWhileDisabled_ButLaterPutsAreAllowed()
    {
        await _f.InventoryAsync();
        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = false });
        Assert.Equal(SharedRefusalReason.SharedVolumesUnavailable, RefusedOf(await _f.PutRecord(Record(), 0)).Reason);
        Assert.False(Directory.Exists(SharedVolumeFiles.SharedRoot(_f.Root)));

        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = true });
        var created = Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(Record(), 0)).Value).Record!;
        _f.SharedOptions.Set(new Configuration.SharedVolumesOptions { Enabled = false });

        // Setting the heartbeat region needs the heartbeat volume formatted with that UUID.
        var withUuid = created with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" };
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(withUuid, 1)).Reason);
        WriteFormattedHeartbeat("0b5e5c1a-6d3f-4e2b-9a8c-7d6e5f4a3b2c");
        Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(withUuid, 1)).Value);
    }

    [Fact]
    public async Task ClusterRecord_HeartbeatRegionUuid_MustBeTheFormattedHeartbeatVolumesUuid()
    {
        await _f.InventoryAsync();
        var created = Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(Record(), 0)).Value).Record!;

        WriteFormattedHeartbeat(fsUuid: null);
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(created with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 1)).Reason);

        WriteFormattedHeartbeat("1c6f6d2b-7e4f-4f3c-8b9d-8e7f6a5b4c3d");
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(created with { HeartbeatRegionUuid = "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c" }, 1)).Reason);
        Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(created with { HeartbeatRegionUuid = "1c6f6d2b7e4f4f3c8b9d8e7f6a5b4c3d" }, 1)).Value);
    }

    /// <summary>The heartbeat volume's volume.json, formatted with <paramref name="fsUuid"/> (null = not formatted).</summary>
    private void WriteFormattedHeartbeat(string? fsUuid)
    {
        var key = SharedVolumeKey.Heartbeat(Pool);
        Directory.CreateDirectory(SharedVolumeFiles.VolumeFolder(_f.Root, key));
        Assert.Null(SharedFileStore.WriteRecord(SharedVolumeFiles.RecordPath(_f.Root, key), new SharedVolumeRecord
        {
            Pool = Pool, Name = key.Name, Kind = SharedRecordKind.O2hb, SizeBytes = GiB, Members = [], Slots = 1, CreatedUtc = _f.Time.GetUtcNow(),
            AgentVersion = "test", State = SharedRecordState.Ready, Formatted = fsUuid is not null, FsUuid = fsUuid,
        }));
    }

    [Fact]
    public async Task ClusterRecord_ReBind_NeedsApproval_AndTheOldVmWithoutAHeartbeatLease()
    {
        await _f.InventoryAsync();
        var oldVm = Guid.NewGuid();
        var created = Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(Record(), 0)).Value).Record!;
        var stored = created with { NextNodeNumber = 1, Nodes = [new SharedClusterNode("node1", "k8s-node-1", oldVm, "10.0.0.11", 0)] };
        File.WriteAllBytes(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool), SharedFileStore.Serialize(stored with { Generation = 7 }));

        var rebind = stored with { Generation = 7, Nodes = [new SharedClusterNode("node1", "k8s-node-1", _f.Vm.Id, "10.0.0.11", 0)] };
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(rebind, 7)).Reason);

        var approval = new SharedRebindApproval("node1", _f.Time.GetUtcNow().AddHours(1));
        File.WriteAllBytes(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool), SharedFileStore.Serialize(stored with { Generation = 7, RebindApproved = approval }));
        await _f.Holders.TryAcquireAsync(SharedVolumeKey.Heartbeat(Pool), oldVm, "old-node", default);
        Assert.Equal(SharedRefusalReason.ClusterRecordChangeRefused, RefusedOf(await _f.PutRecord(rebind, 7)).Reason);

        await _f.Holders.ReleaseAsync(SharedVolumeKey.Heartbeat(Pool), oldVm, default);
        var rebound = Assert.IsType<SharedClusterRecordResponse>((await _f.PutRecord(rebind, 7)).Value).Record!;
        Assert.Equal(_f.Vm.Id, Assert.Single(rebound.Nodes).VmId);
        Assert.Null(rebound.RebindApproved);
    }

    // ---- disclosure ----

    [Fact]
    public async Task Disclosure_PathLadenFailures_AreGenericOnTheWire_OnEveryNewReply()
    {
        await _f.InventoryAsync();
        var hostText = $"failed at {Path.Combine(_f.Root, SharedVolumeFiles.SharedFolder)} C:\\ClusterStorage\\Volume1 (test)";
        _f.SharedDisks.CreateError = hostText;
        AssertGeneric(await _f.Create("pvc-a"));

        _f.SharedDisks.CreateError = null;
        await _f.Create("pvc-a");
        _f.SharedDisks.AttachError = new HyperVError(hostText, "job error 1");
        AssertGeneric(await _f.Attach("pvc-a"));
        _f.SharedDisks.AttachError = null;
        await Attached("pvc-a");

        _f.SharedDisks.Validate = _ => new SharedStorageUnsupported(hostText);
        AssertGeneric(await _f.Create("pvc-b"));

        _f.HyperV.QueryError = hostText;
        foreach (var reply in new[] { await _f.Attach("pvc-a"), await _f.Detach("pvc-a"), await _f.Get("pvc-a"), await _f.NodeStatus(), await _f.Delete("pvc-a") })
        {
            AssertGeneric(reply);
        }

        _f.HyperV.QueryError = null;
        File.WriteAllText(SharedVolumeFiles.RecordPath(_f.Root, _f.Key("pvc-a")), "{ broken " + hostText);
        foreach (var reply in new[] { await _f.GetSize("pvc-a"), await _f.Get("pvc-a"), await _f.Format("pvc-a", 1, SharedFormatAction.Renew), await _f.Resize("pvc-a", 2 * GiB) })
        {
            AssertGeneric(reply);
        }

        File.WriteAllText(SharedVolumeFiles.ClusterRecordPath(_f.Root, Pool) is var path && Directory.CreateDirectory(Path.GetDirectoryName(path)!) is not null ? path : path, "{ broken " + hostText);
        AssertGeneric(await _f.GetRecord());
        AssertGeneric(await _f.PutRecord(Record(), 0));

        void AssertGeneric(AgentResponse reply)
        {
            var message = reply.Value switch
            {
                ErrorResponse error => error.Message,
                SharedRefusedResponse refused => refused.Message,
                _ => null,
            };
            Assert.NotNull(message);
            Assert.DoesNotContain("(test)", message, StringComparison.Ordinal);
        }
    }
}
