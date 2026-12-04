using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

/// <summary>Plan 06: pinned leases (Saved VMs), the hold-only renewal and the manual compare-and-delete.</summary>
public sealed class PinnedLeaseTests : IDisposable
{
    private static readonly LeasesOptions Options = new() { TtlSeconds = 120, RenewIntervalSeconds = 30 };
    private static readonly HostIdentity ThisHost = new("hv01", "hv01.example.test");
    private static readonly HostIdentity OtherHost = new("hv02", "hv02.example.test");

    private readonly TempDirectory _root = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtDefaultStart();
    private readonly FakeRootState _rootState;
    private readonly LeaseStore _store;
    private readonly LeaseStore _otherHostStore;
    private readonly VolumeKey _volume = new("_default", "pvc-a");
    private readonly Guid _vm = Guid.NewGuid();

    public PinnedLeaseTests()
    {
        _rootState = new FakeRootState(_root.Path);
        Directory.CreateDirectory(_root.Combine(_volume.Pool));
        _store = new LeaseStore(_rootState, Opt.Of(Options), ThisHost, _time, new ListLogger<LeaseStore>());
        _otherHostStore = new LeaseStore(_rootState, Opt.Of(Options), OtherHost, _time, new ListLogger<LeaseStore>());
    }

    public void Dispose() => _root.Dispose();

    private string LeasePath => VolumeFiles.LeasePath(_root.Path, _volume);

    private async Task<Lease> Read() => Assert.IsType<LeaseFound>((await _store.ReadAsync(_volume, CancellationToken.None)).Value).Lease;

    private Task<LeaseAcquireResult> Pin(LeaseStore store, string reason = PinReasons.VmSaved) =>
        store.PinAsync(_volume, _vm, "node-1", reason, CancellationToken.None);

    [Fact]
    public async Task Pin_WritesTheSentinelExpiry_TheReason_AndThisHost_AndRoundTrips()
    {
        var acquired = Assert.IsType<LeaseAcquired>((await Pin(_store)).Value);

        Assert.Equal(AcquireKind.Created, acquired.Kind);
        var lease = await Read();
        Assert.True(lease.IsPinned);
        Assert.Equal(Lease.PinnedExpiry, lease.ExpiresUtc);
        Assert.Equal(new DateTimeOffset(9999, 1, 1, 0, 0, 0, TimeSpan.Zero), lease.ExpiresUtc);
        Assert.Equal(_time.GetUtcNow(), lease.PinnedUtc);
        Assert.Equal(PinReasons.VmSaved, lease.PinnedReason);
        Assert.Equal("hv01", lease.HostName);
        Assert.Equal(_time.GetUtcNow(), lease.RenewedUtc);
        Assert.False(lease.HasInconsistentPin);

        using var json = JsonDocument.Parse(File.ReadAllText(LeasePath));
        Assert.Equal("9999-01-01T00:00:00+00:00", json.RootElement.GetProperty("expiresUtc").GetString());
        Assert.Equal("vmSaved", json.RootElement.GetProperty("pinnedReason").GetString());
    }

    [Fact]
    public async Task UnpinnedLease_HasNoPinFieldsInTheFile()
    {
        await _store.TryAcquireAsync(_volume, _vm, "node-1", CancellationToken.None);

        using var json = JsonDocument.Parse(File.ReadAllText(LeasePath));
        Assert.False(json.RootElement.TryGetProperty("pinnedUtc", out _));
        Assert.False(json.RootElement.TryGetProperty("pinnedReason", out _));
    }

    [Fact]
    public async Task Sentinel_IsNeverExpired_AndTtlOrSkewArithmeticOnItDoesntOverflow()
    {
        await Pin(_store);
        var lease = await Read();

        Assert.False(lease.IsExpired(_time.GetUtcNow()));
        Assert.False(lease.IsExpired(_time.GetUtcNow().AddYears(7000)));
        Assert.Equal(Lease.PinnedExpiry.AddSeconds(120), lease.ExpiresUtc + Options.Ttl);
        Assert.Equal(Lease.PinnedExpiry.AddSeconds(-120), lease.ExpiresUtc - Options.Ttl);
        Assert.Equal("9999-01-01 00:00:00Z", SupportText.Near(lease.ExpiresUtc, _time.GetUtcNow()));
    }

    [Fact]
    public async Task PinAgain_KeepsTheFirstPinnedTime_RefreshesRenewal_AndTakesTheNewReason()
    {
        await Pin(_store, PinReasons.HostShutdownSave);
        var first = await Read();
        _time.Advance(TimeSpan.FromMinutes(5));

        var again = Assert.IsType<LeaseAcquired>((await Pin(_store)).Value);

        Assert.Equal(AcquireKind.AlreadyOwned, again.Kind);
        var lease = await Read();
        Assert.Equal(first.PinnedUtc, lease.PinnedUtc);
        Assert.Equal(_time.GetUtcNow(), lease.RenewedUtc);
        Assert.Equal(PinReasons.VmSaved, lease.PinnedReason);
        Assert.Equal(first.Generation, lease.Generation);
    }

    [Fact]
    public async Task Refresh_OnAPinnedLease_ClearsThePin()
    {
        await Pin(_store);

        Assert.IsType<LeaseRenewed>((await _store.RenewAsync(_volume, _vm, CancellationToken.None)).Value);
        var renewed = await Read();
        Assert.False(renewed.IsPinned);
        Assert.Null(renewed.PinnedUtc);
        Assert.Null(renewed.PinnedReason);
        Assert.Equal(_time.GetUtcNow() + Options.Ttl, renewed.ExpiresUtc);

        await Pin(_store);
        Assert.IsType<LeaseAcquired>((await _store.TryAcquireAsync(_volume, _vm, "node-1", CancellationToken.None)).Value);
        Assert.False((await Read()).IsPinned);
    }

    [Fact]
    public async Task SavedVmMovingHosts_IsRepinnedByTheDestination_WithItsHostName()
    {
        await Pin(_otherHostStore);
        Assert.Equal("hv02", (await Read()).HostName);

        var pinned = Assert.IsType<LeaseAcquired>((await Pin(_store)).Value);

        Assert.Equal(AcquireKind.AlreadyOwned, pinned.Kind);
        var lease = await Read();
        Assert.Equal("hv01", lease.HostName);
        Assert.True(lease.IsPinned);
    }

    [Fact]
    public async Task PinnedLease_OfAnotherVm_IsNeverTakenOver()
    {
        await Pin(_otherHostStore);
        _time.Advance(TimeSpan.FromDays(400));

        Assert.IsType<LeaseHeldByOther>((await _store.TryAcquireAsync(_volume, Guid.NewGuid(), "other", CancellationToken.None)).Value);
        Assert.IsType<LeaseHeldByOther>((await _store.PinAsync(_volume, Guid.NewGuid(), "other", PinReasons.VmSaved, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task RenewIfHost_KeepsAPin_AndRenewsANormalLease()
    {
        await Pin(_store);
        _time.Advance(TimeSpan.FromSeconds(40));

        var renewed = Assert.IsType<LeaseRenewed>((await _store.RenewIfHostAsync(_volume, _vm, TimeSpan.Zero, CancellationToken.None)).Value);
        Assert.True(renewed.Lease.IsPinned);
        Assert.Equal(_time.GetUtcNow(), renewed.Lease.RenewedUtc);
        Assert.Equal(PinReasons.VmSaved, renewed.Lease.PinnedReason);

        await _store.RenewAsync(_volume, _vm, CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(40));
        var normal = Assert.IsType<LeaseRenewed>((await _store.RenewIfHostAsync(_volume, _vm, TimeSpan.Zero, CancellationToken.None)).Value);
        Assert.False(normal.Lease.IsPinned);
        Assert.Equal(_time.GetUtcNow() + Options.Ttl, normal.Lease.ExpiresUtc);
    }

    [Fact]
    public async Task RenewIfHost_LeavesALeaseThisVmHoldsViaAnotherHost_Untouched()
    {
        // A migration destination took the lease over: the source must not take it back (no ping-pong).
        await _otherHostStore.TryAcquireAsync(_volume, _vm, "node-1", CancellationToken.None);
        var before = File.ReadAllText(LeasePath);
        _time.Advance(TimeSpan.FromSeconds(40));

        Assert.IsType<LeaseHeldByOther>((await _store.RenewIfHostAsync(_volume, _vm, TimeSpan.Zero, CancellationToken.None)).Value);
        Assert.Equal(before, File.ReadAllText(LeasePath));
        Assert.IsType<LeaseHeldByOther>((await _store.RenewIfHostAsync(_volume, Guid.NewGuid(), TimeSpan.Zero, CancellationToken.None)).Value);
        Assert.IsType<NoLease>((await _store.RenewIfHostAsync(new VolumeKey("_default", "pvc-none"), _vm, TimeSpan.Zero, CancellationToken.None)).Value);
    }

    [Fact]
    public async Task InconsistentPinFields_AreNotCorrupt_TheExpiryDecides()
    {
        await _store.TryAcquireAsync(_volume, _vm, "node-1", CancellationToken.None);
        var json = File.ReadAllText(LeasePath).Replace("\"agentVersion\"", "\"pinnedReason\": \"vmSaved\", \"agentVersion\"", StringComparison.Ordinal);
        File.WriteAllText(LeasePath, json);

        var lease = await Read();
        Assert.False(lease.IsPinned);
        Assert.True(lease.HasInconsistentPin);

        var pinnedWithoutFields = File.ReadAllText(LeasePath)
            .Replace("\"pinnedReason\": \"vmSaved\", ", "", StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(pinnedWithoutFields))
        {
            var expires = doc.RootElement.GetProperty("expiresUtc").GetString()!;
            File.WriteAllText(LeasePath, pinnedWithoutFields.Replace(expires, "9999-01-01T00:00:00+00:00", StringComparison.Ordinal));
        }

        var sentinelOnly = await Read();
        Assert.True(sentinelOnly.IsPinned);
        Assert.True(sentinelOnly.HasInconsistentPin);
    }

    [Fact]
    public async Task OldReader_SeesAPinnedLease_AsLive()
    {
        // A copy of the rc.1 Lease and its JSON context, frozen here: an older agent during a rolling upgrade.
        await Pin(_store);

        var old = JsonSerializer.Deserialize(File.ReadAllBytes(LeasePath), FrozenRc1LeaseContext.Default.FrozenRc1Lease)!;

        Assert.Equal(_vm, old.OwnerVmId);
        Assert.False(old.IsExpired(_time.GetUtcNow().AddYears(100)));
    }

    [Fact]
    public async Task ReleaseIfUnchanged_DeletesOnlyTheLeaseThatWasChecked()
    {
        await Pin(_store);
        var checkedLease = await Read();

        // Someone renewed it in between (pin cleared): refused, kept.
        await _store.RenewAsync(_volume, _vm, CancellationToken.None);
        var changed = Assert.IsType<LeaseChanged>((await _store.ReleaseIfUnchangedAsync(_volume, checkedLease, CancellationToken.None)).Value);
        Assert.False(changed.Current.IsPinned);
        Assert.True(File.Exists(LeasePath));

        // Exactly what was checked: deleted.
        var current = await Read();
        Assert.IsType<LeaseReleased>(LeaseStore.ReleaseIfUnchanged(LeasePath, _volume, Options.Ttl, current).Value);
        Assert.False(File.Exists(LeasePath));
        Assert.IsType<NoLease>(LeaseStore.ReleaseIfUnchanged(LeasePath, _volume, Options.Ttl, current).Value);
    }

    [Fact]
    public async Task ReleaseIfUnchanged_NeverDeletesACorruptLease()
    {
        await Pin(_store);
        var checkedLease = await Read();
        File.WriteAllText(LeasePath, "{ not json");

        Assert.IsType<LeaseCorrupt>(LeaseStore.ReleaseIfUnchanged(LeasePath, _volume, Options.Ttl, checkedLease).Value);
        Assert.True(File.Exists(LeasePath));
    }
}

/// <summary>The rc.1 lease record, as an older agent reads a lease file (unknown properties ignored).</summary>
internal sealed record FrozenRc1Lease
{
    public required string Pool { get; init; }

    public required string VolumeId { get; init; }

    public required Guid OwnerVmId { get; init; }

    public required string OwnerVmName { get; init; }

    public required string HostName { get; init; }

    public required DateTimeOffset AcquiredUtc { get; init; }

    public required DateTimeOffset RenewedUtc { get; init; }

    public required DateTimeOffset ExpiresUtc { get; init; }

    public required long Generation { get; init; }

    public required string AgentVersion { get; init; }

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresUtc;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(FrozenRc1Lease))]
internal sealed partial class FrozenRc1LeaseContext : JsonSerializerContext;
