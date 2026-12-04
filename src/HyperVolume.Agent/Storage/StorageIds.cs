using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Storage;

/// <summary>The identity of the storage behind a VHDX root, from its <c>.hypervolume</c> marker.</summary>
public sealed record StorageMarker(Guid StorageId, DateTimeOffset? CreatedUtc, string? CreatedByHost);

/// <summary>The marker has a storage ID. <see cref="Assigned"/>: this call wrote it (new or upgraded marker).</summary>
public sealed record StorageIdReady(StorageMarker Marker, bool Assigned);

/// <summary>The marker exists without a storage ID (empty, the old text marker, or JSON without <c>storageId</c>).</summary>
public sealed record StorageIdMissing;

public sealed record MarkerMissing;

/// <summary>The marker exists but can't be read or parsed. Never overwritten automatically: it needs a human.</summary>
public sealed record MarkerUnreadable(string Reason);

/// <summary>Another process holds the marker open (another host upgrading it); try again shortly.</summary>
public sealed record MarkerBusy(string Reason);

public union MarkerReadResult(StorageIdReady, StorageIdMissing, MarkerMissing, MarkerUnreadable);

public union StorageIdResult(StorageIdReady, MarkerMissing, MarkerUnreadable, MarkerBusy);

/// <summary>
/// The storage ID lives in the VHDX root's marker (<c>&lt;VhdRoot&gt;\.hypervolume</c>), as JSON:
/// <c>{"storageId": "&lt;uuid&gt;", "createdUtc": "…", "createdByHost": "…"}</c>. It lives with the data: it follows the
/// root when storage is replicated or restored, never when VMs move. It is generated once, when the marker gets its
/// first ID, under an exclusive open so racing hosts agree; only <c>storage regenerate-id</c> changes it.
/// </summary>
public static class StorageIds
{
    private const int MaxMarkerBytes = 64 * 1024;
    private const int Attempts = 5;
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    private const string Note = "This folder is a HyperVolume VHDX root. Do not delete or edit this file: without it the agent treats the folder as unavailable, and storageId identifies this storage.";

    public static MarkerReadResult Read(string root)
    {
        var path = VhdRootMarker.PathFor(root);
        try
        {
            if (!File.Exists(path))
            {
                return new MarkerMissing();
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Parse(ReadAll(stream));
        }
        catch (FileNotFoundException)
        {
            return new MarkerMissing();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MarkerUnreadable($"cannot read '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Legacy (empty or the old plain-text marker: anything not starting with <c>{</c>) or JSON without <c>storageId</c>
    /// → <see cref="StorageIdMissing"/>. JSON that doesn't parse, or a <c>storageId</c> that isn't a UUID →
    /// <see cref="MarkerUnreadable"/> (it may be another host mid-write, or a real problem: never guessed at).
    /// </summary>
    public static MarkerReadResult Parse(string text)
    {
        var trimmed = text.Trim().TrimStart('﻿');
        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            return new StorageIdMissing();
        }

        JsonObject obj;
        try
        {
            obj = JsonNode.Parse(trimmed) as JsonObject ?? throw new JsonException("not a JSON object");
        }
        catch (JsonException ex)
        {
            return new MarkerUnreadable($"the marker is not valid JSON: {ex.Message}");
        }

        var idNode = obj["storageId"];
        if (idNode is null)
        {
            return new StorageIdMissing();
        }

        if (idNode is not JsonValue idValue || !idValue.TryGetValue<string>(out var idText) || !Guid.TryParse(idText, out var id) || id == Guid.Empty)
        {
            return new MarkerUnreadable($"the marker's storageId {idNode.ToJsonString()} is not a UUID");
        }

        DateTimeOffset? created = obj["createdUtc"] is JsonValue c && c.TryGetValue<string>(out var createdText)
            && DateTimeOffset.TryParse(createdText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : null;
        var host = obj["createdByHost"] is JsonValue h && h.TryGetValue<string>(out var hostText) ? hostText : null;
        return new StorageIdReady(new StorageMarker(id, created, host), Assigned: false);
    }

    /// <summary>
    /// The root's storage ID, giving an existing marker one if it has none (under an exclusive open, re-reading first, so
    /// two hosts racing end up with exactly one ID). A missing marker is never created here: a missing marker means the
    /// root isn't the real, online folder (see <see cref="VhdRootMarker"/>).
    /// </summary>
    public static StorageIdResult Ensure(string root, string hostName, DateTimeOffset now)
    {
        switch (Read(root).Value)
        {
            case StorageIdReady ready:
                return ready;
            case MarkerMissing missing:
                return missing;
            case MarkerUnreadable unreadable:
                return unreadable;
        }

        return WriteExclusive(root, (current, stream) => current switch
        {
            StorageIdReady ready => ready,
            StorageIdMissing => Write(stream, new StorageMarker(Guid.NewGuid(), now, hostName)),
            MarkerUnreadable unreadable => (StorageIdResult)unreadable,
            _ => new MarkerMissing(),
        });
    }

    /// <summary>
    /// <c>storage regenerate-id</c>: a new ID for an intentionally forked (copied) root. Refuses an unreadable marker.
    /// </summary>
    public static StorageIdResult Regenerate(string root, string hostName, DateTimeOffset now) =>
        WriteExclusive(root, (current, stream) => current switch
        {
            StorageIdReady or StorageIdMissing => Write(stream, new StorageMarker(Guid.NewGuid(), now, hostName)),
            MarkerUnreadable unreadable => (StorageIdResult)unreadable,
            _ => new MarkerMissing(),
        });

    public static string Serialise(StorageMarker marker) => new JsonObject
    {
        ["storageId"] = marker.StorageId.ToString(),
        ["createdUtc"] = marker.CreatedUtc?.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
        ["createdByHost"] = marker.CreatedByHost,
        ["note"] = Note,
    }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;

    private static StorageIdResult WriteExclusive(string root, Func<MarkerReadResult, FileStream, StorageIdResult> decide)
    {
        var path = VhdRootMarker.PathFor(root);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
                return decide(Parse(ReadAll(stream)), stream);
            }
            catch (FileNotFoundException)
            {
                return new MarkerMissing();
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
            {
                if (attempt >= Attempts)
                {
                    return new MarkerBusy($"'{path}' is open elsewhere ({ex.Message})");
                }

                Thread.Sleep(Random.Shared.Next(50, 200) * attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new MarkerUnreadable($"cannot update '{path}': {ex.Message}");
            }
        }
    }

    private static StorageIdReady Write(FileStream stream, StorageMarker marker)
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(Serialise(marker));
        stream.Position = 0;
        stream.SetLength(0);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
        return new StorageIdReady(marker, Assigned: true);
    }

    private static string ReadAll(FileStream stream)
    {
        if (stream.Length > MaxMarkerBytes)
        {
            return "{ \"storageId\": \"(marker larger than 64 KB)\" }";
        }

        stream.Position = 0;
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
