using System.Text.Json;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Shared;

/// <summary>One holder lease file in a shared volume's folder. <see cref="VmId"/> is null for a <c>.lease</c> file whose name isn't a VM ID.</summary>
public sealed record HolderLeaseFile(string FileName, Guid? VmId, LeaseReadResult State);

public sealed record HolderLeasesListed(IReadOnlyList<HolderLeaseFile> Files);

/// <summary>The folder's files can't be listed: never "no holders".</summary>
public sealed record HolderLeasesUnlisted(string Reason);

public union HolderLeaseListing(HolderLeasesListed, HolderLeasesUnlisted);

/// <summary>
/// Holder leases of shared volumes (plan 07 D4): <c>&lt;volume folder&gt;\&lt;vmId&gt;.lease</c>, one per VM that has the
/// volume attached, meaning "this VM has this shared disk and is not off". The existing <see cref="Lease"/> JSON and
/// rules (TTL, renew, pin, revive, generation, <c>CreateNew</c>, an exclusive write-through handle, jittered retries,
/// three-way reads), with one more validity rule: the owner must be the VM the file is named after (else corrupt). Its
/// own class: <see cref="LeaseStore"/> is untouched. Every call checks <see cref="IVhdRootState"/> first.
/// </summary>
public sealed class HolderLeaseStore(
    IVhdRootState vhdRoot,
    IOptionsMonitor<LeasesOptions> options,
    HostIdentity host,
    TimeProvider timeProvider,
    ILogger<HolderLeaseStore> logger)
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

    public TimeSpan Ttl => options.CurrentValue.Ttl;

    public string HostName => host.HostName;

    /// <summary>Creates the caller's holder lease, or refreshes it (TTL from now, this host, never pinned).</summary>
    public Task<LeaseAcquireResult> TryAcquireAsync(SharedVolumeKey key, Guid vmId, string vmName, CancellationToken cancellationToken) =>
        RunAsync<LeaseAcquireResult>(key, vmId, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Write<LeaseAcquireResult>(NewLease(key, vmId, vmName, now, 1), lease => new LeaseAcquired(lease, AcquireKind.Created, null)),
                ValidFile { Lease: var current } => Write<LeaseAcquireResult>(Refresh(current, vmName, now), lease => new LeaseAcquired(lease, AcquireKind.AlreadyOwned, current)),
                CorruptFile corrupt when now >= corrupt.HeldUntilUtc =>
                    Write<LeaseAcquireResult>(NewLease(key, vmId, vmName, now, 1), lease => new LeaseAcquired(lease, AcquireKind.TookOverCorrupt, null)),
                CorruptFile corrupt => Keep<LeaseAcquireResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>The hold renewal (as <see cref="ILeaseStore.RenewIfHostAsync"/>): only while its host is this host; keeps a pin.</summary>
    public Task<LeaseRenewResult> RenewIfHostAsync(SharedVolumeKey key, Guid vmId, TimeSpan reviveWithin, CancellationToken cancellationToken) =>
        RunAsync<LeaseRenewResult>(key, vmId, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Keep<LeaseRenewResult>(new NoLease()),
                ValidFile { Lease: var current } when !IsThisHost(current) => Keep<LeaseRenewResult>(new LeaseHeldByOther(current)),
                ValidFile { Lease: var current } when current.IsExpired(now) && now - current.ExpiresUtc >= reviveWithin => Keep<LeaseRenewResult>(new LeaseLapsed(current)),
                ValidFile { Lease: var current } => Write<LeaseRenewResult>(
                    current.IsPinned ? current with { RenewedUtc = now, AgentVersion = AgentInfo.Version } : Refresh(current, current.OwnerVmName, now), lease => new LeaseRenewed(lease)),
                CorruptFile corrupt => Keep<LeaseRenewResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>Writes the caller's holder lease pinned (a Saved VM): the far-future expiry, this host, the reason.</summary>
    public Task<LeaseAcquireResult> PinAsync(SharedVolumeKey key, Guid vmId, string vmName, string reason, CancellationToken cancellationToken) =>
        RunAsync<LeaseAcquireResult>(key, vmId, state =>
        {
            var now = timeProvider.GetUtcNow();
            return state switch
            {
                MissingFile => Write<LeaseAcquireResult>(Pinned(NewLease(key, vmId, vmName, now, 1), reason, now), lease => new LeaseAcquired(lease, AcquireKind.Created, null)),
                ValidFile { Lease: var current } => Write<LeaseAcquireResult>(Pinned(Refresh(current, vmName, now), reason, now, current), lease => new LeaseAcquired(lease, AcquireKind.AlreadyOwned, current)),
                CorruptFile corrupt when now >= corrupt.HeldUntilUtc =>
                    Write<LeaseAcquireResult>(Pinned(NewLease(key, vmId, vmName, now, 1), reason, now), lease => new LeaseAcquired(lease, AcquireKind.TookOverCorrupt, null)),
                CorruptFile corrupt => Keep<LeaseAcquireResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
            };
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>Removes the caller's own holder lease (compare-and-delete on its owner, inside the handle). Never a corrupt file.</summary>
    public Task<LeaseReleaseResult> ReleaseAsync(SharedVolumeKey key, Guid vmId, CancellationToken cancellationToken) =>
        RunAsync<LeaseReleaseResult>(key, vmId, state => state switch
        {
            MissingFile => Keep<LeaseReleaseResult>(new NoLease()),
            ValidFile { Lease: var current } => new Plan<LeaseReleaseResult>(Action.Delete, null, new LeaseReleased(current)),
            CorruptFile corrupt => Keep<LeaseReleaseResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>Deletes the holder lease only if it is still exactly <paramref name="expected"/> (owner, generation, host, pin state).</summary>
    public Task<LeaseForceReleaseResult> ReleaseIfUnchangedAsync(SharedVolumeKey key, Lease expected, CancellationToken cancellationToken) =>
        ReleaseIfUnchangedAsync(key, expected, sameRenewal: false, cancellationToken);

    /// <summary>
    /// Deletes the holder lease only if it is still exactly <paramref name="expected"/> (owner, generation, host, pin state),
    /// decided inside the exclusive handle. <paramref name="sameRenewal"/>: also require the same <c>renewedUtc</c> (the
    /// migration rule: a lease its host renewed meanwhile is never removed).
    /// </summary>
    public Task<LeaseForceReleaseResult> ReleaseIfUnchangedAsync(SharedVolumeKey key, Lease expected, bool sameRenewal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return RunAsync(key, expected.OwnerVmId, state => DecideRelease(state, expected, sameRenewal), reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);
    }

    public Task<LeaseReadResult> ReadAsync(SharedVolumeKey key, Guid vmId, CancellationToken cancellationToken) =>
        RunAsync<LeaseReadResult>(key, vmId, state => state switch
        {
            MissingFile => Keep<LeaseReadResult>(new NoLease()),
            ValidFile valid => Keep<LeaseReadResult>(new LeaseFound(valid.Lease)),
            CorruptFile corrupt => Keep<LeaseReadResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
        }, reason => new LeaseContended(reason), reason => new LeaseRootUnavailable(reason), cancellationToken);

    /// <summary>Every holder lease file of the volume (three-way: a folder that can't be listed is never "none"). For the CLI and tests.</summary>
    public HolderLeaseListing List(SharedVolumeKey key) => ListAsync(key, SharedFileStore.SleepDelay, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary><see cref="List(SharedVolumeKey)"/> for async callers: a locked file's retries wait with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public Task<HolderLeaseListing> ListAsync(SharedVolumeKey key, CancellationToken cancellationToken = default) =>
        ListAsync(key, SharedFileStore.AsyncDelay, cancellationToken);

    private Task<HolderLeaseListing> ListAsync(SharedVolumeKey key, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        if (vhdRoot.Path is not { } root || !vhdRoot.IsAvailable)
        {
            return Task.FromResult<HolderLeaseListing>(new HolderLeasesUnlisted("the VHDX root is unavailable"));
        }

        return ListAsync(SharedVolumeFiles.VolumeFolder(root, key), key, Ttl, delay, cancellationToken);
    }

    /// <summary>
    /// <see cref="List(SharedVolumeKey)"/> for a folder (the CLI and the support collector): every <c>*.lease</c> file,
    /// each read sharing read, write and delete (<see cref="Inspect"/>). A missing folder has none.
    /// </summary>
    public static HolderLeaseListing List(string folder, SharedVolumeKey key, TimeSpan ttl) =>
        ListAsync(folder, key, ttl, SharedFileStore.SleepDelay, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<HolderLeaseListing> ListAsync(string folder, SharedVolumeKey key, TimeSpan ttl, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        List<string> names;
        try
        {
            names = [.. Directory.EnumerateFiles(folder, "*" + SharedVolumeFiles.LeaseExtension).Select(Path.GetFileName).OfType<string>()
                .Where(n => n.EndsWith(SharedVolumeFiles.LeaseExtension, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
        }
        catch (DirectoryNotFoundException)
        {
            return new HolderLeasesListed([]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HolderLeasesUnlisted(ex.Message);
        }

        var files = new List<HolderLeaseFile>(names.Count);
        foreach (var name in names)
        {
            files.Add(SharedVolumeFiles.HolderOf(name) is { } vm
                ? new HolderLeaseFile(name, vm, await InspectAsync(Path.Combine(folder, name), key, vm, ttl, delay, cancellationToken).ConfigureAwait(false))
                : new HolderLeaseFile(name, null, new LeaseCorrupt($"'{name}' isn't named after a VM ID", DateTimeOffset.MaxValue)));
        }

        return new HolderLeasesListed(files);
    }

    /// <summary>Reads a holder lease for an observer (sharing read, write and delete; held only for the read).</summary>
    public static LeaseReadResult Inspect(string path, SharedVolumeKey key, Guid vmId, TimeSpan ttl) =>
        InspectAsync(path, key, vmId, ttl, SharedFileStore.SleepDelay, CancellationToken.None).GetAwaiter().GetResult();

    private static async Task<LeaseReadResult> InspectAsync(string path, SharedVolumeKey key, Guid vmId, TimeSpan ttl, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete });
                return ReadState(stream, key, vmId, ttl).Value switch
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
                await delay(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 75) * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        return new LeaseContended($"holder lease stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    /// <summary><see cref="ReleaseIfUnchangedAsync"/> for the CLI (<c>shared release-lease</c>): the same compare-and-delete on a path.</summary>
    public static LeaseForceReleaseResult ReleaseIfUnchanged(string path, SharedVolumeKey key, TimeSpan ttl, Lease expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (TryRunOnce(path, key, expected.OwnerVmId, ttl, state => DecideRelease(state, expected), out var result))
                {
                    return result;
                }
            }
            catch (DirectoryNotFoundException)
            {
                return new NoLease();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException io && IsContention(io)))
            {
                lastProblem = ex.Message;
            }
            catch (IOException ex)
            {
                return new LeaseContended($"I/O error: {ex.Message}");
            }

            if (attempt < MaxAttempts)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 75) * attempt));
            }
        }

        return new LeaseContended($"holder lease stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    private static Plan<LeaseForceReleaseResult> DecideRelease(FileState state, Lease expected, bool sameRenewal = false) => state switch
    {
        MissingFile => Keep<LeaseForceReleaseResult>(new NoLease()),
        ValidFile { Lease: var current } when LeaseStore.SameHold(current, expected) && (!sameRenewal || current.RenewedUtc == expected.RenewedUtc)
            => new Plan<LeaseForceReleaseResult>(Action.Delete, null, new LeaseReleased(current)),
        ValidFile { Lease: var current } => Keep<LeaseForceReleaseResult>(new LeaseChanged(current)),
        CorruptFile corrupt => Keep<LeaseForceReleaseResult>(new LeaseCorrupt(corrupt.Reason, corrupt.HeldUntilUtc)),
        _ => Keep<LeaseForceReleaseResult>(new LeaseContended("unexpected lease state")),
    };

    private bool IsThisHost(Lease lease) => string.Equals(lease.HostName, host.HostName, StringComparison.OrdinalIgnoreCase);

    private static Lease Pinned(Lease lease, string reason, DateTimeOffset now, Lease? previous = null) => lease with
    {
        ExpiresUtc = Lease.PinnedExpiry,
        PinnedUtc = previous is { IsPinned: true, PinnedUtc: { } since } ? since : now,
        PinnedReason = reason,
    };

    private static Plan<TResult> Keep<TResult>(TResult result) => new(Action.Keep, null, result);

    private static Plan<TResult> Write<TResult>(Lease lease, Func<Lease, TResult> result) => new(Action.Write, lease, result(lease));

    private Lease NewLease(SharedVolumeKey key, Guid vmId, string vmName, DateTimeOffset now, long generation) => new()
    {
        Pool = key.Pool,
        VolumeId = key.Name,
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
        PinnedUtc = null,
        PinnedReason = null,
    };

    private async Task<TResult> RunAsync<TResult>(
        SharedVolumeKey key,
        Guid vmId,
        Func<FileState, Plan<TResult>> decide,
        Func<string, TResult> contended,
        Func<string, TResult> rootUnavailable,
        CancellationToken cancellationToken)
    {
        if (vhdRoot.Path is not { } root || !vhdRoot.IsAvailable)
        {
            return rootUnavailable("the VHDX root is unavailable");
        }

        var path = Path.Combine(SharedVolumeFiles.VolumeFolder(root, key), SharedVolumeFiles.HolderLeaseFileName(vmId));
        var lastProblem = "";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (TryRunOnce(path, key, vmId, options.CurrentValue.Ttl, decide, out var result))
                {
                    return result;
                }

                lastProblem = "the holder lease file was created at the same time elsewhere";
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
                lastProblem = ex.Message;
            }
            catch (IOException ex)
            {
                return contended($"I/O error on {path}: {ex.Message}");
            }

            logger.LogDebug("Holder lease {Volume} of VM {VmId} is busy (attempt {Attempt} of {MaxAttempts}): {Problem}", key, vmId, attempt, MaxAttempts, lastProblem);
            if (attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 75) * attempt), timeProvider, cancellationToken).ConfigureAwait(false);
            }
        }

        return contended($"holder lease stayed locked after {MaxAttempts} attempts: {lastProblem}");
    }

    private static bool TryRunOnce<TResult>(string path, SharedVolumeKey key, Guid vmId, TimeSpan ttl, Func<FileState, Plan<TResult>> decide, out TResult result)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.ReadWrite, Share = FileShare.Delete, Options = FileOptions.WriteThrough });
        }
        catch (FileNotFoundException)
        {
            return TryCreate(path, decide(new MissingFile()), out result);
        }

        using (stream)
        {
            var plan = decide(ReadState(stream, key, vmId, ttl));
            switch (plan.Action)
            {
                case Action.Write:
                    Overwrite(stream, plan.NewLease!);
                    break;
                case Action.Delete:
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
            using var created = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None, Options = FileOptions.WriteThrough });
            Overwrite(created, plan.NewLease!);
            return true;
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorFileExists or ErrorAlreadyExists)
        {
            return false;
        }
    }

    private static FileState ReadState(FileStream stream, SharedVolumeKey key, Guid vmId, TimeSpan ttl)
    {
        var heldUntil = new DateTimeOffset(File.GetLastWriteTimeUtc(stream.SafeFileHandle), TimeSpan.Zero) + ttl;
        if (stream.Length is 0 or > MaxLeaseFileBytes)
        {
            return new CorruptFile($"holder lease file is {stream.Length} bytes", heldUntil);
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
            return new CorruptFile($"holder lease file is not valid JSON: {ex.Message}", heldUntil);
        }

        return lease switch
        {
            null => new CorruptFile("holder lease file is null", heldUntil),
            _ when lease.VolumeId != key.Name || lease.Pool != key.Pool => new CorruptFile($"holder lease file names volume {lease.Pool}/{lease.VolumeId}", heldUntil),
            _ when lease.OwnerVmId != vmId => new CorruptFile($"holder lease file names owner {lease.OwnerVmId}, not the VM it is named after", heldUntil),
            _ when lease.Generation < 1 => new CorruptFile($"holder lease file has generation {lease.Generation}", heldUntil),
            _ => new ValidFile(lease),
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
}
