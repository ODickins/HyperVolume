using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

public sealed class LeaseStoreTests : IDisposable
{
    private static readonly LeasesOptions Options = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private static readonly HostIdentity Host = new();

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _store;
    private readonly VolumeKey _volume = new("_default", "pvc-0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a");
    private readonly Guid _vmA = Guid.NewGuid();
    private readonly Guid _vmB = Guid.NewGuid();

    public LeaseStoreTests()
    {
        _rootState = new FakeRootState(_root.Path);
        Directory.CreateDirectory(_root.Combine(_volume.Pool));
        _store = CreateStore(_time);
    }

    public void Dispose() => _root.Dispose();

    private LeaseStore CreateStore(TimeProvider time) => new(_rootState, Opt.Of(Options), Host, time, new ListLogger<LeaseStore>());

    private string LeasePath => VolumeFiles.LeasePath(_root.Path, _volume);

    private Task<LeaseAcquireResult> Acquire(Guid vm, string name = "vm") => _store.TryAcquireAsync(_volume, vm, name, CancellationToken.None);

    [Fact]
    public async Task Acquire_WhenFree_CreatesLeaseFile()
    {
        var result = await Acquire(_vmA, "node-1");

        var acquired = Assert.IsType<LeaseAcquired>(result.Value);
        Assert.Equal(AcquireKind.Created, acquired.Kind);
        Assert.Equal(_vmA, acquired.Lease.OwnerVmId);
        Assert.Equal("node-1", acquired.Lease.OwnerVmName);
        Assert.Equal(Host.HostName, acquired.Lease.HostName);
        Assert.Equal(1, acquired.Lease.Generation);
        Assert.Equal(_time.GetUtcNow(), acquired.Lease.AcquiredUtc);
        Assert.Equal(_time.GetUtcNow() + Options.Ttl, acquired.Lease.ExpiresUtc);
        Assert.Equal(AgentInfo.Version, acquired.Lease.AgentVersion);

        using var json = JsonDocument.Parse(File.ReadAllText(LeasePath));
        Assert.Equal(_volume.Name, json.RootElement.GetProperty("volumeId").GetString());
        Assert.Equal(_volume.Pool, json.RootElement.GetProperty("pool").GetString());
        Assert.Equal(_vmA, json.RootElement.GetProperty("ownerVmId").GetGuid());
        foreach (var field in new[] { "ownerVmName", "hostName", "acquiredUtc", "renewedUtc", "expiresUtc", "generation", "agentVersion" })
        {
            Assert.True(json.RootElement.TryGetProperty(field, out _), field);
        }
    }

    [Fact]
    public async Task Acquire_WhenAlreadyOwned_RenewsWithoutNewGeneration()
    {
        await Acquire(_vmA);
        _time.Advance(TimeSpan.FromSeconds(60));

        var acquired = Assert.IsType<LeaseAcquired>((await Acquire(_vmA)).Value);

        Assert.Equal(AcquireKind.AlreadyOwned, acquired.Kind);
        Assert.Equal(1, acquired.Lease.Generation);
        Assert.Equal(_time.GetUtcNow() + Options.Ttl, acquired.Lease.ExpiresUtc);
    }

    [Fact]
    public async Task Renew_ByOwner_ExtendsExpiry()
    {
        await Acquire(_vmA);
        _time.Advance(TimeSpan.FromSeconds(40));

        var renewed = Assert.IsType<LeaseRenewed>((await _store.RenewAsync(_volume, _vmA, CancellationToken.None)).Value);

        Assert.Equal(_time.GetUtcNow(), renewed.Lease.RenewedUtc);
        Assert.Equal(_time.GetUtcNow() + Options.Ttl, renewed.Lease.ExpiresUtc);
        Assert.Equal(1, renewed.Lease.Generation);
    }

    [Fact]
    public async Task Renew_ByNonOwner_IsRefused()
    {
        await Acquire(_vmA);

        var result = await _store.RenewAsync(_volume, _vmB, CancellationToken.None);

        Assert.Equal(_vmA, Assert.IsType<LeaseHeldByOther>(result.Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task Renew_WithNoLease_IsNoLease()
    {
        Assert.IsType<NoLease>((await _store.RenewAsync(_volume, _vmA, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task Acquire_ByNonOwner_WhileLive_ReturnsHolderAndExpiry()
    {
        var first = Assert.IsType<LeaseAcquired>((await Acquire(_vmA, "node-1")).Value);
        _time.Advance(TimeSpan.FromSeconds(119));

        var held = Assert.IsType<LeaseHeldByOther>((await Acquire(_vmB)).Value);

        Assert.Equal(_vmA, held.Lease.OwnerVmId);
        Assert.Equal("node-1", held.Lease.OwnerVmName);
        Assert.Equal(first.Lease.ExpiresUtc, held.Lease.ExpiresUtc);
    }

    [Fact]
    public async Task Acquire_AfterExpiry_TakesOverAndIncrementsGeneration()
    {
        await Acquire(_vmA);
        _time.Advance(Options.Ttl);

        var acquired = Assert.IsType<LeaseAcquired>((await Acquire(_vmB, "node-2")).Value);

        Assert.Equal(AcquireKind.TookOverExpired, acquired.Kind);
        Assert.Equal(_vmB, acquired.Lease.OwnerVmId);
        Assert.Equal(2, acquired.Lease.Generation);
        Assert.Equal(_vmA, acquired.Previous!.OwnerVmId);
        Assert.Equal(_time.GetUtcNow(), acquired.Lease.AcquiredUtc);
    }

    [Fact]
    public async Task Release_ByOwner_DeletesFile()
    {
        await Acquire(_vmA);

        var released = Assert.IsType<LeaseReleased>((await _store.ReleaseAsync(_volume, _vmA, CancellationToken.None)).Value);

        Assert.Equal(_vmA, released.Previous!.OwnerVmId);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task Release_ByNonOwner_WhileLive_IsRefused()
    {
        await Acquire(_vmA);

        Assert.IsType<LeaseHeldByOther>((await _store.ReleaseAsync(_volume, _vmB, CancellationToken.None)).Value);
        Assert.True(File.Exists(LeasePath));
    }

    [Fact]
    public async Task Release_ByAnyone_AfterExpiry_DeletesFile()
    {
        await Acquire(_vmA);
        _time.Advance(Options.Ttl);

        Assert.IsType<LeaseReleased>((await _store.ReleaseAsync(_volume, Guid.Empty, CancellationToken.None)).Value);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task Release_WithNoLease_IsNoLease()
    {
        Assert.IsType<NoLease>((await _store.ReleaseAsync(_volume, _vmA, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task Read_ReturnsLeaseOrNoLease()
    {
        Assert.IsType<NoLease>((await _store.ReadAsync(_volume, CancellationToken.None)).Value);
        await Acquire(_vmA);

        Assert.Equal(_vmA, Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value).Lease.OwnerVmId);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"pool":"_default","volumeId":"some-other-volume","ownerVmId":"00000000-0000-0000-0000-000000000002","ownerVmName":"x","hostName":"h","acquiredUtc":"2026-01-01T00:00:00Z","renewedUtc":"2026-01-01T00:00:00Z","expiresUtc":"2026-01-01T00:00:00Z","generation":1,"agentVersion":"0"}""")]
    public async Task CorruptLease_IsHeldUntilLastWritePlusTtl(string content)
    {
        File.WriteAllText(LeasePath, content);
        var lastWrite = _time.GetUtcNow().AddSeconds(-10);
        File.SetLastWriteTimeUtc(LeasePath, lastWrite.UtcDateTime);

        var held = Assert.IsType<LeaseCorrupt>((await Acquire(_vmB)).Value);
        Assert.Equal(lastWrite + Options.Ttl, held.HeldUntilUtc);
        Assert.IsType<LeaseCorrupt>((await _store.ReleaseAsync(_volume, _vmB, CancellationToken.None)).Value);
        Assert.IsType<LeaseCorrupt>((await _store.RenewAsync(_volume, _vmB, CancellationToken.None)).Value);
        Assert.True(File.Exists(LeasePath));

        _time.Advance(Options.Ttl - TimeSpan.FromSeconds(10));

        var acquired = Assert.IsType<LeaseAcquired>((await Acquire(_vmB)).Value);
        Assert.Equal(AcquireKind.TookOverCorrupt, acquired.Kind);
        Assert.Equal(_vmB, Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value).Lease.OwnerVmId);
    }

    [WindowsFileRaceFact("CreateNew with FileShare.None to create and lock the lease file in one step")]
    public async Task ConcurrentAcquirers_ExactlyOneWins()
    {
        // On Linux a racer opens the creator's new, still empty file before the creator's flock and takes a shared lock,
        // so the creator's lock fails, the empty file reads as a corrupt lease and nobody wins. On Windows and the CSV
        // the file is created already locked, which is what the store relies on.
        for (var round = 0; round < 20; round++)
        {
            var volume = new VolumeKey("_default", $"race-{round}");
            var stores = Enumerable.Range(0, 8).Select(_ => CreateStore(TimeProvider.System)).ToArray();
            var vms = stores.Select(_ => Guid.NewGuid()).ToArray();
            using var start = new ManualResetEventSlim();

            var tasks = stores.Select((store, i) => Task.Run(async () =>
            {
                start.Wait();
                return await store.TryAcquireAsync(volume, vms[i], $"vm{i}", CancellationToken.None);
            })).ToArray();
            start.Set();
            var results = await Task.WhenAll(tasks);

            var winners = results.Where(r => r.Value is LeaseAcquired).Select(r => ((LeaseAcquired)r.Value!).Lease.OwnerVmId).ToList();
            var winner = Assert.Single(winners);
            Assert.All(results.Where(r => r.Value is not LeaseAcquired), r =>
                Assert.True(r.Value is LeaseHeldByOther { Lease.OwnerVmId: var owner } ? owner == winner : r.Value is LeaseContended));

            var onDisk = Assert.IsType<LeaseFound>((await stores[0].ReadAsync(volume, CancellationToken.None)).Value);
            Assert.Equal(winner, onDisk.Lease.OwnerVmId);
        }
    }

    [Fact]
    public async Task LockedFile_IsReportedAsContended()
    {
        await Acquire(_vmA);

        using (new FileStream(LeasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var result = await Acquire(_vmB);

            Assert.IsType<LeaseContended>(result.Value);
        }
    }

    [Fact]
    public async Task Read_SharesTheFileWithAnotherReader()
    {
        // Test cluster, 2026-12-15: two hosts reading the same lease each cycle collided, because a read opened the file
        // exclusively; the owner logged "contended" every minute or two. A read now shares with other readers.
        await Acquire(_vmA);

        using (new FileStream(LeasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(_vmA, Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value).Lease.OwnerVmId);
            Assert.IsType<LeaseFound>(LeaseStore.Inspect(LeasePath, _volume, Options.Ttl).Value);
        }
    }

    [Fact]
    public async Task Read_OfAMissingFile_IsNoLease()
    {
        Assert.IsType<NoLease>((await _store.ReadAsync(_volume, CancellationToken.None)).Value);
    }

    [WindowsFileRaceFact("a sharing violation (error 32) for a file another handle holds with FileShare.None")]
    public async Task ContendedRead_IsRetriedForSeconds_NotAFractionOfOne()
    {
        // The first budget (5 attempts, 0.25-0.75 s in all) was too short for a busy CSV.
        await Acquire(_vmA);
        var holder = new FileStream(LeasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.2));
            await holder.DisposeAsync();
        });

        Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value);
    }

    [WindowsFileRaceFact("a sharing violation (error 32) for a file another handle holds with FileShare.None")]
    public async Task ContendedRead_StopsPromptlyWhenCancelled()
    {
        await Acquire(_vmA);
        using var holder = new FileStream(LeasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var started = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.ReadAsync(_volume, cancel.Token));
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(1.5), $"took {started.Elapsed}");
    }

    [Fact]
    public void RetryDelays_AddUpToAFewSeconds()
    {
        for (var attempt = 1; attempt < LeaseStore.MaxAttempts; attempt++)
        {
            for (var sample = 0; sample < 50; sample++)
            {
                var delay = LeaseStore.RetryDelay(attempt);
                Assert.InRange(delay.TotalMilliseconds, Math.Min(40 * attempt, 500), Math.Min(120 * attempt, 500));
            }
        }

        var shortest = Enumerable.Range(1, LeaseStore.MaxAttempts - 1).Sum(a => Math.Min(40 * a, 500));
        var longest = Enumerable.Range(1, LeaseStore.MaxAttempts - 1).Sum(a => Math.Min(120 * a, 500));
        Assert.InRange(shortest, 1500, 2500);
        Assert.InRange(longest, 3000, 4000);
    }

    [WindowsFileRaceFact("FileShare semantics: a writer's handle denies read sharing, and a reader's handle blocks a writer's open")]
    public async Task ReadersAndWritersExcludeEachOther_SoAReadNeverSeesAHalfWrittenLease()
    {
        await Acquire(_vmA);

        // A writer's handle (as the store opens it to renew): a read can't open the file until it closes.
        using (new FileStream(LeasePath, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.ReadWrite, Share = FileShare.Delete }))
        {
            Assert.Throws<IOException>(() => new FileStream(LeasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        }

        // A reader's handle: a writer can't open the file until it closes, so it waits (retries) and then succeeds.
        var reader = new FileStream(LeasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Throws<IOException>(() => new FileStream(LeasePath, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.ReadWrite, Share = FileShare.Delete }));
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300));
            await reader.DisposeAsync();
        });

        Assert.IsType<LeaseRenewed>((await _store.RenewAsync(_volume, _vmA, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task SameNameInTwoPools_AreIndependentLeases()
    {
        var other = _volume with { Pool = "prod-k3s" };
        Directory.CreateDirectory(_root.Combine(other.Pool));
        await Acquire(_vmA);

        var acquired = Assert.IsType<LeaseAcquired>((await _store.TryAcquireAsync(other, _vmB, "vm-b", CancellationToken.None)).Value);

        Assert.Equal(AcquireKind.Created, acquired.Kind);
        Assert.Equal("prod-k3s", acquired.Lease.Pool);
        Assert.True(File.Exists(VolumeFiles.LeasePath(_root.Path, other)));
        Assert.Equal(_vmA, Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value).Lease.OwnerVmId);
    }

    [Fact]
    public async Task LeaseNamingAnotherPool_IsCorrupt()
    {
        await Acquire(_vmA);
        File.WriteAllText(LeasePath, File.ReadAllText(LeasePath).Replace("\"_default\"", "\"prod-k3s\"", StringComparison.Ordinal));

        Assert.IsType<LeaseCorrupt>((await _store.ReadAsync(_volume, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task RootUnavailable_IsReportedWithoutTouchingFiles()
    {
        _rootState.Available = false;

        Assert.IsType<LeaseRootUnavailable>((await Acquire(_vmA)).Value);
        Assert.False(File.Exists(LeasePath));
    }
}
