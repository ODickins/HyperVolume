using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Auth;

/// <summary>
/// A pool's keys from <c>&lt;pool folder&gt;\_pool.json</c>. <see cref="ToString"/> never prints the keys: never log one,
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

/// <summary>The pool's key file was read (or written). <see cref="Created"/>: this call created it.</summary>
public sealed record PoolKeyFound(PoolKey Key, bool Created = false);

/// <summary>No <c>_pool.json</c> in the pool folder (or no pool folder).</summary>
public sealed record PoolKeyMissing;

/// <summary>The file exists but can't be read or parsed. Never overwritten automatically: a human has to look at it.</summary>
public sealed record PoolKeyUnreadable(string Reason);

/// <summary>Another process (another host rotating or creating the key) holds the file open; try again shortly.</summary>
public sealed record PoolKeyBusy(string Reason);

public union PoolKeyResult(PoolKeyFound, PoolKeyMissing, PoolKeyUnreadable, PoolKeyBusy);

/// <summary>
/// <c>&lt;VhdRoot&gt;\&lt;pool folder&gt;\_pool.json</c>: <c>{authKey, authKeyCreatedUtc, previousAuthKey, previousAuthKeyExpiresUtc}</c>.
/// Created with <see cref="FileMode.CreateNew"/> (and <see cref="FileShare.None"/> while it is written), so racing agents
/// end up with exactly one key: the loser reads the winner's file. Rotated under an exclusive open. An unreadable file
/// is never replaced. Reasons in results never quote file content (it could contain a key).
/// </summary>
public static class PoolKeyFiles
{
    public const string FileName = Volumes.VolumeFiles.PoolKeyFileName;

    private const int MaxBytes = 64 * 1024;
    private const int MaxKeyLength = 256;
    private const int Attempts = 5;

    public static string PathFor(string poolPath) => Path.Combine(poolPath, FileName);

    /// <summary>A new key: a random (v4) UUID, lowercase with dashes.</summary>
    public static string NewKey() => Guid.NewGuid().ToString("D");

    public static PoolKeyResult Read(string poolPath)
    {
        var path = PathFor(poolPath);
        PoolKeyResult last = new PoolKeyMissing();
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length == 0)
                {
                    // Being created right now by another agent, or left empty by a crash: retry, then report it.
                    last = new PoolKeyUnreadable($"'{path}' is empty");
                }
                else
                {
                    return Parse(ReadAll(stream), path);
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new PoolKeyMissing();
            }
            catch (UnauthorizedAccessException ex)
            {
                return new PoolKeyUnreadable($"cannot read '{path}': {ex.Message}");
            }
            catch (IOException ex)
            {
                // A sharing violation: another host is writing it.
                last = new PoolKeyBusy($"'{path}' is open elsewhere ({ex.Message})");
            }

            if (attempt < Attempts)
            {
                Backoff(attempt);
            }
        }

        return last;
    }

    /// <summary>
    /// Creates the file with a new key if it doesn't exist (exclusive create). If it exists (or another agent wins the
    /// race), reads it instead: an existing key is never replaced here. The pool folder must exist.
    /// </summary>
    public static PoolKeyResult Create(string poolPath, DateTimeOffset now)
    {
        var path = PathFor(poolPath);
        if (File.Exists(path))
        {
            return Read(poolPath);
        }

        var key = new PoolKey(NewKey(), now, null, null);
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                Write(stream, key);
            }

            return new PoolKeyFound(key, Created: true);
        }
        catch (DirectoryNotFoundException)
        {
            return new PoolKeyMissing();
        }
        catch (UnauthorizedAccessException ex)
        {
            return new PoolKeyUnreadable($"cannot create '{path}': {ex.Message}");
        }
        catch (IOException) when (File.Exists(path))
        {
            // Lost the race (the file system decided): use the winner's key.
            return Read(poolPath);
        }
        catch (IOException ex)
        {
            return new PoolKeyUnreadable($"cannot create '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// <c>auth rotate-key</c>: a new current key; the old one becomes the previous key until <paramref name="now"/> +
    /// <paramref name="grace"/>. Under an exclusive open (<see cref="FileShare.None"/>), re-reading first. Refuses a
    /// missing or unreadable file.
    /// </summary>
    public static PoolKeyResult Rotate(string poolPath, DateTimeOffset now, TimeSpan grace)
    {
        var path = PathFor(poolPath);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
                if (stream.Length == 0)
                {
                    return new PoolKeyUnreadable($"'{path}' is empty");
                }

                switch (Parse(ReadAll(stream), path).Value)
                {
                    case PoolKeyFound { Key: var current }:
                        var rotated = new PoolKey(NewKey(), now, current.AuthKey, now + grace).WithoutExpiredPrevious(now);
                        Write(stream, rotated);
                        return new PoolKeyFound(rotated);
                    case PoolKeyUnreadable unreadable:
                        return unreadable;
                    default:
                        return new PoolKeyUnreadable($"'{path}' could not be parsed");
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return new PoolKeyMissing();
            }
            catch (UnauthorizedAccessException ex)
            {
                return new PoolKeyUnreadable($"cannot update '{path}': {ex.Message}");
            }
            catch (IOException ex)
            {
                if (attempt >= Attempts)
                {
                    return new PoolKeyBusy($"'{path}' is open elsewhere ({ex.Message})");
                }

                Backoff(attempt);
            }
        }
    }

    /// <summary>Parses the file's JSON. Problems are described without quoting content.</summary>
    public static PoolKeyResult Parse(string text, string path)
    {
        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(text.TrimStart('﻿')) as JsonObject ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            return new PoolKeyUnreadable($"'{path}' is not a valid JSON object (line {ex.LineNumber + 1})");
        }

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

    private static void Write(FileStream stream, PoolKey key)
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Serialise(key));
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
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

    private static void Backoff(int attempt) => Thread.Sleep(Random.Shared.Next(20, 80) * attempt);
}
