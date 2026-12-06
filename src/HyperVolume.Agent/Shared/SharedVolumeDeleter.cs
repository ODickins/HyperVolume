using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Shared;

/// <summary>The volume is gone (or its folder already was: <see cref="Existed"/> false).</summary>
public sealed record SharedDeleted(bool Existed, IReadOnlyList<string> RemovedFiles);

/// <summary>Holder lease files exist (live, expired or corrupt): nothing deleted.</summary>
public sealed record SharedDeleteHeld(IReadOnlyList<string> LeaseFiles);

/// <summary>A VM on this host has the volume attached (any state): nothing deleted.</summary>
public sealed record SharedDeleteAttachedHere(string VmName);

/// <summary>The folder holds files the agent didn't record: nothing deleted.</summary>
public sealed record SharedDeleteUnexpected(IReadOnlyList<string> Files);

/// <summary>The <c>.vhds</c> is open somewhere (a sharing violation): stopped before anything was deleted.</summary>
public sealed record SharedDeleteInUse(string Reason);

/// <summary>Can't tell (lock busy, listing failed, record unreadable): retry.</summary>
public sealed record SharedDeleteNotReady(string Reason);

/// <summary>A delete step failed after something was deleted: retry finishes it (a half-deleted folder).</summary>
public sealed record SharedDeleteFailed(string Reason);

public union SharedDeleteOutcome(SharedDeleted, SharedDeleteHeld, SharedDeleteAttachedHere, SharedDeleteUnexpected, SharedDeleteInUse, SharedDeleteNotReady, SharedDeleteFailed);

/// <summary>What a VM listing says about the volume on this host: none, a VM's name, or why it couldn't be listed.</summary>
public sealed record SharedAttachmentCheck(string? AttachedTo, string? ListingProblem);

/// <summary>
/// The shared delete rules (plan 07 D6), the only code that deletes a <c>disk.vhds</c> or a VHD Set member: used by
/// <c>deleteSharedVolume</c> and the host command <c>shared delete-o2hb</c>. The whole delete runs under
/// <c>volume.lock</c> (the caller holds the volume's <c>SharedVolumeLocks</c> entry): refused while <b>any</b> holder lease
/// file exists or a VM on this host has the volume; a file not recorded → refused; then the <c>.vhds</c> first (a sharing
/// violation stops it: <see cref="SharedDeleteInUse"/>), then the recorded members, <c>volume.json</c>, the cluster record
/// (heartbeat folder only), the lock and the folder. A folder with no <c>.vhds</c> and no members counts as deleted (a
/// retry finishes a half-deleted one). A folder already gone is <see cref="SharedDeleted"/> and is never created. Never
/// relies on Hyper-V's open handle (unverified for VHD Sets).
/// </summary>
public static class SharedVolumeDeleter
{
    private const int FolderDeleteAttempts = 4;

    public static async Task<SharedDeleteOutcome> DeleteAsync(
        string root,
        SharedVolumeKey key,
        Func<CancellationToken, Task<SharedAttachmentCheck>> attachedHere,
        CancellationToken cancellationToken,
        TimeSpan? lockTimeout = null,
        Func<string, VolumeFileStat>? stat = null)
    {
        var statFile = stat ?? VolumeFiles.Stat;
        var folder = SharedVolumeFiles.VolumeFolder(root, key);
        IDisposable volumeLock;
        switch ((await SharedFileStore.LockAsync(folder, cancellationToken, lockTimeout).ConfigureAwait(false)).Value)
        {
            case SharedLockFolderMissing:
                return new SharedDeleted(Existed: false, []);
            case SharedLockBusy busy:
                return new SharedDeleteNotReady(busy.Reason);
            case SharedLockHeld held:
                volumeLock = held.Handle;
                break;
            default:
                return new SharedDeleteNotReady("unexpected lock result");
        }

        var lockOpen = true;
        try
        {
            List<string> files;
            HashSet<string> subfolders;
            try
            {
                var entries = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList();
                files = [.. entries.Select(e => e.Name)];
                subfolders = [.. entries.Where(e => e is DirectoryInfo || e.Attributes.HasFlag(FileAttributes.ReparsePoint)).Select(e => e.Name)];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SharedDeleteNotReady($"the volume folder can't be listed: {ex.Message}");
            }

            var leases = files.Where(f => f.EndsWith(SharedVolumeFiles.LeaseExtension, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToList();
            if (leases.Count > 0)
            {
                return new SharedDeleteHeld(leases);
            }

            var attached = await attachedHere(cancellationToken).ConfigureAwait(false);
            if (attached.ListingProblem is { } problem)
            {
                return new SharedDeleteNotReady(problem);
            }

            if (attached.AttachedTo is { } vm)
            {
                return new SharedDeleteAttachedHere(vm);
            }

            IReadOnlyList<string> members;
            bool recordPresent;
            switch ((await SharedFileStore.ReadRecordAsync(Path.Combine(folder, SharedVolumeFiles.RecordFileName), key, cancellationToken).ConfigureAwait(false)).Value)
            {
                case SharedRecordFound found:
                    members = found.Record.Members;
                    recordPresent = true;
                    break;
                case SharedRecordAbsent:
                    members = [];
                    recordPresent = false;
                    break;
                case SharedRecordUnreadable unreadable:
                    return new SharedDeleteNotReady(unreadable.Reason);
                default:
                    return new SharedDeleteNotReady("unexpected record state");
            }

            // Without a record nothing proves a disk.vhds or a member is this volume's: both are unexpected then (a
            // half-deleted folder has neither: the .vhds goes first, the record last).
            var unexpected = files
                .Where(f => !SharedVolumeFiles.IsKnownFile(f, [.. members], key.IsHeartbeat)
                    || subfolders.Contains(f)
                    || (!recordPresent && (string.Equals(f, SharedVolumeFiles.DiskFileName, StringComparison.OrdinalIgnoreCase) || SharedVolumeFiles.IsMemberFileName(f))))
                .Order(StringComparer.Ordinal).ToList();
            if (unexpected.Count > 0)
            {
                return new SharedDeleteUnexpected(unexpected);
            }

            var removed = new List<string>();
            switch (statFile(Path.Combine(folder, SharedVolumeFiles.DiskFileName)).Value)
            {
                case VolumeFileStatFailed failed:
                    return new SharedDeleteNotReady($"whether disk.vhds exists can't be told: {failed.Reason}");
                case VolumeFileFound:
                    try
                    {
                        File.Delete(Path.Combine(folder, SharedVolumeFiles.DiskFileName));
                        removed.Add(SharedVolumeFiles.DiskFileName);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A sharing violation (open somewhere) or anything else: stopped before anything was deleted.
                        return new SharedDeleteInUse(ex.Message);
                    }

                    break;
            }

            var rest = members
                .Concat(files.Where(f => SharedVolumeFiles.IsTempOf(f, SharedVolumeFiles.RecordFileName) || SharedVolumeFiles.IsTempOf(f, SharedVolumeFiles.ClusterRecordFileName)))
                .Concat(key.IsHeartbeat ? [SharedVolumeFiles.RecordFileName, SharedVolumeFiles.ClusterRecordFileName] : new[] { SharedVolumeFiles.RecordFileName });
            foreach (var name in rest)
            {
                var path = Path.Combine(folder, name);
                try
                {
                    switch (statFile(path).Value)
                    {
                        case VolumeFileStatFailed failed:
                            return new SharedDeleteFailed($"whether {name} exists can't be told ({failed.Reason}; deleted so far: {string.Join(", ", removed)}); retry to finish");
                        case VolumeFileFound:
                            File.Delete(path);
                            removed.Add(name);
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new SharedDeleteFailed($"{ex.Message} (deleted so far: {string.Join(", ", removed)}); retry to finish");
                }
            }

            // The lock file goes with its handle (DeleteOnClose), then the folder (retried briefly: the lock file's
            // delete can still be pending on a CSV node for a moment).
            volumeLock.Dispose();
            lockOpen = false;
            for (var attempt = 1; attempt <= FolderDeleteAttempts; attempt++)
            {
                try
                {
                    Directory.Delete(folder, recursive: false);
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    break;
                }
                catch (Exception ex) when (attempt < FolderDeleteAttempts && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Something appeared meanwhile (another host took the lock again, a new holder): the volume's files are gone.
                }
            }

            return new SharedDeleted(Existed: true, removed);
        }
        finally
        {
            if (lockOpen)
            {
                volumeLock.Dispose();
            }
        }
    }
}
