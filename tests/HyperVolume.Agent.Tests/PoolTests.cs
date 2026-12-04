using System.Security.AccessControl;
using System.Security.Principal;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

public class PoolAssignmentTests
{
    private static PoolsOptions ProdOverride(bool allowImplicit = true, bool defaultEnabled = true) => new()
    {
        AllowImplicit = allowImplicit,
        Default = new DefaultPoolOptions { Enabled = defaultEnabled, QuotaGB = 500 },
        Overrides =
        [
            new PoolOverrideOptions { Name = "Prod-K3s", QuotaGB = 2000, VmNamePatterns = ["prod-k3s-*"] },
            new PoolOverrideOptions { Name = "_staging", VmNamePatterns = ["stg-*", "prod-k3s-9"] },
        ],
    };

    private static PoolAssigned Assigned(PoolAssignment assignment) => Assert.IsType<PoolAssigned>(assignment.Value);

    private static PoolRefused Refused(PoolAssignment assignment) => Assert.IsType<PoolRefused>(assignment.Value);

    [Fact]
    public void NoTagNoPattern_GoesToDefaultPool()
    {
        var assigned = Assigned(TestPools.Catalog(ProdOverride()).Assign("random-vm", null));

        Assert.Equal(PoolSource.Default, assigned.Source);
        Assert.Equal(PoolNames.DefaultFolder, assigned.Pool.Name);
        Assert.True(assigned.Pool.IsDefault);
        Assert.Equal(500, assigned.Pool.QuotaGB);
    }

    [Fact]
    public void Pattern_BeatsDefault_FirstMatchingOverrideWins()
    {
        var catalog = TestPools.Catalog(ProdOverride());

        var prod = Assigned(catalog.Assign("PROD-K3S-node-1", null));
        var overlap = Assigned(catalog.Assign("prod-k3s-9", null));

        Assert.Equal(PoolSource.Pattern, prod.Source);
        Assert.Equal(new PoolInfo("prod-k3s", false, 2000), prod.Pool);
        Assert.Equal("prod-k3s", overlap.Pool.Name);
    }

    [Fact]
    public void Tag_BeatsPattern()
    {
        var assigned = Assigned(TestPools.Catalog(ProdOverride()).Assign("prod-k3s-node-1", "Owner: platform team\nhypervolume:pool=staging"));

        Assert.Equal(PoolSource.Tag, assigned.Source);
        Assert.Equal(new PoolInfo("staging", false, null), assigned.Pool);
    }

    [Theory]
    [InlineData("hypervolume:pool=team-a")]
    [InlineData("HyperVolume:Pool=Team-A")]
    [InlineData("first line\r\n  hypervolume:pool=team-a  trailing words")]
    [InlineData("hypervolume:pool=team-a hypervolume:pool=TEAM-A hypervolume:pool=_team-a")]
    public void Tag_IsFoundAnywhere_KeyIsCaseInsensitive(string notes)
    {
        Assert.Equal("team-a", Assigned(TestPools.Catalog().Assign("vm", notes)).Pool.Name);
    }

    [Theory]
    [InlineData("xhypervolume:pool=team-a")]
    [InlineData("hypervolume:pools=team-a")]
    [InlineData("hypervolume: pool=team-a")]
    public void NotATag_IsIgnored(string notes)
    {
        Assert.Equal(PoolSource.Default, Assigned(TestPools.Catalog().Assign("vm", notes)).Source);
    }

    [Fact]
    public void TagOfDefault_IsAnOrdinaryPoolNamedDefault_NotTheDefaultPool()
    {
        var assigned = Assigned(TestPools.Catalog().Assign("vm", "hypervolume:pool=_default"));

        Assert.Equal("default", assigned.Pool.Name);
        Assert.False(assigned.Pool.IsDefault);
        Assert.Equal(PoolSource.Tag, assigned.Source);
    }

    [Fact]
    public void ConflictingTags_AreRefused()
    {
        var refused = Refused(TestPools.Catalog(ProdOverride()).Assign("prod-k3s-node-1", "hypervolume:pool=a\nhypervolume:pool=b"));

        Assert.Equal(PoolRefusalReason.ConflictingTags, refused.Reason);
        Assert.Contains("'a'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'b'", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidAndInvalidTag_AreConflicting()
    {
        Assert.Equal(PoolRefusalReason.ConflictingTags, Refused(TestPools.Catalog().Assign("vm", "hypervolume:pool=a hypervolume:pool=a_b")).Reason);
    }

    [Theory]
    [InlineData("hypervolume:pool=bad_name")]
    [InlineData("hypervolume:pool=")]
    [InlineData("hypervolume:pool=___")]
    [InlineData("hypervolume:pool=con")]
    public void InvalidTag_IsRefused_WithNoFallbackToPatternOrDefault(string notes)
    {
        var refused = Refused(TestPools.Catalog(ProdOverride()).Assign("prod-k3s-node-1", notes));

        Assert.Equal(PoolRefusalReason.InvalidPoolName, refused.Reason);
    }

    [Fact]
    public void DefaultDisabled_AndNoMatch_IsRefused()
    {
        var refused = Refused(TestPools.Catalog(ProdOverride(defaultEnabled: false)).Assign("random-vm", null));

        Assert.Equal(PoolRefusalReason.NoPool, refused.Reason);
    }

    [Fact]
    public void AllowImplicitFalse_UnknownTag_IsRefused_KnownTagWorks()
    {
        var catalog = TestPools.Catalog(ProdOverride(allowImplicit: false));

        Assert.Equal(PoolRefusalReason.PoolNotAllowed, Refused(catalog.Assign("vm", "hypervolume:pool=team-a")).Reason);
        Assert.Equal(2000, Assigned(catalog.Assign("vm", "hypervolume:pool=PROD-K3S")).Pool.QuotaGB);
    }

    [Fact]
    public void AllowedVmNamePatterns_GateComesFirst()
    {
        var catalog = TestPools.Catalog(ProdOverride(), new ReconcilerOptions { AllowedVmNamePatterns = ["k8s-*"] });

        Assert.Equal(PoolRefusalReason.VmNotAllowed, Refused(catalog.Assign("sql-01", "hypervolume:pool=team-a")).Reason);
        Assert.IsType<PoolAssigned>(catalog.Assign("k8s-node-1", null).Value);
    }

    [Fact]
    public void DefaultSettings_PutEveryVmInTheDefaultPool()
    {
        var assigned = Assigned(TestPools.Catalog(ClusterSettings.Defaults().Pools, ClusterSettings.Defaults().Reconciler).Assign("any-vm", "some notes"));

        Assert.Equal(PoolNames.DefaultFolder, assigned.Pool.Name);
        Assert.Null(assigned.Pool.QuotaGB);
    }

    [Theory]
    [InlineData(true, 63)]
    [InlineData(false, 8)] // "_default" and "prod-k3s" are both 8
    public void LongestPoolFolder_DependsOnImplicitPools(bool allowImplicit, int expected)
    {
        Assert.Equal(expected, TestPools.Catalog(ProdOverride(allowImplicit)).LongestPoolFolderLength);
    }
}

public sealed class PoolFoldersTests : IDisposable
{
    private readonly TempDirectory _root = new();
    private readonly PlainPoolFolderCreator _creator = new();
    private readonly ListLogger<PoolFolders> _log = new();

    public void Dispose() => _root.Dispose();

    private PoolFolders Folders(bool available) => new(new FakeRootState(_root.Path, available), _creator, TestKeys.Store(), _log);

    [Fact]
    public void Created_OnFirstUse_WhenRootAvailableAndMarked()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        var folders = Folders(available: true);

        var first = Assert.IsType<PoolFolderReady>(folders.Ensure(new PoolInfo("team-a", false, null)).Value);
        var second = Assert.IsType<PoolFolderReady>(folders.Ensure(new PoolInfo("team-a", false, null)).Value);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(_root.Combine("team-a"), first.Path);
        Assert.Single(_creator.Created);
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Created pool folder", StringComparison.Ordinal));
    }

    [Fact]
    public void NeverCreated_WhileRootUnavailable()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");

        Assert.IsType<PoolFolderUnavailable>(Folders(available: false).Ensure(PoolInfo.Default(null)).Value);
        Assert.False(Directory.Exists(_root.Combine(PoolNames.DefaultFolder)));
    }

    [Fact]
    public void NeverCreated_WhenMarkerVanished()
    {
        Assert.IsType<PoolFolderUnavailable>(Folders(available: true).Ensure(PoolInfo.Default(null)).Value);
        Assert.Empty(_creator.Created);
    }

    [Fact]
    public void RestrictedAcl_IsSystemAndAdministratorsOnly_WithoutInheritance()
    {
        var security = RestrictedPoolFolderCreator.BuildSecurity();

        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.Equal(2, rules.Count);
        Assert.All(rules, r =>
        {
            Assert.Equal(AccessControlType.Allow, r.AccessControlType);
            Assert.Equal(FileSystemRights.FullControl, r.FileSystemRights);
        });
        Assert.Equal(
            new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid }.Select(s => new SecurityIdentifier(s, null)).OrderBy(s => s.Value),
            rules.Select(r => (SecurityIdentifier)r.IdentityReference).OrderBy(s => s.Value));
    }

    private PoolFolders CountingFolders(FakeRootState root, Action onCheck) => new(root, _creator, TestKeys.Store(), _log)
    {
        DirectoryExists = path =>
        {
            onCheck();
            return Directory.Exists(path);
        },
    };

    [Fact]
    public void EnsureSeen_StatsOnlyUntilTheFolderHasBeenSeen()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        var checks = 0;
        var folders = CountingFolders(new FakeRootState(_root.Path), () => checks++);
        var pool = new PoolInfo("team-a", false, null);

        Assert.True(Assert.IsType<PoolFolderReady>(folders.EnsureSeen(pool).Value).Created);
        Assert.False(Assert.IsType<PoolFolderReady>(folders.EnsureSeen(pool).Value).Created);
        Assert.Equal(_root.Combine("team-a"), Assert.IsType<PoolFolderReady>(folders.EnsureSeen(pool).Value).Path);
        Assert.Equal(1, checks);

        folders.Ensure(pool); // everything else still checks every time
        Assert.Equal(2, checks);
    }

    [Fact]
    public void EnsureSeen_KeepsTheCreationRule_AndStopsWhileTheRootIsUnavailable()
    {
        var checks = 0;
        var root = new FakeRootState(_root.Path);
        var folders = CountingFolders(root, () => checks++);
        var pool = new PoolInfo("team-a", false, null);

        // No marker: nothing created, and nothing remembered.
        Assert.IsType<PoolFolderUnavailable>(folders.EnsureSeen(pool).Value);
        Assert.False(Directory.Exists(_root.Combine("team-a")));

        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        Assert.True(Assert.IsType<PoolFolderReady>(folders.EnsureSeen(pool).Value).Created);

        root.Available = false;
        var before = checks;
        Assert.IsType<PoolFolderUnavailable>(folders.EnsureSeen(pool).Value);
        Assert.Equal(before, checks);
    }

    [Fact]
    public void Handshake_StatsThePoolFolderOnlyOnce()
    {
        File.WriteAllText(VhdRootMarker.PathFor(_root.Path), "");
        var checks = 0;
        var root = new FakeRootState(_root.Path);
        var folders = CountingFolders(root, () => checks++);
        var pool = new PoolInfo("team-a", false, null);
        var vmId = Guid.NewGuid();
        var inventory = new VolumeInventory();
        inventory.Publish(new VolumeInventorySnapshot(DateTimeOffset.UnixEpoch, _root.Path, [], new Dictionary<string, PoolUsage>(),
            new Dictionary<Guid, VmSnapshot> { [vmId] = new(vmId, "node-1", HyperV.VmState.Running, new PoolAssigned(pool, PoolSource.Tag), new HyperV.ScsiSlotUsage(1, 0), HyperV.VmCheckpoints.None) }));
        var handshake = new Handlers.HandshakeHandler(root, inventory, folders, new Hosting.HostIdentity(), TestCluster.Configured, new FakeHostSync());
        var caller = new Handlers.CallerContext(vmId, pool.Name);

        for (var i = 0; i < 5; i++)
        {
            Assert.True(Assert.IsType<HandshakeResponse>(handshake.Handle(new HandshakeRequest(), caller).Value).InventoryReady);
        }

        Assert.Equal(1, checks);
        Assert.True(Directory.Exists(_root.Combine("team-a")));
    }
}

public class PoolQuotaTests
{
    private const long GB = PoolQuota.BytesPerGB;

    private static VolumeInventory InventoryWith(params PoolUsage[] pools)
    {
        var inventory = new VolumeInventory();
        inventory.Publish(new VolumeInventorySnapshot(DateTimeOffset.UnixEpoch, @"C:\root", [], pools.ToDictionary(p => p.Pool), new Dictionary<Guid, VmSnapshot>()));
        return inventory;
    }

    [Theory]
    [InlineData(100 * GB, 60 * GB, 40 * GB, 0L)]
    [InlineData(100 * GB, 0L, 1L, 100 * GB - 1)]
    [InlineData(100 * GB, 0L, 0L, 100 * GB)]
    public void Check_WithinQuota_ReportsRemaining(long quota, long used, long requested, long remaining)
    {
        Assert.Equal(remaining, Assert.IsType<AllocationAllowed>(PoolQuota.Check(quota, used, requested).Value).RemainingBytes);
    }

    [Theory]
    [InlineData(100 * GB, 60 * GB, 40 * GB + 1)]
    [InlineData(100 * GB, 120 * GB, 0L)]
    public void Check_OverQuota_IsExceeded(long quota, long used, long requested)
    {
        var exceeded = Assert.IsType<QuotaExceeded>(PoolQuota.Check(quota, used, requested).Value);

        Assert.Equal((quota, used, requested), (exceeded.QuotaBytes, exceeded.UsedBytes, exceeded.RequestedBytes));
    }

    [Fact]
    public void UnlimitedPool_AlwaysAllows_EvenWithoutInventory()
    {
        var allowed = Assert.IsType<AllocationAllowed>(new PoolQuota(new VolumeInventory()).CanAllocate(new PoolInfo("a", false, null), long.MaxValue).Value);

        Assert.Null(allowed.RemainingBytes);
    }

    [Fact]
    public void LimitedPool_UsesVirtualSizeFromInventory()
    {
        var quota = new PoolQuota(InventoryWith(new PoolUsage("a", 2, 15 * GB, 1 * GB, 0)));
        var pool = new PoolInfo("a", false, 20);

        Assert.Equal(1 * GB, Assert.IsType<AllocationAllowed>(quota.CanAllocate(pool, 4 * GB).Value).RemainingBytes);
        Assert.IsType<QuotaExceeded>(quota.CanAllocate(pool, 5 * GB + 1).Value);
    }

    [Fact]
    public void LimitedPool_WithNoUsageYet_CountsAsEmpty()
    {
        var quota = new PoolQuota(InventoryWith());

        Assert.IsType<AllocationAllowed>(quota.CanAllocate(new PoolInfo("new-pool", false, 1), GB).Value);
    }

    [Fact]
    public void LimitedPool_WithUnknownSizesOrNoInventory_IsUnknown()
    {
        var pool = new PoolInfo("a", false, 20);

        Assert.IsType<QuotaUsageUnknown>(new PoolQuota(new VolumeInventory()).CanAllocate(pool, 1).Value);
        Assert.IsType<QuotaUsageUnknown>(new PoolQuota(InventoryWith(new PoolUsage("a", 1, 0, 0, 1))).CanAllocate(pool, 1).Value);
    }

    [Fact]
    public void NegativeSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PoolQuota(new VolumeInventory()).CanAllocate(new PoolInfo("a", false, null), -1));
    }
}
