using System.Text.Json;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Leases;

public interface ILeaseStore
{
    /// <summary>Succeeds if there is no lease, it has expired (or is corrupt past last-write + TTL), or the caller owns it.</summary>
    Task<LeaseAcquireResult> TryAcquireAsync(VolumeKey volume, Guid vmId, string vmName, CancellationToken cancellationToken);

    /// <summary>Succeeds only if the caller owns the lease.</summary>
    Task<LeaseRenewResult> RenewAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken);

    /// <summary>Removes the lease only if the caller owns it or it has expired. Pass <see cref="Guid.Empty"/> to remove only an expired lease.</summary>
    Task<LeaseReleaseResult> ReleaseAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken);

    Task<LeaseReadResult> ReadAsync(VolumeKey volume, CancellationToken cancellationToken);

    /// <summary>
    /// Acquires (as <see cref="TryAcquireAsync"/>: free, expired, corrupt past its hold time, or already the caller's) and
    /// writes the lease <b>pinned</b>: <see cref="Lease.ExpiresUtc"/> = <see cref="Lease.PinnedExpiry"/>, this host,
    /// renewed now, <paramref name="reason"/>. An already pinned lease keeps its <see cref="Lease.PinnedUtc"/>. The
    /// result's <see cref="AcquireKind"/> tells whether the caller already held it.
    /// </summary>
    Task<LeaseAcquireResult> PinAsync(VolumeKey volume, Guid vmId, string vmName, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// The hold renewal: renews only when the caller's VM owns the lease <b>and</b> its <see cref="Lease.HostName"/> is
    /// this host (checked inside the exclusive read-modify-write), keeping a pin as it is (a pinned lease only gets
    /// <see cref="Lease.RenewedUtc"/>). A lease owned elsewhere (another VM, or this VM via another host: a migration
    /// destination took over) is <see cref="LeaseHeldByOther"/>, left untouched. <b>Expiry:</b> an unexpired lease is
    /// renewed; an expired one only when it expired less than <paramref name="reviveWithin"/> ago (a lease this host let
    /// lapse itself, e.g. while a hung Hyper-V call held its cycle up: nobody else took it, since owner and host are
    /// unchanged), else <see cref="LeaseLapsed"/>, untouched. <see cref="TimeSpan.Zero"/> never revives.
    /// </summary>
    Task<LeaseRenewResult> RenewIfHostAsync(VolumeKey volume, Guid vmId, TimeSpan reviveWithin, CancellationToken cancellationToken);

    /// <summary>
    /// The PRESHUTDOWN pin (review item 2): pins only a lease the caller's VM owns, whose <see cref="Lease.HostName"/> is
    /// this host and that hasn't expired, decided inside the exclusive handle. Never creates a lease, never takes one
    /// over, never rewrites another host's name: <see cref="NoLease"/>, <see cref="LeaseHeldByOther"/> (another VM, or
    /// this VM via another host) or <see cref="LeaseLapsed"/>, all untouched.
    /// </summary>
    Task<LeaseRenewResult> PinIfHostAsync(VolumeKey volume, Guid vmId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// The manual release (<c>volume release-lease</c>): deletes the lease only if it is still exactly
    /// <paramref name="expected"/> (owner, generation, host and pin state), inside the exclusive handle; otherwise
    /// <see cref="LeaseChanged"/> and nothing is deleted. Never deletes a corrupt lease (it frees itself after last write + TTL).
    /// </summary>
    Task<LeaseForceReleaseResult> ReleaseIfUnchangedAsync(VolumeKey volume, Lease expected, CancellationToken cancellationToken);
}

/// <summary>
/// Lease files on the CSV. Every read-modify-write happens while holding the file open exclusively
/// (no read/write sharing, write-through), so check-and-take is atomic across hosts. Delete sharing is
/// allowed only so a release can delete the file while still holding it. A pure read (<see cref="ReadAsync"/>,
/// <see cref="Inspect"/>) opens the file read-only, sharing read, write and delete, so two hosts merely reading the
/// same lease never collide (see <see cref="TryReadOnce"/> for why a reader can't see a half-written file).
/// </summary>
public sealed class LeaseStore(
    IVhdRootState vhdRoot,
    IOptionsMonitor<LeasesOptions> options,
    HostIdentity host,
    TimeProvider timeProvider,
    ILogger<LeaseStore> logger) : ILeaseStore
{
    /// <summary>
    /// Attempts on a sharing violation before <see cref="LeaseContended"/>. With <see cref="RetryDelay"/> that is a
    /// jittered budget of about 1.8 to 3.7 s (3.2 s on average) in all: a busy, slow CSV can hold another host's handle
    /// for well over the 0.25 to 0.75 s the store first allowed (test cluster, 2026-12-15).
    /// </summary>
    internal const int MaxAttempts = 10;

    /// <summary>The longest single wait between two attempts.</summary>
    internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMilliseconds(500);
    private const int MaxLeaseFileBytes = 64 * 1024;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    private enum Action
    {
        Keep,
        Write,
        Delete,
    }

    private sealed record Plan<TResult>(Action Action, Lease? NewLease, TResult Result);

    private sealed record MissingFile;

    private sealed record ValidFile(Lease Lease);

    private sealed record CorruptFile(string Reason, DateTimeOffset HeldUntilUtc);

    private union FileState(MissingFile, ValidFile, CorruptFile);

    public Task<LeaseAcquireResult> TryAcquireAsync(VolumeKey volume, Guid vmId, string vmName, CancellationToken cancellationToken) =>
        RunAsync<LeaseAcquireResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Write<LeaseAcquireResult>(NewLease(volume, vmId, vmName, now, generation: 1), lease => new LeaseAcquired(lease, AcquireKind.Created, null)),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) =>
                    Write<LeaseAcquireResult>(Refresh(current, vmName, now), lease => new LeaseAcquired(lease, AcquireKind.AlreadyOwned, current)),
                ValidFile { Lease: var current } when current.IsExpired(now) =>
                    Write<LeaseAcquireResult>(NewLease(volume, vmId, vmName, now, current.Generation + 1), lease => new LeaseAcquired(lease, AcquireKind.TookOverExpired, current)),
                ValidFile { Lease: var current } => Keep<LeaseAcquireResult>(new LeaseHeldByOther(current)),
                CorruptFile corrupt when now >= corrupt.HeldUntilUtc =>
                    Write<LeaseAcquireResult>(NewLease(volume, vmId, vmName, now, generation: 1), lease => new LeaseAcquired(lease, AcquireKind.TookOverCorrupt, null)),
                CorruptFile corrupt => Keep<LeaseAcquireResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    public Task<LeaseRenewResult> RenewAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken) =>
        RunAsync<LeaseRenewResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Keep<LeaseRenewResult>(new NoLease()),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) =>
                    Write<LeaseRenewResult>(Refresh(current, current.OwnerVmName, now), lease => new LeaseRenewed(lease)),
                ValidFile { Lease: var current } => Keep<LeaseRenewResult>(new LeaseHeldByOther(current)),
                CorruptFile corrupt => Keep<LeaseRenewResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    public Task<LeaseReleaseResult> ReleaseAsync(VolumeKey volume, Guid vmId, CancellationToken cancellationToken) =>
        RunAsync<LeaseReleaseResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Keep<LeaseReleaseResult>(new NoLease()),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) || current.IsExpired(now) =>
                    new Plan<LeaseReleaseResult>(Action.Delete, null, new LeaseReleased(current)),
                ValidFile { Lease: var current } => Keep<LeaseReleaseResult>(new LeaseHeldByOther(current)),
                CorruptFile corrupt when now >= corrupt.HeldUntilUtc =>
                    new Plan<LeaseReleaseResult>(Action.Delete, null, new LeaseReleased(null)),
                CorruptFile corrupt => Keep<LeaseReleaseResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>
    /// A pure read: the file is opened read-only and shared (<see cref="TryReadOnce"/>), never exclusively, so another
    /// host reading the same lease at the same moment doesn't make either of them <see cref="LeaseContended"/>. Only a
    /// writer holding the file (for the few milliseconds of a renewal) is waited for, with the usual retries.
    /// </summary>
    public async Task<LeaseReadResult> ReadAsync(VolumeKey volume, CancellationToken cancellationToken)
    {
        if (vhdRoot.Path is not { } root || !vhdRoot.IsAvailable)
        {
            return new LeaseRootUnavailable("the VHDX root is unavailable");
        }

        var path = VolumeFiles.LeasePath(root, volume);
        var ttl = options.CurrentValue.Ttl;
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return TryReadOnce(path, volume, ttl);
            }
            catch (FileNotFoundException)
            {
                return new NoLease();
            }
            catch (DirectoryNotFoundException ex)
            {
                return new LeaseRootUnavailable(ex.Message);
            }
            catch (IOException ex) when (IsContention(ex))
            {
                lastProblem = ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                // Also what a pending delete by another host looks like.
                lastProblem = ex.Message;
            }
            catch (IOException ex)
            {
                return new LeaseContended($"I/O error on {path}: {ex.Message}");
            }

            logger.LogDebug("Lease {Volume} is busy (attempt {Attempt} of {MaxAttempts}): {Problem}", volume, attempt, MaxAttempts, lastProblem);
            if (attempt < MaxAttempts)
            {
                await Task.Delay(RetryDelay(attempt), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        return new LeaseContended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    public Task<LeaseAcquireResult> PinAsync(VolumeKey volume, Guid vmId, string vmName, string reason, CancellationToken cancellationToken) =>
        RunAsync<LeaseAcquireResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Write<LeaseAcquireResult>(Pinned(NewLease(volume, vmId, vmName, now, generation: 1), reason, now), lease => new LeaseAcquired(lease, AcquireKind.Created, null)),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) =>
                    Write<LeaseAcquireResult>(Pinned(Refresh(current, vmName, now), reason, now, current), lease => new LeaseAcquired(lease, AcquireKind.AlreadyOwned, current)),
                ValidFile { Lease: var current } when current.IsExpired(now) =>
                    Write<LeaseAcquireResult>(Pinned(NewLease(volume, vmId, vmName, now, current.Generation + 1), reason, now), lease => new LeaseAcquired(lease, AcquireKind.TookOverExpired, current)),
                ValidFile { Lease: var current } => Keep<LeaseAcquireResult>(new LeaseHeldByOther(current)),
                CorruptFile corrupt when now >= corrupt.HeldUntilUtc =>
                    Write<LeaseAcquireResult>(Pinned(NewLease(volume, vmId, vmName, now, generation: 1), reason, now), lease => new LeaseAcquired(lease, AcquireKind.TookOverCorrupt, null)),
                CorruptFile corrupt => Keep<LeaseAcquireResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    public Task<LeaseRenewResult> RenewIfHostAsync(VolumeKey volume, Guid vmId, TimeSpan reviveWithin, CancellationToken cancellationToken) =>
        RunAsync<LeaseRenewResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Keep<LeaseRenewResult>(new NoLease()),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) && IsThisHost(current) && current.IsExpired(now) && now - current.ExpiresUtc >= reviveWithin =>
                    Keep<LeaseRenewResult>(new LeaseLapsed(current)),
                ValidFile { Lease: var current } when current.IsOwnedBy(vmId) && IsThisHost(current) =>
                    Write<LeaseRenewResult>(current.IsPinned ? current with { RenewedUtc = now, AgentVersion = AgentInfo.Version } : Refresh(current, current.OwnerVmName, now),
                        lease => new LeaseRenewed(lease)),
                ValidFile { Lease: var current } => Keep<LeaseRenewResult>(new LeaseHeldByOther(current)),
                CorruptFile corrupt => Keep<LeaseRenewResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    public Task<LeaseRenewResult> PinIfHostAsync(VolumeKey volume, Guid vmId, string reason, CancellationToken cancellationToken) =>
        RunAsync<LeaseRenewResult>(volume, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Keep<LeaseRenewResult>(new NoLease()),
                ValidFile { Lease: var current } when !current.IsOwnedBy(vmId) || !IsThisHost(current) => Keep<LeaseRenewResult>(new LeaseHeldByOther(current)),
                ValidFile { Lease: var current } when current.IsExpired(now) => Keep<LeaseRenewResult>(new LeaseLapsed(current)),
                ValidFile { Lease: var current } =>
                    Write<LeaseRenewResult>(Pinned(current with { RenewedUtc = now, AgentVersion = AgentInfo.Version }, reason, now, current), lease => new LeaseRenewed(lease)),
                CorruptFile corrupt => Keep<LeaseRenewResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    public Task<LeaseForceReleaseResult> ReleaseIfUnchangedAsync(VolumeKey volume, Lease expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return RunAsync(volume, state => DecideRelease(state, expected), reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);
    }

    /// <summary>
    /// <see cref="ReleaseIfUnchangedAsync"/> for the CLI (<c>volume release-lease</c>), which has no running store: the
    /// same exclusive-handle compare-and-delete on <paramref name="path"/>, sharing violations retried with jitter (an
    /// agent renewing it at that moment) and then <see cref="LeaseContended"/>.
    /// </summary>
    public static LeaseForceReleaseResult ReleaseIfUnchanged(string path, VolumeKey volume, TimeSpan ttl, Lease expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (TryRunOnce(path, volume, ttl, state => DecideRelease(state, expected), out var result))
                {
                    return result;
                }
            }
            catch (DirectoryNotFoundException ex)
            {
                return new LeaseRootUnavailable(ex.Message);
            }
            catch (IOException ex) when (IsContention(ex))
            {
                lastProblem = ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                lastProblem = ex.Message;
            }
            catch (IOException ex)
            {
                return new LeaseContended($"I/O error on {path}: {ex.Message}");
            }

            if (attempt < MaxAttempts)
            {
                Thread.Sleep(RetryDelay(attempt));
            }
        }

        return new LeaseContended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    /// <summary>
    /// The jittered wait after failed attempt <paramref name="attempt"/>: 40 to 120 ms times the attempt, at most
    /// <see cref="MaxRetryDelay"/>. Jitter keeps two hosts that collided once from colliding again in step.
    /// </summary>
    internal static TimeSpan RetryDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(Random.Shared.Next(40, 121) * attempt, MaxRetryDelay.TotalMilliseconds));

    private static Plan<LeaseForceReleaseResult> DecideRelease(FileState state, Lease expected) => state switch
    {
        MissingFile => Keep<LeaseForceReleaseResult>(new NoLease()),
        ValidFile { Lease: var current } when SameHold(current, expected) =>
            new Plan<LeaseForceReleaseResult>(Action.Delete, null, new LeaseReleased(current)),
        ValidFile { Lease: var current } => Keep<LeaseForceReleaseResult>(new LeaseChanged(current)),
        CorruptFile corrupt => Keep<LeaseForceReleaseResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
        _ => Keep<LeaseForceReleaseResult>(new LeaseContended("unexpected lease state")),
    };

    /// <summary>Owner, generation, host and pin state: what <c>volume release-lease</c> checked before deleting.</summary>
    internal static bool SameHold(Lease current, Lease expected) =>
        current.OwnerVmId == expected.OwnerVmId
        && current.Generation == expected.Generation
        && string.Equals(current.HostName, expected.HostName, StringComparison.OrdinalIgnoreCase)
        && current.IsPinned == expected.IsPinned;

    private bool IsThisHost(Lease lease) => string.Equals(lease.HostName, host.HostName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Pinned: the far-future expiry, the reason, and when (kept from <paramref name="previous"/> if it was already pinned).</summary>
    private static Lease Pinned(Lease lease, string reason, DateTimeOffset now, Lease? previous = null) => lease with
    {
        ExpiresUtc = Lease.PinnedExpiry,
        PinnedUtc = previous is { IsPinned: true, PinnedUtc: { } since } ? since : now,
        PinnedReason = reason,
    };

    private static Plan<TResult> Keep<TResult>(TResult result) => new(Action.Keep, null, result);

    private static Plan<TResult> Write<TResult>(Lease lease, Func<Lease, TResult> result) => new(Action.Write, lease, result(lease));

    private Lease NewLease(VolumeKey volume, Guid vmId, string vmName, DateTimeOffset now, long generation) => new()
    {
        Pool = volume.Pool,
        VolumeId = volume.Name,
        OwnerVmId = vmId,
        OwnerVmName = vmName,
        HostName = host.HostName,
        AcquiredUtc = now,
        RenewedUtc = now,
        ExpiresUtc = now + options.CurrentValue.Ttl,
        Generation = generation,
        AgentVersion = AgentInfo.Version,
    };

    /// <summary>A normal renewal by this host: the TTL from now, and never a pin (a renewal unpins).</summary>
    private Lease Refresh(Lease current, string vmName, DateTimeOffset now) => current with
    {
        OwnerVmName = vmName,
        HostName = host.HostName,
        RenewedUtc = now,
        ExpiresUtc = now + options.CurrentValue.Ttl,
        AgentVersion = AgentInfo.Version,
        PinnedUtc = null,
        PinnedReason = null,
    };

    private async Task<TResult> RunAsync<TResult>(
        VolumeKey volume,
        Func<FileState, Plan<TResult>> decide,
        Func<string, TResult> contended,
        Func<string, TResult> rootUnavailable,
        CancellationToken cancellationToken)
    {
        if (vhdRoot.Path is not { } root || !vhdRoot.IsAvailable)
        {
            return rootUnavailable("the VHDX root is unavailable");
        }

        var path = VolumeFiles.LeasePath(root, volume);
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (TryRunOnce(path, volume, options.CurrentValue.Ttl, decide, out var result))
                {
                    return result;
                }

                lastProblem = "another host created the lease file at the same time";
                continue;
            }
            catch (DirectoryNotFoundException ex)
            {
                return rootUnavailable(ex.Message);
            }
            catch (IOException ex) when (IsContention(ex))
            {
                lastProblem = ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                // Also what a pending delete by another host looks like.
                lastProblem = ex.Message;
            }
            catch (IOException ex)
            {
                return contended($"I/O error on {path}: {ex.Message}");
            }

            logger.LogDebug("Lease {Volume} is busy (attempt {Attempt} of {MaxAttempts}): {Problem}", volume, attempt, MaxAttempts, lastProblem);
            if (attempt < MaxAttempts)
            {
                await Task.Delay(RetryDelay(attempt), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        return contended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    /// <summary>One locked read-decide-write. Returns false only when a create lost a race and must be retried.</summary>
    private static bool TryRunOnce<TResult>(string path, VolumeKey volume, TimeSpan ttl, Func<FileState, Plan<TResult>> decide, out TResult result)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.ReadWrite,
                Share = FileShare.Delete,
                Options = FileOptions.WriteThrough,
            });
        }
        catch (FileNotFoundException)
        {
            return TryCreate(path, decide(new MissingFile()), out result);
        }

        using (stream)
        {
            var plan = decide(ReadState(stream, volume, ttl));
            switch (plan.Action)
            {
                case Action.Write:
                    Overwrite(stream, plan.NewLease!);
                    break;
                case Action.Delete:
                    // Marks the file for deletion while we still hold it; it disappears when the handle closes.
                    File.Delete(path);
                    break;
            }

            result = plan.Result;
            return true;
        }
    }

    private static bool TryCreate<TResult>(string path, Plan<TResult> plan, out TResult result)
    {
        result = plan.Result;
        if (plan.Action != Action.Write)
        {
            return true;
        }

        try
        {
            using var created = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            });
            Overwrite(created, plan.NewLease!);
            return true;
        }
        catch (IOException ex) when (IsAlreadyExists(ex))
        {
            return false;
        }
    }

    private static FileState ReadState(FileStream stream, VolumeKey volume, TimeSpan ttl)
    {
        var heldUntil = new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero) + ttl;
        if (stream.Length is 0 or > MaxLeaseFileBytes)
        {
            return new CorruptFile($"lease file is {stream.Length} bytes", heldUntil);
        }

        var buffer = new byte[stream.Length];
        stream.ReadExactly(buffer);

        Lease? lease;
        try
        {
            lease = JsonSerializer.Deserialize(buffer, LeaseJsonContext.Default.Lease);
        }
        catch (JsonException ex)
        {
            return new CorruptFile($"lease file is not valid JSON: {ex.Message}", heldUntil);
        }

        return lease switch
        {
            null => new CorruptFile("lease file is null", heldUntil),
            _ when lease.VolumeId != volume.Name || lease.Pool != volume.Pool => new CorruptFile($"lease file names volume {lease.Pool}/{lease.VolumeId}", heldUntil),
            _ when lease.OwnerVmId == Guid.Empty => new CorruptFile("lease file has no owner", heldUntil),
            _ when lease.Generation < 1 => new CorruptFile($"lease file has generation {lease.Generation}", heldUntil),
            _ => new ValidFile(lease),
        };
    }

    /// <summary>
    /// Reads a lease file for an observer (the <c>volume show</c> and <c>volume list</c> commands), never for a decision:
    /// the same shared, read-only open as <see cref="ReadAsync"/> (<see cref="TryReadOnce"/>), held only for the read,
    /// so it never collides with an agent's read, and an agent's exclusive write (which retries a sharing violation with
    /// jitter) waits for it at most a moment. Same validity rules as the store (<paramref name="ttl"/> decides how long a
    /// corrupt lease counts as held). A file a writer kept locked through every retry (<see cref="MaxAttempts"/>, about
    /// 3 s) → <see cref="LeaseContended"/>.
    /// </summary>
    public static LeaseReadResult Inspect(string path, VolumeKey volume, TimeSpan ttl)
    {
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                return TryReadOnce(path, volume, ttl);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new NoLease();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastProblem = ex.Message;
            }

            if (attempt < MaxAttempts)
            {
                Thread.Sleep(RetryDelay(attempt));
            }
        }

        return new LeaseContended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    /// <summary>
    /// One shared, read-only read (<see cref="ReadAsync"/>, <see cref="Inspect"/>). Throws what opening the file throws.
    /// <para>
    /// <b>Why a reader never sees a half-written lease:</b> every writer holds its handle for the whole write.
    /// <see cref="TryRunOnce"/> opens with <c>FileShare.Delete</c> only and <see cref="TryCreate"/> with
    /// <c>FileShare.None</c>, and <see cref="Overwrite"/> (truncate, write, flush) runs only inside that handle. Windows
    /// checks sharing both ways: while a writer's handle is open, it denies read sharing, so this open fails with a
    /// sharing violation (retried); and while this read-only handle is open, a writer's open fails too, because the
    /// writer's share mode (no read sharing) doesn't allow this handle's read access. So a read sees the file either
    /// before a write started or after it finished and was flushed, never in between. A release marks the file for
    /// deletion inside its handle: a reader then gets access denied (retried) and, once the handle closes, no file.
    /// Readers share with each other, which is the point: two hosts reading never collide. A crash between truncate and
    /// write leaves a corrupt lease, as before (free after last write + TTL).
    /// </para>
    /// </summary>
    private static LeaseReadResult TryReadOnce(string path, VolumeKey volume, TimeSpan ttl)
    {
        using var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
        });
        return ReadState(stream, volume, ttl).Value switch
        {
            ValidFile valid => new LeaseFound(valid.Lease),
            CorruptFile corrupt => new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc),
            _ => new NoLease(),
        };
    }

    private static void Overwrite(FileStream stream, Lease lease)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(lease, LeaseJsonContext.Default.Lease);
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsContention(IOException ex) => (ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation;

    private static bool IsAlreadyExists(IOException ex) => (ex.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists;
}
