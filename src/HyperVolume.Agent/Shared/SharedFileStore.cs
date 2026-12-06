using System.Diagnostics;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

public sealed record SharedRecordAbsent;

public sealed record SharedRecordFound(SharedVolumeRecord Record);

/// <summary>The file exists but can't be read or isn't a valid record for this volume ("can't tell": never "absent").</summary>
public sealed record SharedRecordUnreadable(string Reason);

public union SharedRecordRead(SharedRecordAbsent, SharedRecordFound, SharedRecordUnreadable);

public sealed record ClusterRecordFound(SharedClusterRecord Record);

public union ClusterRecordRead(SharedRecordAbsent, ClusterRecordFound, SharedRecordUnreadable);

/// <summary>This process holds the volume's <c>volume.lock</c> until <see cref="Handle"/> is disposed.</summary>
public sealed record SharedLockHeld(IDisposable Handle);

/// <summary>Another host or request held <c>volume.lock</c> for the whole timeout (the request answers <c>notReady</c>).</summary>
public sealed record SharedLockBusy(string Reason);

/// <summary>The volume's folder doesn't exist (the lock never creates it).</summary>
public sealed record SharedLockFolderMissing;

public union SharedLockResult(SharedLockHeld, SharedLockBusy, SharedLockFolderMissing);

/// <summary>
/// File access for shared volumes (plan 07 D3, D11): <c>volume.json</c> and <c>cluster.json</c> are read without a lock,
/// opened sharing read, write and delete (so a reader never blocks a write), and written as a temp file (protected
/// SYSTEM + Administrators DACL, as key files, so Hyper-V's folder ACL rewrite on first attach never opens them up) moved
/// over the old one, so a reader always sees a whole file. <c>volume.lock</c> is the cross-host lock every write takes.
/// </summary>
public static class SharedFileStore
{
    /// <summary>The cluster record's limit: below the 64 KB wire line with the envelope and the key.</summary>
    public const int MaxClusterRecordBytes = 48 * 1024;

    private const int Attempts = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    /// <summary>Three-way read of <c>volume.json</c>: absent (file or folder not found) / a valid record for <paramref name="key"/> / can't tell.</summary>
    public static SharedRecordRead ReadRecord(string path, SharedVolumeKey key) =>
        ParseRecord(ReadBytesAsync(path, SharedVolumeRecord.MaxBytes, SleepDelay, CancellationToken.None).GetAwaiter().GetResult(), key);

    /// <summary><see cref="ReadRecord"/> for async callers: a sharing violation's retries wait with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public static async Task<SharedRecordRead> ReadRecordAsync(string path, SharedVolumeKey key, CancellationToken cancellationToken = default) =>
        ParseRecord(await ReadBytesAsync(path, SharedVolumeRecord.MaxBytes, AsyncDelay, cancellationToken).ConfigureAwait(false), key);

    /// <summary>Three-way read of a pool's <c>cluster.json</c> (no lock).</summary>
    public static ClusterRecordRead ReadClusterRecord(string path) =>
        ParseClusterRecord(ReadBytesAsync(path, MaxClusterRecordBytes, SleepDelay, CancellationToken.None).GetAwaiter().GetResult());

    /// <summary><see cref="ReadClusterRecord"/> for async callers.</summary>
    public static async Task<ClusterRecordRead> ReadClusterRecordAsync(string path, CancellationToken cancellationToken = default) =>
        ParseClusterRecord(await ReadBytesAsync(path, MaxClusterRecordBytes, AsyncDelay, cancellationToken).ConfigureAwait(false));

    private static SharedRecordRead ParseRecord((byte[]? Bytes, string? Problem) read, SharedVolumeKey key)
    {
        switch (read)
        {
            case (null, null):
                return new SharedRecordAbsent();
            case (null, { } problem):
                return new SharedRecordUnreadable(problem);
            case ({ } bytes, _):
                try
                {
                    var record = JsonSerializer.Deserialize(bytes, SharedJsonContext.Default.SharedVolumeRecord);
                    return record switch
                    {
                        null => new SharedRecordUnreadable("volume.json is null"),
                        _ when record.SchemaVersion < 1 => new SharedRecordUnreadable($"volume.json has schemaVersion {record.SchemaVersion}"),
                        _ when record.Pool != key.Pool || record.Name != key.Name => new SharedRecordUnreadable($"volume.json names volume {record.Pool}/{record.Name}"),
                        _ when record.Kind != (key.IsHeartbeat ? SharedRecordKind.O2hb : SharedRecordKind.Ocfs2) => new SharedRecordUnreadable($"volume.json has kind {record.Kind}"),
                        _ when record.SizeBytes < 1 || record.Slots < 1 => new SharedRecordUnreadable("volume.json has no size or slots"),
                        _ when record.Members.Any(m => !SharedVolumeFiles.IsMemberFileName(m)) => new SharedRecordUnreadable("volume.json lists a member that isn't disk_<GUID>.avhdx"),
                        _ => new SharedRecordFound(record),
                    };
                }
                catch (JsonException ex)
                {
                    return new SharedRecordUnreadable($"volume.json is not valid: {ex.Message}");
                }
        }
    }

    private static ClusterRecordRead ParseClusterRecord((byte[]? Bytes, string? Problem) read)
    {
        switch (read)
        {
            case (null, null):
                return new SharedRecordAbsent();
            case (null, { } problem):
                return new SharedRecordUnreadable(problem);
            case ({ } bytes, _):
                try
                {
                    return JsonSerializer.Deserialize(bytes, SharedJsonContext.Default.SharedClusterRecord) is { } record
                        ? new ClusterRecordFound(record)
                        : new SharedRecordUnreadable("cluster.json is null");
                }
                catch (JsonException ex)
                {
                    return new SharedRecordUnreadable($"cluster.json is not valid: {ex.Message}");
                }
        }
    }

    public static byte[] Serialize(SharedVolumeRecord record) => JsonSerializer.SerializeToUtf8Bytes(record, SharedJsonContext.Default.SharedVolumeRecord);

    public static byte[] Serialize(SharedClusterRecord record) => JsonSerializer.SerializeToUtf8Bytes(record, SharedJsonContext.Default.SharedClusterRecord);

    /// <summary>Writes <c>volume.json</c> atomically. Null = written; otherwise why not (for the log).</summary>
    public static string? WriteRecord(string path, SharedVolumeRecord record) => WriteAtomic(path, Serialize(record));

    /// <summary><see cref="WriteRecord"/> for async callers.</summary>
    public static Task<string?> WriteRecordAsync(string path, SharedVolumeRecord record, CancellationToken cancellationToken = default) =>
        WriteAtomicAsync(path, Serialize(record), cancellationToken);

    /// <summary>
    /// Writes <paramref name="content"/> to a temp file beside <paramref name="path"/> (write-through, flushed, given the
    /// protected DACL), then moves it over <paramref name="path"/>, retrying a sharing violation briefly with jitter (a
    /// reader on another node). Null = written; otherwise the reason. The temp file never survives a failure.
    /// </summary>
    public static string? WriteAtomic(string path, byte[] content) =>
        WriteAtomicAsync(path, content, SleepDelay, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary><see cref="WriteAtomic"/> for async callers: the retries wait with <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</summary>
    public static Task<string?> WriteAtomicAsync(string path, byte[] content, CancellationToken cancellationToken = default) =>
        WriteAtomicAsync(path, content, AsyncDelay, cancellationToken);

    private static async Task<string?> WriteAtomicAsync(string path, byte[] content, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        var temp = SharedVolumeFiles.TempPathFor(path);
        var moved = false;
        try
        {
            using (var stream = new FileStream(temp, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough }))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            Protect(temp);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    moved = true;
                    return null;
                }
                catch (Exception ex) when (attempt < Attempts && (ex is UnauthorizedAccessException || (ex is IOException io && IsContention(io))))
                {
                    await delay(TimeSpan.FromMilliseconds(Random.Shared.Next(20, 80) * attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        finally
        {
            // The temp file never survives anything but a successful move (a failure, an exception, a cancellation).
            if (!moved)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>The CLI's (synchronous) retry wait: the returned task is already complete.</summary>
    internal static readonly Func<TimeSpan, CancellationToken, Task> SleepDelay = (wait, _) =>
    {
        Thread.Sleep(wait);
        return Task.CompletedTask;
    };

    /// <summary>The service's retry wait: never blocks a thread.</summary>
    internal static readonly Func<TimeSpan, CancellationToken, Task> AsyncDelay = Task.Delay;

    /// <summary>
    /// Takes <c>volume.lock</c> in <paramref name="folder"/>: <see cref="FileShare.None"/> + <see cref="FileOptions.DeleteOnClose"/>
    /// (the <c>_quota.lock</c> pattern: the CSV decides who holds it, cluster-wide; a dead holder's handle goes with it).
    /// Busy (a sharing violation, or access denied while the file still exists: a lock just released on another node is
    /// delete-pending) is retried with jitter for <paramref name="timeout"/> (5 s), then <see cref="SharedLockBusy"/>. A
    /// missing folder is <see cref="SharedLockFolderMissing"/>: the folder is never created here.
    /// </summary>
    public static async Task<SharedLockResult> LockAsync(string folder, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var path = Path.Combine(folder, SharedVolumeFiles.LockFileName);
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        var elapsed = Stopwatch.StartNew();
        string? last = null;
        while (true)
        {
            try
            {
                return new SharedLockHeld(new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    Options = FileOptions.DeleteOnClose,
                }));
            }
            catch (DirectoryNotFoundException)
            {
                return new SharedLockFolderMissing();
            }
            catch (UnauthorizedAccessException ex) when (File.Exists(path))
            {
                last = ex.Message;
            }
            catch (UnauthorizedAccessException ex)
            {
                return new SharedLockBusy($"volume.lock can't be created: {ex.Message}");
            }
            catch (IOException ex) when (ex is not (FileNotFoundException or PathTooLongException))
            {
                // A sharing violation on Windows; .NET elsewhere reports its emulated share lock differently.
                last = ex.Message;
            }

            if (elapsed.Elapsed >= limit)
            {
                return new SharedLockBusy($"volume.lock is held by another request or host ({last})");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 150)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads a file (no lock: sharing read, write and delete), retrying a sharing violation briefly. (null, null) = not
    /// found (file or folder); (null, reason) = can't tell; larger than <paramref name="maxBytes"/> or empty = can't tell.
    /// </summary>
    private static async Task<(byte[]? Bytes, string? Problem)> ReadBytesAsync(string path, int maxBytes, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken cancellationToken)
    {
        string? last = null;
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length is 0 || stream.Length > maxBytes)
                {
                    return (null, $"{Path.GetFileName(path)} is {stream.Length} bytes");
                }

                var buffer = new byte[stream.Length];
                stream.ReadExactly(buffer);
                return (buffer, null);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return (null, null);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException io && IsContention(io)))
            {
                last = ex.Message;
            }
            catch (IOException ex)
            {
                return (null, ex.Message);
            }

            await delay(TimeSpan.FromMilliseconds(Random.Shared.Next(10, 40) * attempt), cancellationToken).ConfigureAwait(false);
        }

        return (null, $"{Path.GetFileName(path)} stayed locked: {last}");
    }

    private static void Protect(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            new FileInfo(path).SetAccessControl(PoolKeyFiles.RestrictedFileSecurity());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or SystemException)
        {
            // Best effort, as for key files.
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsContention(IOException ex) => (ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation;
}
