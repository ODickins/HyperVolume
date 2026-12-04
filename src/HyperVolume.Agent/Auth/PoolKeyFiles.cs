using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Auth;

/// <summary>
/// A pool's keys from <c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.json</c>. <see cref="ToString"/> never prints the keys: never log one,
/// any part of one, or a hash of one.
/// </summary>
public sealed record PoolKey(string AuthKey, DateTimeOffset AuthKeyCreatedUtc, string? PreviousAuthKey, DateTimeOffset? PreviousAuthKeyExpiresUtc)
{
    /// <summary>True while the previous key (after a rotation) is still accepted.</summary>
    public bool PreviousInGrace(DateTimeOffset now) =>
        PreviousAuthKey is not null && PreviousAuthKeyExpiresUtc is { } expires && now < expires;

    /// <summary>The same keys without a previous key whose grace period is over (dropped whenever the file is written).</summary>
    public PoolKey WithoutExpiredPrevious(DateTimeOffset now) =>
        PreviousAuthKey is not null && !PreviousInGrace(now) ? this with { PreviousAuthKey = null, PreviousAuthKeyExpiresUtc = null } : this;

    public override string ToString() =>
        $"PoolKey {{ AuthKeyCreatedUtc = {AuthKeyCreatedUtc:o}, PreviousAuthKeyExpiresUtc = {PreviousAuthKeyExpiresUtc:o}, keys redacted }}";
}

/// <summary>
/// The pool's key file was read (or written). <see cref="Created"/>: this call created it. <see cref="Acl"/>: the ACL
/// verdict taken through the same handle the key was read from (R3-003), or null when the read wasn't asked to check it.
/// </summary>
public sealed record PoolKeyFound(PoolKey Key, bool Created = false, PoolKeyAclResult? Acl = null);

/// <summary>No key file for the pool in <c>_keys</c> (or no <c>_keys</c> folder).</summary>
public sealed record PoolKeyMissing;

/// <summary>The file exists but can't be read or parsed. Never overwritten automatically: a human has to look at it.</summary>
public sealed record PoolKeyUnreadable(string Reason);

/// <summary>Another process (another host rotating or creating the key) holds the file open; try again shortly.</summary>
public sealed record PoolKeyBusy(string Reason);

/// <summary>
/// A new key file couldn't be written (temp file write, disk full, access denied on <c>_keys</c>, a failed move).
/// The existing key file, if any, is unchanged and still valid: never a reason to remove it.
/// </summary>
public sealed record PoolKeyWriteFailed(string Reason);

/// <summary>
/// The key file was read but isn't trusted: others can modify or own it, or its ACL can't be checked (see
/// <c>PoolKeyStore</c>), or the <c>_keys</c> folder it is in isn't restricted. Requests get <c>poolKeyUnavailable</c>.
/// Only the agent's store returns this.
/// </summary>
public sealed record PoolKeyUntrusted(string Reason);

/// <summary>
/// The pool folder or the <c>_keys</c> folder isn't there and can't be created right now (VHDX root unavailable, marker
/// missing, an I/O error), so there is no key file to read or create. Only the agent's request-path load returns this (R3-006); requests get the retryable
/// <c>vhdRootUnavailable</c>, as when the root itself is unavailable.
/// </summary>
public sealed record PoolKeyFolderUnavailable(string Reason);

public union PoolKeyResult(PoolKeyFound, PoolKeyMissing, PoolKeyUnreadable, PoolKeyBusy, PoolKeyWriteFailed, PoolKeyUntrusted, PoolKeyFolderUnavailable);

/// <summary><see cref="PoolKeyFiles.Delete"/> ran: whether a key file was there, and how many leftover temp files went with it.</summary>
public sealed record PoolKeyDeleted(bool Existed, int TempsRemoved);

/// <summary><see cref="PoolKeyFiles.Delete"/>: done, the key lock busy, or the file couldn't be deleted (it is unchanged).</summary>
public union PoolKeyDeleteResult(PoolKeyDeleted, PoolKeyBusy, PoolKeyWriteFailed);

/// <summary>
/// Rotation refused: the previous key is still accepted until <see cref="PreviousExpiresUtc"/>. Rotating again would
/// drop it at once (nodes still on it would be refused); pass <c>force</c> to do it anyway.
/// </summary>
public sealed record PoolKeyPreviousInGrace(DateTimeOffset PreviousExpiresUtc);

public union PoolKeyRotateResult(PoolKeyFound, PoolKeyMissing, PoolKeyUnreadable, PoolKeyBusy, PoolKeyPreviousInGrace, PoolKeyWriteFailed);

/// <summary>
/// <c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.json</c> (<c>_keys\_default.json</c> for the default pool):
/// <c>{authKey, authKeyCreatedUtc, previousAuthKey, previousAuthKeyExpiresUtc}</c>. Not in the pool folder: Hyper-V
/// re-permissions a pool folder when it attaches a disk from it (verified on a real host), and the key would inherit that.
/// Every method takes the pool folder's path (<c>&lt;VhdRoot&gt;\&lt;pool folder&gt;</c>) and derives the key's paths
/// from it. Never written in place: created and rotated by writing a flushed temp file (<c>&lt;pool folder&gt;.json.&lt;guid&gt;.tmp</c>)
/// and moving it into place, so readers and crashes never see an empty or partial file; each version gets its own
/// protected DACL (SYSTEM + Administrators, owner Administrators). Creation and rotation are serialised by
/// <c>_keys\&lt;pool folder&gt;.lock</c>, so racing creators end up with exactly one key (a later one finds the file and
/// reads it). An unreadable file is never replaced. Reasons in results never quote file content (it could contain a key).
/// </summary>
public static class PoolKeyFiles
{
    /// <summary>The key file's extension: <c>_keys\&lt;pool folder&gt;.json</c>.</summary>
    public const string KeyExtension = ".json";

    /// <summary>The rotation lock's extension: <c>_keys\&lt;pool folder&gt;.lock</c> (see <see cref="Rotate(string, DateTimeOffset, TimeSpan, bool)"/>).</summary>
    public const string LockExtension = ".lock";

    private const int MaxBytes = 64 * 1024;
    private const int MaxKeyLength = 256;
    private const int Attempts = 5;

    /// <summary>The VHDX root a pool folder path is in.</summary>
    public static string RootOf(string poolPath) =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(poolPath)) ?? throw new ArgumentException($"'{poolPath}' is not a pool folder path", nameof(poolPath));

    /// <summary>The pool folder's name (<c>_default</c> or a normalised pool name).</summary>
    public static string PoolFolderOf(string poolPath) => Path.GetFileName(Path.TrimEndingDirectorySeparator(poolPath));

    /// <summary><c>&lt;VhdRoot&gt;\_keys</c> for the pool folder <paramref name="poolPath"/>.</summary>
    public static string KeysFolderFor(string poolPath) => Volumes.VolumeFiles.KeysFolderPath(RootOf(poolPath));

    /// <summary><c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.json</c>.</summary>
    public static string PathFor(string poolPath) => Path.Combine(KeysFolderFor(poolPath), PoolFolderOf(poolPath) + KeyExtension);

    /// <summary><c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.lock</c>: the pool's key create/rotate lock.</summary>
    public static string LockPathFor(string poolPath) => Path.Combine(KeysFolderFor(poolPath), PoolFolderOf(poolPath) + LockExtension);

    /// <summary>The search pattern for the pool's temp files in <c>_keys</c> (<c>&lt;pool folder&gt;.json.*.tmp</c>).</summary>
    public static string TempPatternFor(string poolPath) => PoolFolderOf(poolPath) + KeyExtension + ".*.tmp";

    /// <summary>
    /// Creates <c>&lt;VhdRoot&gt;\_keys</c> if it doesn't exist, with <paramref name="creator"/> (production: SYSTEM +
    /// Administrators only, inheritance disabled, owner Administrators), and only while the root's marker exists (the
    /// caller has checked the root is available): with a CSV offline its path can resolve to the system drive. An
    /// existing folder is left as it is; the key ACL check decides whether it can be trusted.
    /// </summary>
    public static Pools.PoolFolderResult EnsureKeysFolder(string root, Pools.IPoolFolderCreator creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        var folder = Volumes.VolumeFiles.KeysFolderPath(root);
        try
        {
            if (Directory.Exists(folder))
            {
                return new Pools.PoolFolderReady(folder, Created: false);
            }

            var marker = Storage.VhdRootMarker.PathFor(root);
            if (!File.Exists(marker))
            {
                return new Pools.PoolFolderUnavailable($"the VHDX root marker '{marker}' is missing");
            }

            creator.Create(folder);
            return new Pools.PoolFolderReady(folder, Created: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Pools.PoolFolderUnavailable($"cannot create '{folder}': {ex.Message}");
        }
    }

    /// <summary>A new key: a random (v4) UUID, lowercase with dashes.</summary>
    public static string NewKey() => Guid.NewGuid().ToString("D");

    /// <summary>
    /// Reads the key file, retrying while it is busy or empty (blocking back-off: CLI and create/rotate only). With
    /// <paramref name="verifyAcl"/>, the ACL is checked through the handle the key was read from and returned in
    /// <see cref="PoolKeyFound.Acl"/>.
    /// </summary>
    public static PoolKeyResult Read(string poolPath, Func<FileStream, PoolKeyAclResult>? verifyAcl = null)
    {
        PoolKeyResult last = new PoolKeyMissing();
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            if (ReadOnce(poolPath, verifyAcl, out last))
            {
                return last;
            }

            if (attempt < Attempts)
            {
                Backoff(attempt);
            }
        }

        return last;
    }

    /// <summary>
    /// <see cref="Read"/> for the request path: the back-off between attempts is a <see cref="Task.Delay(TimeSpan, CancellationToken)"/>,
    /// so a busy file never blocks a thread-pool thread.
    /// </summary>
    public static Task<PoolKeyResult> ReadAsync(string poolPath, CancellationToken cancellationToken) =>
        ReadAsync(poolPath, verifyAcl: null, cancellationToken);

    /// <inheritdoc cref="ReadAsync(string, CancellationToken)"/>
    /// <param name="verifyAcl">Checks the ACL through the handle the key is read from (see <see cref="Read"/>).</param>
    public static async Task<PoolKeyResult> ReadAsync(string poolPath, Func<FileStream, PoolKeyAclResult>? verifyAcl, CancellationToken cancellationToken)
    {
        PoolKeyResult last = new PoolKeyMissing();
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            if (ReadOnce(poolPath, verifyAcl, out last))
            {
                return last;
            }

            if (attempt < Attempts)
            {
                await Task.Delay(BackoffDelay(attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        return last;
    }

    /// <summary>One attempt. True when <paramref name="result"/> is final; false when it is worth retrying (busy or empty).</summary>
    private static bool ReadOnce(string poolPath, Func<FileStream, PoolKeyAclResult>? verifyAcl, out PoolKeyResult result)
    {
        var path = PathFor(poolPath);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length == 0)
            {
                // Left empty by an older in-place write, or by a human: retry, then report it.
                result = new PoolKeyUnreadable($"'{path}' is empty");
                return false;
            }

            result = Parse(ReadAll(stream), path);
            if (verifyAcl is not null && result.Value is PoolKeyFound found)
            {
                // R3-003: the verdict comes from this handle, so it is about exactly the file the key was read from.
                result = found with { Acl = verifyAcl(stream) };
            }

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            result = new PoolKeyMissing();
            return true;
        }
        catch (UnauthorizedAccessException ex)
        {
            result = new PoolKeyUnreadable($"cannot read '{path}': {ex.Message}");
            return true;
        }
        catch (IOException ex)
        {
            // A sharing violation: another host has it open exclusively.
            result = new PoolKeyBusy($"'{path}' is open elsewhere ({ex.Message})");
            return false;
        }
    }

    /// <summary>
    /// Creates the file with a new key if it doesn't exist. Under the pool's <c>.lock</c> (the rotation lock), the content
    /// is written and flushed to a temp file, then moved into place without overwriting, so a crash never leaves an empty
    /// or partial key file, and racing agents end up with exactly one key: whoever gets the lock second finds the file and
    /// reads it. (The lock, not the move, decides the race: a no-overwrite move is atomic on NTFS but is check-then-rename
    /// in .NET on Linux.) An existing key is never replaced here. <c>_keys</c> must exist (<see cref="EnsureKeysFolder"/>);
    /// without it the result is <see cref="PoolKeyMissing"/>.
    /// </summary>
    public static PoolKeyResult Create(string poolPath, DateTimeOffset now) => Create(poolPath, now, beforeCommit: null);

    /// <param name="beforeCommit">Test hook: runs after the temp file is written, before it is moved into place.</param>
    internal static PoolKeyResult Create(string poolPath, DateTimeOffset now, Action? beforeCommit)
    {
        var path = PathFor(poolPath);
        if (File.Exists(path))
        {
            return Read(poolPath);
        }

        if (TryLock(poolPath, out var keyLock) is { } lockFailure)
        {
            // Busy: another agent is creating (or rotating) it right now; its file is there once it lets go.
            return File.Exists(path) ? Read(poolPath) : lockFailure;
        }

        using (keyLock)
        {
            SweepStaleTemps(poolPath);
            if (File.Exists(path))
            {
                return Read(poolPath);
            }

            var key = new PoolKey(NewKey(), now, null, null);
            var temp = TempPathFor(poolPath);
            try
            {
                if (WriteTemp(temp, key, path) is { } writeFailed)
                {
                    return writeFailed;
                }

                beforeCommit?.Invoke();
                File.Move(temp, path, overwrite: false);
                return new PoolKeyFound(key, Created: true);
            }
            catch (DirectoryNotFoundException)
            {
                return new PoolKeyMissing();
            }
            catch (IOException) when (File.Exists(path))
            {
                // Created meanwhile by something that doesn't take the lock: never replaced, use it.
                return Read(poolPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new PoolKeyWriteFailed($"cannot create '{path}': {ex.Message}");
            }
            finally
            {
                DeleteQuietly(temp);
            }
        }
    }

    /// <summary>
    /// <c>auth rotate-key</c>: a new current key; the old one becomes the previous key until <paramref name="now"/> +
    /// <paramref name="grace"/>. Serialised across hosts by the pool's <c>.lock</c> in <c>_keys</c> (an exclusive
    /// <see cref="FileShare.None"/> handle, see <see cref="TryLock"/>); under it the file is re-read, the new content
    /// written and flushed to a temp file, then moved over the key file. A crash at any point leaves either the old
    /// or the new file, never an empty or partial one. Refuses a missing or unreadable file, and (unless
    /// <paramref name="force"/>) a file whose previous key is still in its grace period: rotating again would drop it at
    /// once, refusing nodes that haven't picked up the current key yet.
    /// </summary>
    public static PoolKeyRotateResult Rotate(string poolPath, DateTimeOffset now, TimeSpan grace, bool force = false) =>
        Rotate(poolPath, now, grace, force, beforeCommit: null);

    /// <param name="beforeCommit">Test hook: runs after the temp file is written, before it replaces the key file.</param>
    /// <param name="move">Test hook: replaces the key file with the temp file (default: <see cref="File.Move(string, string, bool)"/> with overwrite).</param>
    internal static PoolKeyRotateResult Rotate(string poolPath, DateTimeOffset now, TimeSpan grace, bool force, Action? beforeCommit, Action<string, string>? move = null)
    {
        var path = PathFor(poolPath);
        if (!File.Exists(path))
        {
            return new PoolKeyMissing();
        }

        if (TryLock(poolPath, out var rotationLock) is { } lockFailure)
        {
            return ToRotateResult(lockFailure);
        }

        using (rotationLock)
        {
            SweepStaleTemps(poolPath);
            var read = Read(poolPath);
            if (read.Value is not PoolKeyFound { Key: var current })
            {
                return ToRotateResult(read);
            }

            if (!force && current.PreviousInGrace(now))
            {
                return new PoolKeyPreviousInGrace(current.PreviousAuthKeyExpiresUtc!.Value);
            }

            var rotated = new PoolKey(NewKey(), now, current.AuthKey, now + grace).WithoutExpiredPrevious(now);
            var temp = TempPathFor(poolPath);
            try
            {
                if (WriteTemp(temp, rotated, path) is { } writeFailed)
                {
                    return writeFailed;
                }

                beforeCommit?.Invoke();
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        (move ?? MoveReplacing)(temp, path);
                        return new PoolKeyFound(rotated);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        return new PoolKeyMissing();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // A reader without FileShare.Delete (another host, antivirus, backup) has it open: Windows reports
                        // that as a sharing violation or as access denied. Retry, then report busy (the old key is intact).
                        if (attempt >= Attempts)
                        {
                            return new PoolKeyBusy($"'{path}' could not be replaced; it is open elsewhere or access was denied ({ex.Message})");
                        }

                        Backoff(attempt);
                    }
                }
            }
            catch (DirectoryNotFoundException)
            {
                return new PoolKeyMissing();
            }
            finally
            {
                DeleteQuietly(temp);
            }
        }
    }

    private static void MoveReplacing(string source, string destination) => File.Move(source, destination, overwrite: true);

    /// <summary>Writes the temp file; a failure there is a <see cref="PoolKeyWriteFailed"/> (the key file is untouched).</summary>
    private static PoolKeyWriteFailed? WriteTemp(string temp, PoolKey key, string path)
    {
        try
        {
            WriteNew(temp, key);
            return null;
        }
        catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) and not DirectoryNotFoundException)
        {
            return new PoolKeyWriteFailed($"cannot write a new version of '{path}': {ex.Message}");
        }
    }

    private static PoolKeyRotateResult ToRotateResult(PoolKeyResult result) => result.Value switch
    {
        PoolKeyFound found => found,
        PoolKeyMissing missing => missing,
        PoolKeyBusy busy => busy,
        PoolKeyUnreadable unreadable => unreadable,
        PoolKeyWriteFailed writeFailed => writeFailed,
        _ => new PoolKeyUnreadable("unexpected key file result"),
    };

    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false };

    /// <summary>
    /// Parses the file's JSON. Problems are described without quoting content. Never throws for bad content: a duplicate
    /// property (e.g. a hand-edit that left two <c>authKey</c>s) is unreadable like any other bad file.
    /// </summary>
    public static PoolKeyResult Parse(string text, string path)
    {
        try
        {
            return ParseObject(text, path);
        }
        catch (JsonException ex)
        {
            return new PoolKeyUnreadable($"'{path}' is not a valid JSON object (line {ex.LineNumber + 1})");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // JsonObject materialises lazily: a duplicate property can surface on first access instead of at parse time.
            return new PoolKeyUnreadable($"'{path}' is not a valid JSON object (duplicate property)");
        }
    }

    private static PoolKeyResult ParseObject(string text, string path)
    {
        var obj = JsonNode.Parse(text.TrimStart('﻿'), documentOptions: StrictJson) as JsonObject ?? throw new JsonException();

        if (ReadKey(obj, "authKey") is not { } current)
        {
            return new PoolKeyUnreadable($"'{path}' has no valid 'authKey' (a non-empty string without whitespace, at most {MaxKeyLength} characters)");
        }

        if (ReadTime(obj, "authKeyCreatedUtc") is not { } created)
        {
            return new PoolKeyUnreadable($"'{path}' has no valid 'authKeyCreatedUtc'");
        }

        string? previous = null;
        DateTimeOffset? expires = null;
        if (obj["previousAuthKey"] is not null)
        {
            previous = ReadKey(obj, "previousAuthKey");
            expires = ReadTime(obj, "previousAuthKeyExpiresUtc");
            if (previous is null || expires is null)
            {
                return new PoolKeyUnreadable($"'{path}' has an invalid 'previousAuthKey' or 'previousAuthKeyExpiresUtc'");
            }
        }

        return new PoolKeyFound(new PoolKey(current, created, previous, expires));
    }

    public static string Serialise(PoolKey key) => new JsonObject
    {
        ["authKey"] = key.AuthKey,
        ["authKeyCreatedUtc"] = key.AuthKeyCreatedUtc.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
        ["previousAuthKey"] = key.PreviousAuthKey,
        ["previousAuthKeyExpiresUtc"] = key.PreviousAuthKeyExpiresUtc?.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;

    private static string? ReadKey(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text)
            && text.Length is > 0 and <= MaxKeyLength && !text.Any(char.IsWhiteSpace)
            ? text
            : null;

    private static DateTimeOffset? ReadTime(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>A unique temp file beside the key file in <c>_keys</c>: <c>&lt;pool folder&gt;.json.&lt;guid&gt;.tmp</c>.</summary>
    private static string TempPathFor(string poolPath) => $"{PathFor(poolPath)}.{Guid.NewGuid():N}.tmp";

    /// <summary>Writes the whole file to a new path and flushes it to disk before anything points at it.</summary>
    private static void WriteNew(string path, PoolKey key)
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Serialise(key));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        Protect(path);
        GiveToAdministrators(path);
    }

    /// <summary>
    /// Gives a new key file (the temp file, before it is moved into place) its own protected DACL: SYSTEM and
    /// BUILTIN\Administrators full control, inheritance disabled, so nothing granted on <c>_keys</c> or above it can open
    /// it up. Best effort, Windows only: if it fails, the file keeps what it inherited from <c>_keys</c> and the ACL check
    /// reports anything else.
    /// </summary>
    private static void Protect(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            new FileInfo(path).SetAccessControl(RestrictedFileSecurity());
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or SystemException)
        {
            // The ACL check reports what the file ended up with.
        }
    }

    /// <summary>The key file's DACL: SYSTEM + BUILTIN\Administrators full control, protected (no inherited entries).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static System.Security.AccessControl.FileSecurity RestrictedFileSecurity()
    {
        var security = new System.Security.AccessControl.FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { System.Security.Principal.WellKnownSidType.LocalSystemSid, System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(sid, null),
                System.Security.AccessControl.FileSystemRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>
    /// Makes BUILTIN\Administrators the owner of a new key file. An elevated admin's files are owned by the admin's own
    /// account by default ("object creator"), which the agent's ACL check treats as unsafe (an owner can re-permission
    /// the file), so a key written by <c>auth init</c> or <c>rotate-key</c> would otherwise be refused. Best effort: if
    /// it fails, the ACL check reports the owner. Windows only.
    /// </summary>
    private static void GiveToAdministrators(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var file = new FileInfo(path);
            var security = file.GetAccessControl(System.Security.AccessControl.AccessControlSections.Owner);
            security.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
            file.SetAccessControl(security);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException or SystemException)
        {
            // Not in the token (not elevated): the ACL check names the owner instead.
        }
    }

    /// <summary>
    /// Takes the pool's lock file <c>_keys\&lt;pool folder&gt;.lock</c>: an exclusive (<see cref="FileShare.None"/>) handle; a crashed holder's handle, and so the
    /// lock, goes with it. The file itself stays (never deleted on close: on Linux that would let a waiter lock an
    /// unlinked file while a third opener creates a new one); a file without a handle is not a lock. Null on success;
    /// otherwise why not (busy after retries, missing folder).
    /// </summary>
    private static PoolKeyResult? TryLock(string poolPath, out FileStream? handle)
    {
        var path = LockPathFor(poolPath);
        handle = null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                handle = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return new PoolKeyMissing();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Held by another host (or pending deletion after its release): retry, then report busy.
                if (attempt >= Attempts)
                {
                    return new PoolKeyBusy($"'{path}' is held elsewhere (the key is being created or rotated) ({ex.Message})");
                }

                Backoff(attempt);
            }
        }
    }

    /// <summary>
    /// <c>pool remove --delete-key</c>: deletes the pool's key file and every <c>_keys\&lt;pool folder&gt;.json.*.tmp</c>
    /// (each holds key material), under the pool's <c>.lock</c> like create and rotate, so it never races one. Under the
    /// lock nobody else writes a temp file for this pool, so every temp goes, whatever its age. The <c>.lock</c> file
    /// itself stays (never deleted, see <see cref="TryLock"/>), and it marks the pool as "in use", so the agent won't
    /// silently create a new key if the pool is used again: <c>auth init</c> does. With neither a key file nor a temp
    /// there is nothing to delete and the lock isn't taken, so no <c>.lock</c> is created for a pool that never had a
    /// key. Temps without a key file are still swept under the lock: they hold key material, and only a create or
    /// rotate (which made the <c>.lock</c>) leaves them.
    /// </summary>
    public static PoolKeyDeleteResult Delete(string poolPath)
    {
        if (!File.Exists(PathFor(poolPath)) && !HasTemps(poolPath))
        {
            return new PoolKeyDeleted(Existed: false, TempsRemoved: 0);
        }

        switch (TryLock(poolPath, out var keyLock)?.Value)
        {
            case null:
                break;
            case PoolKeyMissing:
                return new PoolKeyDeleted(Existed: false, TempsRemoved: 0);
            case PoolKeyBusy busy:
                return busy;
            default:
                return new PoolKeyWriteFailed($"'{LockPathFor(poolPath)}' can't be taken");
        }

        using (keyLock)
        {
            try
            {
                var temps = 0;
                foreach (var temp in Directory.EnumerateFiles(KeysFolderFor(poolPath), TempPatternFor(poolPath)).ToList())
                {
                    File.Delete(temp);
                    temps++;
                }

                var path = PathFor(poolPath);
                var existed = File.Exists(path);
                File.Delete(path);
                return new PoolKeyDeleted(existed, temps);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new PoolKeyWriteFailed($"cannot delete the key of '{PoolFolderOf(poolPath)}': {ex.Message}");
            }
        }
    }

    private static bool HasTemps(string poolPath)
    {
        try
        {
            return Directory.Exists(KeysFolderFor(poolPath)) && Directory.EnumerateFiles(KeysFolderFor(poolPath), TempPatternFor(poolPath)).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // can't tell: take the lock and try, the delete reports a real problem
        }
    }

    /// <summary>Temp files older than this are leftovers (a crash, or a delete that failed) and are removed.</summary>
    internal static readonly TimeSpan StaleTempAge = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Deletes this pool's leftover <c>_keys\&lt;pool folder&gt;.json.&lt;guid&gt;.tmp</c> files (R2-007): each holds a
    /// key, and the previous key, so keeping them would keep expired keys on disk. Called under the pool's <c>.lock</c>,
    /// where nobody else writes a temp file for this pool (other pools' temps are never touched); the age check (file
    /// system time) is a second guard. Failures are ignored (retried next time).
    /// </summary>
    private static void SweepStaleTemps(string poolPath)
    {
        try
        {
            foreach (var temp in Directory.EnumerateFiles(KeysFolderFor(poolPath), TempPatternFor(poolPath)))
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temp) >= StaleTempAge)
                {
                    DeleteQuietly(temp);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Can't list the folder: the write that follows reports any real problem.
        }
    }

    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Never read, never a volume; the next create or rotate sweeps it (SweepStaleTemps).
        }
    }

    private static string ReadAll(FileStream stream)
    {
        if (stream.Length > MaxBytes)
        {
            return "(larger than 64 KB)";
        }

        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static TimeSpan BackoffDelay(int attempt) => TimeSpan.FromMilliseconds(Random.Shared.Next(20, 80) * attempt);

    private static void Backoff(int attempt) => Thread.Sleep(BackoffDelay(attempt));
}
