using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// Per-pool <c>Suspended</c>, <c>MaxVolumeGB</c> and <c>MaxVolumes</c>, and the re-read of cluster.json under the pool's
/// quota lock (a <c>pool set</c> applies to the next create or resize, not after the next poll).
/// </summary>
public sealed partial class VolumeRequestHandlerTests
{
    /// <summary>
    /// Writes <c>_config\cluster.json</c> with the "small" override as given. Its hash isn't the applied one ("test"),
    /// so the handler validates and uses it under the quota lock.
    /// </summary>
    private void SharedClusterJson(string smallPool, string defaultPool = """{ "Enabled": true }""")
    {
        Directory.CreateDirectory(_root.Combine("_config"));
        File.WriteAllText(ClusterConfigManager.SharedPath(_root.Path), $$"""
            {
              "schemaVersion": 1,
              "Pools": {
                "Default": {{defaultPool}},
                "Overrides": [ {{smallPool}} ]
              }
            }
            """);
    }

    [Fact]
    public async Task SuspendedPool_RefusesCreateAndResize_ButAttachDetachAndDeleteStillWork()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 100 * MiB, small)).Value);
        SharedClusterJson("""{ "Name": "small", "QuotaGB": 1, "Suspended": true, "VmNamePatterns": [ "small-*" ] }""");

        var create = Assert.IsType<ErrorResponse>((await Create("pvc-b", 100 * MiB, small)).Value);
        var resize = Assert.IsType<ErrorResponse>((await Resize("pvc-a", 200 * MiB, small)).Value);

        Assert.Equal(ErrorCode.PoolSuspended, create.Code);
        Assert.Contains("'small' is suspended", create.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.PoolSuspended, resize.Code);
        Assert.Single(_hyperV.Created);
        Assert.Empty(_hyperV.Resized);

        Assert.IsType<VolumeAttachedResponse>((await Attach("pvc-a", small)).Value);
        Assert.IsType<VolumeDetachedResponse>((await Detach("pvc-a", small)).Value);
        var deleted = await _handler.DeleteAsync(new DeleteVolumeRequest { Name = "pvc-a" }, As(small), CancellationToken.None);
        Assert.True(Assert.IsType<VolumeDeletedResponse>(deleted.Value).Deleted);
    }

    [Fact]
    public async Task SuspendedPool_StillAnswersAnIdempotentCreateRetry()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 100 * MiB, small)).Value);
        SharedClusterJson("""{ "Name": "small", "Suspended": true, "VmNamePatterns": [ "small-*" ] }""");

        var again = Assert.IsType<VolumeResponse>((await Create("pvc-a", 100 * MiB, small)).Value);

        Assert.False(again.Created);
    }

    [Fact]
    public async Task SuspendedDefaultPool_IsReadFromPoolsDefault()
    {
        await Inventory();
        SharedClusterJson("""{ "Name": "small", "VmNamePatterns": [ "small-*" ] }""", """{ "Enabled": true, "Suspended": true }""");

        Assert.Equal(ErrorCode.PoolSuspended, ErrorCodeOf(await Create("pvc-a", GiB)));
    }

    [Fact]
    public async Task MaxVolumeGB_CapsTheSizeOfACreate_AndTheNewSizeOfAResize()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        SharedClusterJson("""{ "Name": "small", "MaxVolumeGB": 1, "VmNamePatterns": [ "small-*" ] }""");

        var tooBig = Assert.IsType<ErrorResponse>((await Create("pvc-a", GiB + MiB, small)).Value);
        Assert.IsType<VolumeResponse>((await Create("pvc-b", GiB, small)).Value);
        var growTooBig = Assert.IsType<ErrorResponse>((await Resize("pvc-b", 2 * GiB, small)).Value);

        Assert.Equal(ErrorCode.QuotaExceeded, tooBig.Code);
        Assert.Contains("per-volume cap", tooBig.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.QuotaExceeded, growTooBig.Code);
        Assert.Empty(_hyperV.Resized);
    }

    [Fact]
    public async Task MaxVolumes_RefusesTheCreateThatWouldExceedIt()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        SharedClusterJson("""{ "Name": "small", "MaxVolumes": 2, "VmNamePatterns": [ "small-*" ] }""");

        Assert.IsType<VolumeResponse>((await Create("pvc-a", 10 * MiB, small)).Value);
        Assert.IsType<VolumeResponse>((await Create("pvc-b", 10 * MiB, small)).Value);
        var third = Assert.IsType<ErrorResponse>((await Create("pvc-c", 10 * MiB, small)).Value);

        Assert.Equal(ErrorCode.QuotaExceeded, third.Code);
        Assert.Contains("already has 2 volumes, its limit of 2", third.Message, StringComparison.Ordinal);
        // Growing an existing volume isn't a new volume.
        Assert.IsType<VolumeResponse>((await Resize("pvc-a", 20 * MiB, small)).Value);
    }

    [Fact]
    public async Task ALoweredLimit_InTheSharedFile_AppliesToTheNextCreate_BeforeThePollAppliesIt()
    {
        // The applied settings (1 GiB quota, no count limit) would allow a second 100 MiB volume; cluster.json, just
        // changed by 'pool set small --max-volumes 1', doesn't, and the handler reads it under the quota lock.
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 600 * MiB, small)).Value);
        SharedClusterJson("""{ "Name": "small", "QuotaGB": 1, "MaxVolumes": 1, "VmNamePatterns": [ "small-*" ] }""");

        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Create("pvc-b", 100 * MiB, small)));
    }

    [Fact]
    public async Task ARaisedQuota_InTheSharedFile_AppliesToTheNextCreate()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 600 * MiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Create("pvc-b", 600 * MiB, small)));

        SharedClusterJson("""{ "Name": "small", "QuotaGB": 2, "VmNamePatterns": [ "small-*" ] }""");

        Assert.IsType<VolumeResponse>((await Create("pvc-b", 600 * MiB, small)).Value);
    }

    [Fact]
    public async Task APoolRemovedFromTheSharedFile_RefusesCreateAndResize_WithNotReady_BeforeThePoll()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Assert.IsType<VolumeResponse>((await Create("pvc-a", 100 * MiB, small)).Value);
        SharedClusterJson("""{ "Name": "other", "VmNamePatterns": [ "other-*" ] }"""); // 'small' removed

        var create = Assert.IsType<ErrorResponse>((await Create("pvc-b", 100 * MiB, small)).Value);
        var resize = Assert.IsType<ErrorResponse>((await Resize("pvc-a", 200 * MiB, small)).Value);

        Assert.Equal(ErrorCode.NotReady, create.Code);
        Assert.Contains("no longer in Pools:Overrides", create.Message, StringComparison.Ordinal);
        Assert.Equal(ErrorCode.NotReady, resize.Code);
        Assert.Single(_hyperV.Created);
    }

    [Fact]
    public async Task APoolRemoved_AndAlreadyApplied_StillRefusesCreate_UntilTheNextReconcile()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory(); // small-1 → 'small' by its name pattern
        _pools.Overrides = []; // the poll applied the removal; no reconcile since (the handler's catalog sees it first)

        var create = Assert.IsType<ErrorResponse>((await Create("pvc-a", 100 * MiB, small)).Value);

        Assert.Equal(ErrorCode.NotReady, create.Code);
        Assert.Contains("no longer in Pools:Overrides", create.Message, StringComparison.Ordinal);
        Assert.Empty(_hyperV.Created);
    }

    [Fact]
    public async Task ATagAssignedVm_WhosePoolWasRemoved_CreatesInItAsAnImplicitPool()
    {
        var tagged = _hyperV.AddVm("tagged-1", VmState.Running, "hypervolume:pool=small");
        await Inventory();
        SharedClusterJson("""{ "Name": "other", "VmNamePatterns": [ "other-*" ] }"""); // 'small' removed, AllowImplicit default true

        Assert.IsType<VolumeResponse>((await Create("pvc-a", 2 * GiB, tagged)).Value); // no 1 GiB quota any more: implicit
    }

    [Fact]
    public async Task AnInvalidSharedFile_FallsBackToTheAppliedSettings_AndNeverFailsTheRequest()
    {
        var small = _hyperV.AddVm("small-1", VmState.Running);
        await Inventory();
        Directory.CreateDirectory(_root.Combine("_config"));
        File.WriteAllText(ClusterConfigManager.SharedPath(_root.Path), """{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "small", "QuotaGB": 0 } ] } }""");

        Assert.IsType<VolumeResponse>((await Create("pvc-a", 600 * MiB, small)).Value);
        Assert.Equal(ErrorCode.QuotaExceeded, ErrorCodeOf(await Create("pvc-b", 600 * MiB, small))); // the applied 1 GiB quota
    }
}

public sealed class LivePoolSettingsTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly FakeClusterConfig _applied = new();
    private readonly ListLogger<LivePoolSettings> _log = new();

    private readonly PoolsOptions _appliedPools = new()
    {
        Default = new DefaultPoolOptions { QuotaGB = 100 },
        Overrides = [new PoolOverrideOptions { Name = "prod", QuotaGB = 50, MaxVolumeGB = 10 }],
    };

    public void Dispose() => _root.Dispose();

    private LivePoolSettings Settings(Func<string, byte[]>? read = null) =>
        new(TestPools.Catalog(_appliedPools), _applied, _log) { ReadFile = read ?? File.ReadAllBytes };

    private byte[] WriteShared(string json)
    {
        Directory.CreateDirectory(_root.Combine("_config"));
        File.WriteAllText(ClusterConfigManager.SharedPath(_root.Path), json);
        return File.ReadAllBytes(ClusterConfigManager.SharedPath(_root.Path));
    }

    /// <summary>How the inventory assigned the caller: a tag for an implicit pool, else a pattern (or the default).</summary>
    private static PoolSource SourceFor(string folder) =>
        folder == PoolNames.DefaultFolder ? PoolSource.Default : folder == "prod" ? PoolSource.Pattern : PoolSource.Tag;

    private PoolInfo Pool(string folder, Func<string, byte[]>? read = null, PoolSource? source = null) =>
        Assert.IsType<PoolInfo>(Settings(read).Describe(_root.Path, folder, source ?? SourceFor(folder)).Value);

    private PoolNoLongerAvailable Gone(string folder, PoolSource? source = null) =>
        Assert.IsType<PoolNoLongerAvailable>(Settings().Describe(_root.Path, folder, source ?? SourceFor(folder)).Value);

    [Fact]
    public void NoSharedFile_UsesTheAppliedSettings()
    {
        var pool = Pool("prod");

        Assert.Equal(50, pool.QuotaGB);
        Assert.Equal(10, pool.MaxVolumeGB);
    }

    [Fact]
    public void ChangedValidFile_IsUsed_ForThisDecisionOnly()
    {
        WriteShared("""{ "schemaVersion": 1, "Pools": { "Default": { "QuotaGB": 7, "Suspended": true }, "Overrides": [ { "Name": "Prod", "QuotaGB": 5, "MaxVolumes": 3 } ] } }""");

        Assert.Equal(new PoolInfo("prod", IsDefault: false, QuotaGB: 5, MaxVolumeGB: null, MaxVolumes: 3), Pool("prod"));
        Assert.Equal(new PoolInfo(PoolNames.DefaultFolder, IsDefault: true, QuotaGB: 7, Suspended: true), Pool(PoolNames.DefaultFolder));
        Assert.Equal(new PoolInfo("other", IsDefault: false, QuotaGB: null), Pool("other"));
    }

    [Fact]
    public void SameHashAsApplied_UsesTheAppliedSettings_WithoutValidating()
    {
        var content = WriteShared("""{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod", "QuotaGB": 5 } ] } }""");
        _applied.Current = _applied.Current with { Hash = ClusterSettingsLoader.HashOf(content) };

        Assert.Equal(50, Pool("prod").QuotaGB);
    }

    [Fact]
    public void InvalidFile_OrAReadFailure_FallsBackToTheAppliedSettings()
    {
        WriteShared("""{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod", "MaxVolumeGB": 0 } ] } }""");

        Assert.Equal(10, Pool("prod").MaxVolumeGB);
        Assert.Equal(10, Pool("prod", _ => throw new IOException("sharing violation (test)")).MaxVolumeGB);
        Assert.All(_log.Entries, e => Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, e.Level));
    }

    [Fact]
    public void ATagAssignedVm_WhosePoolWasRemoved_GetsAnImplicitPool_WhileAllowImplicit()
    {
        // B, fresh file: the override is gone, the VM's tag still names it, AllowImplicit is true.
        WriteShared("""{ "schemaVersion": 1, "Pools": { "AllowImplicit": true, "Overrides": [] } }""");

        Assert.Equal(new PoolInfo("prod", IsDefault: false, QuotaGB: null), Pool("prod", source: PoolSource.Tag));
        Assert.IsType<PoolNoLongerAvailable>(Settings().Describe(_root.Path, "prod", PoolSource.Pattern).Value);
    }

    [Fact]
    public void AfterThePollAppliedTheChange_TheSourceRuleStillHolds_BeforeTheNextReconcile()
    {
        // A + B, applied path: the file on disk IS the applied one (same hash), the override and default are gone, and
        // the inventory still says pattern / default / tag for the old pools.
        var applied = new PoolsOptions { Default = new DefaultPoolOptions { Enabled = false }, AllowImplicit = true, Overrides = [] };
        var content = WriteShared("""{ "schemaVersion": 1, "Pools": { "Default": { "Enabled": false }, "Overrides": [] } }""");
        _applied.Current = _applied.Current with { Hash = ClusterSettingsLoader.HashOf(content) };
        var settings = new LivePoolSettings(TestPools.Catalog(applied), _applied, _log);

        Assert.Contains("no longer in Pools:Overrides", Assert.IsType<PoolNoLongerAvailable>(settings.Describe(_root.Path, "prod", PoolSource.Pattern).Value).Reason, StringComparison.Ordinal);
        Assert.Contains("default pool is disabled", Assert.IsType<PoolNoLongerAvailable>(settings.Describe(_root.Path, PoolNames.DefaultFolder, PoolSource.Default).Value).Reason, StringComparison.Ordinal);
        Assert.Equal(new PoolInfo("prod", IsDefault: false, QuotaGB: null), Assert.IsType<PoolInfo>(settings.Describe(_root.Path, "prod", PoolSource.Tag).Value));

        var strict = new LivePoolSettings(TestPools.Catalog(new PoolsOptions { AllowImplicit = false, Overrides = [] }), _applied, _log);
        Assert.IsType<PoolNoLongerAvailable>(strict.Describe(_root.Path, "prod", PoolSource.Tag).Value);
    }

    [Fact]
    public void AByteOrderMark_InTheSharedFile_IsAccepted()
    {
        Directory.CreateDirectory(_root.Combine("_config"));
        File.WriteAllText(ClusterConfigManager.SharedPath(_root.Path), """{ "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod", "QuotaGB": 5 } ] } }""",
            new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        Assert.Equal(5, Pool("prod").QuotaGB);
    }

    [Fact]
    public void ARepeatedKey_IsInvalid_AndFallsBack()
    {
        WriteShared("""{ "schemaVersion": 1, "schemaVersion": 1, "Pools": { "Overrides": [ { "Name": "prod", "QuotaGB": 5 } ] } }""");

        Assert.Equal(50, Pool("prod").QuotaGB);
    }

    [Fact]
    public void AnythingUnexpected_FallsBackWithAWarning_NeverThrows()
    {
        Assert.Equal(50, Pool("prod", _ => throw new InvalidOperationException("boom (test)")).QuotaGB);
        Assert.Contains(_log.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
    }

    [Fact]
    public void ARemovedOverride_IsNoLongerAvailable_UntilTheVmIsReassigned()
    {
        WriteShared("""{ "schemaVersion": 1, "Pools": { "Overrides": [] } }""");

        Assert.Contains("is no longer in Pools:Overrides", Gone("prod").Reason, StringComparison.Ordinal);
        Assert.Equal(new PoolInfo("other", IsDefault: false, QuotaGB: null), Pool("other")); // implicit pools are still fine
    }

    [Fact]
    public void ADisabledDefaultPool_IsNoLongerAvailable()
    {
        WriteShared("""{ "schemaVersion": 1, "Pools": { "Default": { "Enabled": false } } }""");

        Assert.Contains("default pool is disabled", Gone(PoolNames.DefaultFolder).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AnImplicitPool_AfterAllowImplicitIsTurnedOff_IsNoLongerAvailable()
    {
        WriteShared("""{ "schemaVersion": 1, "Pools": { "AllowImplicit": false, "Overrides": [ { "Name": "prod" } ] } }""");

        Assert.Contains("Pools:AllowImplicit is false", Gone("other").Reason, StringComparison.Ordinal);
        Assert.Null(Pool("prod").QuotaGB);
    }
}
