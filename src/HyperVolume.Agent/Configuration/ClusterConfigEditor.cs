using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Configuration;

/// <summary>This process holds <c>_config\cluster.json.lock</c> until <see cref="Handle"/> is disposed.</summary>
public sealed record ClusterConfigLockHeld(IDisposable Handle);

/// <summary>Another host or command held the edit lock for the whole timeout.</summary>
public sealed record ClusterConfigLockBusy(string Reason);

/// <summary>The lock file can't be opened at all (access denied that persists, missing <c>_config</c>, I/O error): not "busy".</summary>
public sealed record ClusterConfigLockFailed(string Reason);

public union ClusterConfigLockResult(ClusterConfigLockHeld, ClusterConfigLockBusy, ClusterConfigLockFailed);

/// <summary>cluster.json, parsed for editing. <see cref="Root"/> keeps every key (unknown ones too) in file order.</summary>
public sealed record ClusterConfigEditable(string Path, JsonObject Root, ClusterSettings Settings);

/// <summary>cluster.json can't be edited by a command: missing, unreadable, invalid, or written with comments.</summary>
public sealed record ClusterConfigNotEditable(string Reason);

public union ClusterConfigEditLoad(ClusterConfigEditable, ClusterConfigNotEditable);

public sealed record ClusterConfigSaved(string Path);

/// <summary>The edited content would be invalid; nothing was written. <see cref="Errors"/> are the agent's own messages.</summary>
public sealed record ClusterConfigSaveRefused(IReadOnlyList<string> Errors);

public sealed record ClusterConfigSaveFailed(string Reason);

public union ClusterConfigSaveResult(ClusterConfigSaved, ClusterConfigSaveRefused, ClusterConfigSaveFailed);

/// <summary>
/// Edits the shared <c>&lt;VhdRoot&gt;\_config\cluster.json</c> for the <c>pool</c> and <c>logs level</c> commands, safely while agents on
/// every host poll it:
/// <list type="bullet">
/// <item>one editor at a time, cluster-wide: an open handle on <c>_config\cluster.json.lock</c> with
/// <see cref="FileShare.None"/> and <see cref="FileOptions.DeleteOnClose"/> (the CSV enforces share modes on every host,
/// as for <c>_quota.lock</c>); agents never take it, they only read cluster.json;</item>
/// <item>read after the lock is held, so a change made by another editor in the meantime is kept;</item>
/// <item>a file with comments is refused: comments can't survive a rewrite from parsed JSON, and silently dropping an
/// administrator's notes is worse than asking them to edit by hand;</item>
/// <item>the result is validated with the agent's own rules (<see cref="ClusterSettingsLoader.FromJson"/>) before
/// anything is written, so a command never writes a file the agents would reject;</item>
/// <item>written to a temp file in <c>_config</c> and moved over cluster.json (<c>overwrite: true</c>), so an agent reads
/// the old or the new file, never half of one.</item>
/// </list>
/// Keys are matched case-insensitively, as the agent's configuration binder does; unknown keys and their order are kept.
/// </summary>
public static class ClusterConfigEditor
{
    public const string LockFileName = ClusterConfigManager.FileName + ".lock";

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>
    /// Indented, and with <c>'</c>, <c>&lt;</c>, <c>&amp;</c> and non-ASCII text left readable (the default encoder writes
    /// <c>\u0027</c> and the like). Safe here: the file is never embedded in HTML.
    /// </summary>
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// How long an access-denied open is retried when there is <b>no</b> lock file (the folder denies creating it). With
    /// a lock file present, access denied is retried for the whole timeout: a lock just released on another CSV node
    /// stays delete-pending, and looks the same, until every handle to it is closed.
    /// </summary>
    public static readonly TimeSpan AccessDeniedGrace = TimeSpan.FromSeconds(1);

    /// <summary>How long <see cref="AcquireLockAsync"/> keeps trying before reporting busy.</summary>
    public static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    public static string LockPath(string root) => Path.Combine(VolumeFiles.ConfigFolderPath(root), LockFileName);

    /// <param name="timeout">Defaults to <see cref="LockTimeout"/>.</param>
    public static Task<ClusterConfigLockResult> AcquireLockAsync(string root, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
        AcquireLockAsync(root, timeout, OpenLockFile, cancellationToken);

    /// <param name="open">Opens the lock file exclusively (tests replace it to inject access-denied opens).</param>
    internal static async Task<ClusterConfigLockResult> AcquireLockAsync(string root, TimeSpan? timeout, Func<string, FileStream> open, CancellationToken cancellationToken)
    {
        var path = LockPath(root);
        var limit = timeout ?? LockTimeout;
        var elapsed = Stopwatch.StartNew();
        TimeSpan? deniedSince = null;
        string? lastDenied = null;
        while (true)
        {
            string reason;
            try
            {
                return new ClusterConfigLockHeld(open(path));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new ClusterConfigLockFailed($"'{path}' can't be created: {ex.Message}");
            }
            catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation || IsHeldOnUnix(ex))
            {
                deniedSince = null;
                lastDenied = null;
                reason = "another pool or logs level command (on this or another host) is editing cluster.json";
            }
            catch (UnauthorizedAccessException ex) when (LockFileExists(path))
            {
                // A lock file another node just released stays delete-pending (access denied) until every handle is gone,
                // which on a CSV can take longer than a moment: like a busy lock, wait the full timeout.
                deniedSince = null;
                lastDenied = ex.Message;
                reason = $"the lock file is being released or can't be opened ({ex.Message})";
            }
            catch (UnauthorizedAccessException ex)
            {
                // No lock file, yet access denied: the _config folder won't let us create it. Allow a moment (the file
                // may have just been deleted), then fail fast: waiting won't fix permissions.
                deniedSince ??= elapsed.Elapsed;
                if (elapsed.Elapsed - deniedSince.Value >= AccessDeniedGrace)
                {
                    return new ClusterConfigLockFailed($"access to '{path}' is denied ({ex.Message}); check the _config folder's permissions (run elevated)");
                }

                reason = ex.Message;
            }
            catch (IOException ex)
            {
                return new ClusterConfigLockFailed($"'{path}' can't be created: {ex.Message}");
            }

            if (elapsed.Elapsed >= limit)
            {
                return lastDenied is not null && deniedSince is null
                    ? new ClusterConfigLockFailed($"'{path}' still can't be opened after {limit.TotalSeconds:0.#} s (access denied: {lastDenied}). Either another host is still releasing it (retry), or its permissions deny this account (check the file and the _config folder, run elevated).")
                    : new ClusterConfigLockBusy($"'{path}' is still held after {limit.TotalSeconds:0.#} s ({reason}); retry");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 150)), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads cluster.json for editing (call with the lock held). Refused when missing (the agent creates it), unreadable,
    /// invalid (fix it by hand first: <c>config validate</c>), or when it contains comments.
    /// </summary>
    public static ClusterConfigEditLoad Load(string root)
    {
        var path = ClusterConfigManager.SharedPath(root);
        byte[] content;
        try
        {
            content = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new ClusterConfigNotEditable(
                $"'{path}' doesn't exist yet. Start the HyperVolume Agent service once with the VHDX root available: it creates the file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ClusterConfigNotEditable($"'{path}' can't be read: {ex.Message}");
        }

        var json = ClusterSettingsLoader.WithoutBom(content);
        if (HasComments(json.Span))
        {
            return new ClusterConfigNotEditable(
                $"'{path}' contains comments (// or /* */). The pool and logs level commands rewrite the whole file and would drop them, so they refuse. "
                + "Remove the comments (keep notes in a pool's Description instead), or make this change by hand and check it with 'HyperVolume.Agent.exe config validate'.");
        }

        switch (ClusterSettingsLoader.FromJson(path, content).Value)
        {
            case ClusterSettingsLoaded loaded when JsonNode.Parse(json.Span, documentOptions: SettingsLoader.ReadOptions) is JsonObject document:
                return new ClusterConfigEditable(path, document, loaded.Settings);
            case ClusterSettingsInvalid invalid:
                return new ClusterConfigNotEditable(
                    $"'{path}' is invalid, so it isn't edited (the agents keep their current settings): {string.Join(" ", invalid.Errors)} Fix it by hand first.");
            default:
                return new ClusterConfigNotEditable($"'{path}' can't be parsed for editing.");
        }
    }

    /// <summary>
    /// Validates <paramref name="root"/> with the agent's rules and, only if valid, replaces cluster.json atomically
    /// (call with the lock held). Written as UTF-8 without a byte order mark (one in the file read is dropped).
    /// </summary>
    public static async Task<ClusterConfigSaveResult> SaveAsync(string path, JsonObject root, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        var content = Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions) + Environment.NewLine);
        if (ClusterSettingsLoader.FromJson(path, content).Value is ClusterSettingsInvalid invalid)
        {
            return new ClusterConfigSaveRefused(invalid.Errors);
        }

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            // Flushed to disk before it replaces the file, as for key files: a crash must leave the old or the new file.
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            await MoveWithRetryAsync(temp, path, cancellationToken).ConfigureAwait(false);
            return new ClusterConfigSaved(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ClusterConfigSaveFailed($"'{path}' couldn't be replaced: {ex.Message}");
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a leftover .tmp is ignored by the agents.
            }
        }
    }

    /// <summary>True when the JSON has a <c>//</c> or <c>/* */</c> comment outside strings.</summary>
    public static bool HasComments(ReadOnlySpan<byte> content)
    {
        var reader = new Utf8JsonReader(content, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Not valid JSON: validation reports it.
        }

        return false;
    }

    /// <summary>
    /// The property of <paramref name="parent"/> whose key equals <paramref name="name"/> ignoring case (as the agent's
    /// configuration binder matches), or null. More than one such key is ambiguous: <paramref name="error"/> says so.
    /// </summary>
    public static JsonNode? Get(JsonObject parent, string name, out string? key, out string? error)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var matches = parent.Where(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).ToList();
        error = matches.Count > 1 ? $"'{name}' appears {matches.Count} times with different capitalisation ({string.Join(", ", matches.Select(m => m.Key))}); keep one and edit by hand." : null;
        key = matches.Count == 1 ? matches[0].Key : null;
        return matches.Count == 1 ? matches[0].Value : null;
    }

    /// <summary>
    /// Sets <paramref name="name"/> on <paramref name="parent"/>, replacing the existing key whatever its capitalisation
    /// (keeping its position), else appending it.
    /// </summary>
    public static void Set(JsonObject parent, string name, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var existing = parent.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Key;
        parent[existing ?? name] = value;
    }

    /// <summary>Removes every key of <paramref name="parent"/> equal to <paramref name="name"/> ignoring case. True if any was there.</summary>
    public static bool Remove(JsonObject parent, string name)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var keys = parent.Where(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();
        foreach (var key in keys)
        {
            parent.Remove(key);
        }

        return keys.Count > 0;
    }

    /// <summary>
    /// The object at <paramref name="name"/>, created (appended) if missing. Null with <paramref name="error"/> when the
    /// key holds something other than an object, or is ambiguous.
    /// </summary>
    public static JsonObject? GetOrAddObject(JsonObject parent, string name, out string? error)
    {
        switch (Get(parent, name, out _, out error))
        {
            case JsonObject found:
                return found;
            case null when error is null:
                var added = new JsonObject();
                parent[name] = added;
                return added;
            case null:
                return null;
            default:
                error = $"'{name}' is not a JSON object; fix it by hand.";
                return null;
        }
    }

    private static async Task MoveWithRetryAsync(string temp, string path, CancellationToken cancellationToken)
    {
        // An agent's brief read (a scanner too) can make the replace fail with a sharing violation for a moment.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 9)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * (attempt + 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static FileStream OpenLockFile(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.OpenOrCreate,
        Access = FileAccess.ReadWrite,
        Share = FileShare.None,
        Options = FileOptions.DeleteOnClose,
    });

    /// <summary>The lock file (not a folder) exists; false when that can't be told.</summary>
    private static bool LockFileExists(string path)
    {
        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Linux has no share modes, but .NET emulates <see cref="FileShare.None"/> with an advisory lock (tests).</summary>
    private static bool IsHeldOnUnix(IOException ex) => !OperatingSystem.IsWindows() && ex is not FileNotFoundException and not DirectoryNotFoundException;
}
