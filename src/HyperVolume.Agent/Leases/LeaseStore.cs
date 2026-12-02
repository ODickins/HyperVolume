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
}

/// <summary>
/// Lease files on the CSV. Every read-modify-write happens while holding the file open exclusively
/// (no read/write sharing, write-through), so check-and-take is atomic across hosts. Delete sharing is
/// allowed only so a release can delete the file while still holding it.
/// </summary>
public sealed class LeaseStore(
    IVhdRootState vhdRoot,
    IOptionsMonitor<LeasesOptions> options,
    HostIdentity host,
    TimeProvider timeProvider,
    ILogger<LeaseStore> logger) : ILeaseStore
{
    private const int MaxAttempts = 5;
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

    public Task<LeaseReadResult> ReadAsync(VolumeKey volume, CancellationToken cancellationToken) =>
        RunAsync<LeaseReadResult>(volume, state => state switch
        {
            MissingFile => Keep<LeaseReadResult>(new NoLease()),
            ValidFile valid => Keep<LeaseReadResult>(new LeaseFound(valid.Lease)),
            CorruptFile corrupt => Keep<LeaseReadResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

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

    private Lease Refresh(Lease current, string vmName, DateTimeOffset now) => current with
    {
        OwnerVmName = vmName,
        HostName = host.HostName,
        RenewedUtc = now,
        ExpiresUtc = now + options.CurrentValue.Ttl,
        AgentVersion = AgentInfo.Version,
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
                if (TryRunOnce(path, volume, decide, out var result))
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
                var delay = TimeSpan.FromMilliseconds(Random.Shared.Next(25, 75) * attempt);
                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        return contended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    /// <summary>One locked read-decide-write. Returns false only when a create lost a race and must be retried.</summary>
    private bool TryRunOnce<TResult>(string path, VolumeKey volume, Func<FileState, Plan<TResult>> decide, out TResult result)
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
            var plan = decide(ReadState(stream, volume));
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

    private FileState ReadState(FileStream stream, VolumeKey volume) => ReadState(stream, volume, options.CurrentValue.Ttl);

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
    /// Reads a lease file for an observer (the <c>volume show</c> command), never for a decision: opened read-only and
    /// sharing read, write and delete, held only for the read, so a running agent's exclusive open (which retries a
    /// sharing violation with jitter) never ends up <see cref="LeaseContended"/> because of it. Same validity rules as
    /// the store (<paramref name="ttl"/> decides how long a corrupt lease counts as held). A file locked by the agent
    /// through every retry → <see cref="LeaseContended"/>. <b>Verify on a real host</b> that the agent's retries cover the
    /// window on a CSV.
    /// </summary>
    public static LeaseReadResult Inspect(string path, VolumeKey volume, TimeSpan ttl)
    {
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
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
                Thread.Sleep(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 75) * attempt));
            }
        }

        return new LeaseContended($"lease file stayed locked after {MaxAttempts} attempts: {lastProblem}");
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
