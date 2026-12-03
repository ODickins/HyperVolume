using System.Text;
using System.Text.RegularExpressions;

namespace HyperVolume.Csi.Rules;

/// <summary>What NodeStage does with the disk identity check (<c>--disk-identity</c>; design §7).</summary>
public enum DiskIdentityPolicy
{
    /// <summary>Don't look.</summary>
    Off,

    /// <summary>A positive mismatch refuses; an identity that can't be found (or that the agent didn't report) is logged at Warning and staging continues. The default until verified on a real host.</summary>
    Warn,

    /// <summary>Only a match lets staging continue.</summary>
    Strict,
}

/// <summary>One identity the guest device exposes: a sysfs file or a <c>/dev/disk/by-id</c> link name.</summary>
/// <param name="Source">Where it came from, for messages (<c>vpd_pg83 naa</c>, <c>wwid</c>, <c>by-id/wwn-0x…</c>).</param>
/// <param name="Text">Its text, when it is text (<c>wwid</c>, a by-id name, an ASCII VPD designator); null for binary.</param>
/// <param name="Binary">Its bytes, when it is binary (a VPD designator); null for text.</param>
public sealed record IdentitySource(string Source, string? Text, byte[]? Binary);

/// <summary>The agent's ID was found on the device in <paramref name="Encoding"/>.</summary>
public sealed record IdentityMatched(string Source, string Encoding);

/// <summary>The device shows a disk GUID in an unambiguous form (text), and it isn't the agent's.</summary>
public sealed record IdentityMismatch(string Expected, IReadOnlyList<string> Found);

/// <summary>Nothing to compare: the device shows no identity we can read, none in a recognised encoding, or the agent sent none.</summary>
public sealed record IdentityNotFound(string Reason);

public union IdentityComparison(IdentityMatched, IdentityMismatch, IdentityNotFound);

/// <summary>Go on with format/mount; <see cref="Warning"/> is logged when set.</summary>
public sealed record IdentityAccepted(string? Warning);

/// <summary>Neither format nor mount: NodeStage answers <c>Aborted</c> (never a detach).</summary>
public sealed record IdentityRefused(string Reason);

public union IdentityDecision(IdentityAccepted, IdentityRefused);

/// <summary>
/// Disk identity check (owner decision; design §7, between the size check and the busy check): the agent reports the
/// VHDX's virtual disk ID (<c>virtualDiskId</c>, a GUID) and the guest looks for it in what its block device exposes
/// (SCSI VPD pages 0x83 / 0x80, <c>wwid</c>, <c>/dev/disk/by-id</c> names). <b>Where Hyper-V puts it inside a Linux
/// guest is unverified</b>, so every plausible encoding counts as a match:
/// <list type="bullet">
/// <item><c>rfc</c>: the GUID's 16 bytes in RFC 4122 (big-endian) order, i.e. its 32 hex digits as written;</item>
/// <item><c>mixed-endian</c>: the 16 bytes as Windows stores a GUID (first three fields little-endian);</item>
/// </list>
/// each searched as bytes inside binary identifiers (as their hex) and as hex digits inside text (case-insensitive, with
/// <c>-</c>, <c>_</c>, <c>{</c>, <c>}</c> and spaces ignored). A <b>mismatch</b> is declared only for an unambiguous
/// encoding: a GUID written as text (<c>8-4-4-4-12</c>) that isn't the agent's. Binary identifiers (an NAA ID may hold
/// a derived, partial value) only ever match, never mismatch; nor does a text GUID that is known not to be a disk ID (the
/// controller's VMBus ID). Tighten this once a real capture shows the encoding.
/// </summary>
public static partial class DiskIdentityRules
{
    /// <param name="notDiskIds">
    /// GUIDs known not to be disk IDs (the controller's VMBus ID): a text GUID equal to one of them is never a mismatch.
    /// </param>
    public static IdentityComparison Compare(string? expectedId, IReadOnlyList<IdentitySource> sources, IReadOnlyCollection<Guid>? notDiskIds = null)
    {
        if (string.IsNullOrWhiteSpace(expectedId))
        {
            return new IdentityNotFound("the agent reported no virtual disk ID for this volume");
        }

        if (sources.Count == 0)
        {
            return new IdentityNotFound("the device exposes no identity (no VPD page 0x83/0x80, wwid or by-id link)");
        }

        var needles = Needles(expectedId);
        foreach (var source in sources)
        {
            foreach (var haystack in Haystacks(source))
            {
                foreach (var (needle, encoding) in needles)
                {
                    if (haystack.Value.Contains(needle, StringComparison.Ordinal))
                    {
                        return new IdentityMatched(source.Source, $"{encoding} ({haystack.Kind})");
                    }
                }
            }
        }

        var found = sources
            .Where(s => s.Text is not null)
            .SelectMany(s => TextGuid().Matches(s.Text!)
                .Where(m => notDiskIds is null || !notDiskIds.Contains(Guid.Parse(m.Value)))
                .Select(m => $"{s.Source}: {m.Value}"))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return found.Count > 0
            ? new IdentityMismatch(expectedId, found)
            : new IdentityNotFound($"none of {string.Join(", ", sources.Select(s => s.Source))} holds the agent's disk ID {expectedId} in a known encoding");
    }

    public static IdentityDecision Decide(DiskIdentityPolicy policy, IdentityComparison comparison) => (policy, comparison.Value) switch
    {
        (DiskIdentityPolicy.Off, _) => new IdentityAccepted(null),
        (_, IdentityMatched) => new IdentityAccepted(null),
        (_, IdentityMismatch mismatch) => new IdentityRefused(
            $"disk identity mismatch: the agent attached disk {mismatch.Expected}, but the device shows {string.Join("; ", mismatch.Found)}; not formatting or mounting it"),
        (DiskIdentityPolicy.Strict, IdentityNotFound notFound) => new IdentityRefused(
            $"disk identity couldn't be confirmed ({notFound.Reason}); --disk-identity is strict, so not formatting or mounting it"),
        (_, IdentityNotFound notFound) => new IdentityAccepted(
            $"disk identity couldn't be confirmed ({notFound.Reason}); continuing because --disk-identity is warn"),
        _ => throw new InvalidOperationException("A disk identity comparison with no value."),
    };

    /// <summary>The hex strings to look for, with their encoding names. An ID that isn't a GUID is looked for as its own normalised text.</summary>
    private static IReadOnlyList<(string Needle, string Encoding)> Needles(string expectedId)
    {
        if (!Guid.TryParse(expectedId.Trim(), out var guid))
        {
            return [(Normalise(expectedId), "text")];
        }

        return
        [
            (Convert.ToHexStringLower(guid.ToByteArray(bigEndian: true)), "rfc"),
            (Convert.ToHexStringLower(guid.ToByteArray()), "mixed-endian"),
        ];
    }

    private static IEnumerable<(string Kind, string Value)> Haystacks(IdentitySource source)
    {
        if (source.Binary is { Length: > 0 } binary)
        {
            yield return ("binary", Convert.ToHexStringLower(binary));
        }

        if (source.Text is { Length: > 0 } text)
        {
            yield return ("text", Normalise(text));
        }
    }

    /// <summary>Lowercase, without the separators GUIDs and by-id names use.</summary>
    private static string Normalise(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is not ('-' or '_' or '{' or '}' or ' ' or '\t' or '\n' or '\r' or '\0'))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }

        return builder.ToString();
    }

    [GeneratedRegex("[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}")]
    private static partial Regex TextGuid();
}

/// <summary>Parses SCSI VPD pages as Linux exposes them (<c>/sys/.../device/vpd_pg83</c>, <c>vpd_pg80</c>: the raw page).</summary>
public static class VpdPages
{
    /// <summary>
    /// Page 0x83 (device identification): one <see cref="IdentitySource"/> per designator, named by its type
    /// (<c>vpd_pg83 naa</c>, <c>t10</c>, <c>eui64</c>, <c>vendor</c>, <c>scsi-name</c>, …). ASCII/UTF-8 designators
    /// (code set 2/3) are text, others binary. A truncated page yields what could be read.
    /// </summary>
    public static IReadOnlyList<IdentitySource> ParsePage83(ReadOnlySpan<byte> page)
    {
        var sources = new List<IdentitySource>();
        if (page.Length < 4 || page[1] != 0x83)
        {
            return sources;
        }

        var end = Math.Min(page.Length, 4 + ((page[2] << 8) | page[3]));
        var offset = 4;
        while (offset + 4 <= end)
        {
            var codeSet = page[offset] & 0x0F;
            var type = page[offset + 1] & 0x0F;
            var length = page[offset + 3];
            if (offset + 4 + length > end)
            {
                break;
            }

            var identifier = page.Slice(offset + 4, length).ToArray();
            var name = "vpd_pg83 " + TypeName(type);
            sources.Add(codeSet is 2 or 3
                ? new IdentitySource(name, Encoding.UTF8.GetString(identifier).TrimEnd('\0', ' '), null)
                : new IdentitySource(name, null, identifier));
            offset += 4 + length;
        }

        return sources;
    }

    /// <summary>Page 0x80 (unit serial number): the ASCII serial, or nothing.</summary>
    public static IdentitySource? ParsePage80(ReadOnlySpan<byte> page)
    {
        if (page.Length < 4 || page[1] != 0x80)
        {
            return null;
        }

        var length = Math.Min(page.Length - 4, (page[2] << 8) | page[3]);
        var serial = Encoding.ASCII.GetString(page.Slice(4, length)).Trim('\0', ' ');
        return serial.Length == 0 ? null : new IdentitySource("vpd_pg80 serial", serial, null);
    }

    private static string TypeName(int type) => type switch
    {
        0 => "vendor",
        1 => "t10",
        2 => "eui64",
        3 => "naa",
        8 => "scsi-name",
        _ => $"type{type}",
    };
}
