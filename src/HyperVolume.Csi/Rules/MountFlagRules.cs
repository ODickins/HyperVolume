using System.Collections.Frozen;
using System.Globalization;
using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>The request's mount flags, accepted: the extra options to mount the staging path with, in a stable order.</summary>
public sealed record MountFlagsAccepted(IReadOnlyList<string> Options)
{
    /// <summary>For the operation key: the same flags in any order or split give the same text.</summary>
    public string Canonical => string.Join(',', Options);
}

/// <summary>A mount flag isn't on the allow-list (or conflicts with another): <c>InvalidArgument</c>.</summary>
public sealed record MountFlagsRefused(string Reason)
{
    public CsiStatus ToStatus() => new(StatusCode.InvalidArgument, Reason);
}

public union MountFlagsDecision(MountFlagsAccepted, MountFlagsRefused);

/// <summary>
/// StorageClass <c>mountOptions</c> (CSI <c>mount_flags</c>) through an allow-list (owner decision): only options known
/// to be safe for a single-node data volume are accepted, everything else is refused with <c>InvalidArgument</c> rather
/// than passed to <c>mount</c>. Refusing is the safe default: an unknown option could weaken a safety the design relies
/// on (<c>nouuid</c> hides a duplicate disk; <c>norecovery</c> mounts an inconsistent log; <c>ro</c>/<c>rw</c> belong to
/// the access mode and <c>readonly</c>). Each entry may hold several comma-separated options.
/// <list type="bullet">
/// <item>Every filesystem: <c>noatime</c>, <c>nodiratime</c>, <c>relatime</c>, <c>lazytime</c>, <c>discard</c>,
/// <c>nodiscard</c>, <c>nosuid</c>, <c>nodev</c>, <c>noexec</c>.</item>
/// <item>xfs: <c>logbsize=</c> 16k/32k/64k/128k/256k (or the same in bytes), <c>logbufs=</c> 2–8,
/// <c>allocsize=</c> a power of two from 4 KiB to 1 GiB (bytes or a <c>k</c>/<c>m</c>/<c>g</c> suffix).</item>
/// <item>ext4: <c>commit=</c> 1–300 seconds, <c>data=ordered|writeback|journal</c>, <c>errors=remount-ro|panic</c>
/// (replaces the pinned <c>errors=remount-ro</c>).</item>
/// </list>
/// Conflicts refused: <c>noatime</c> with <c>relatime</c>, <c>discard</c> with <c>nodiscard</c>, one key with two
/// values. Exact duplicates are merged. <c>nouuid</c> is always refused (<see cref="ForbiddenAlways"/>).
/// </summary>
public static class MountFlagRules
{
    public static FrozenSet<string> Common { get; } = FrozenSet.Create(
        StringComparer.Ordinal, "noatime", "nodiratime", "relatime", "lazytime", "discard", "nodiscard", "nosuid", "nodev", "noexec");

    /// <summary>Refused whatever the filesystem, with a reason of their own.</summary>
    public static FrozenSet<string> ForbiddenAlways { get; } = FrozenSet.Create(StringComparer.Ordinal, "nouuid");

    private static readonly (string A, string B)[] Conflicts = [("noatime", "relatime"), ("discard", "nodiscard")];

    public static MountFlagsDecision Check(string fsType, IReadOnlyList<string>? mountFlags)
    {
        var accepted = new List<string>();
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in mountFlags ?? [])
        {
            foreach (var raw in entry.Split(','))
            {
                var option = raw.Trim();
                if (option.Length == 0)
                {
                    return new MountFlagsRefused($"mount flag '{entry}' has an empty option");
                }

                if (option.Any(char.IsWhiteSpace) || option.Any(char.IsControl))
                {
                    return new MountFlagsRefused($"mount option '{option}' contains whitespace");
                }

                if (ForbiddenAlways.Contains(option))
                {
                    return new MountFlagsRefused(
                        $"mount option '{option}' is never allowed: a duplicate filesystem UUID must fail the mount (it means the same disk is visible twice, or a copied VHDX)");
                }

                if (Allowed(fsType, option) is { } problem)
                {
                    return new MountFlagsRefused(problem);
                }

                var equals = option.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                {
                    var key = option[..equals];
                    if (keys.TryGetValue(key, out var earlier) && earlier != option)
                    {
                        return new MountFlagsRefused($"mount options '{earlier}' and '{option}' conflict");
                    }

                    keys[key] = option;
                }

                if (!accepted.Contains(option, StringComparer.Ordinal))
                {
                    accepted.Add(option);
                }
            }
        }

        foreach (var (a, b) in Conflicts)
        {
            if (accepted.Contains(a, StringComparer.Ordinal) && accepted.Contains(b, StringComparer.Ordinal))
            {
                return new MountFlagsRefused($"mount options '{a}' and '{b}' conflict");
            }
        }

        accepted.Sort(StringComparer.Ordinal);
        return new MountFlagsAccepted(accepted);
    }

    /// <summary>Null when <paramref name="option"/> is allowed for <paramref name="fsType"/>, else why not.</summary>
    private static string? Allowed(string fsType, string option)
    {
        if (Common.Contains(option))
        {
            return null;
        }

        var equals = option.IndexOf('=', StringComparison.Ordinal);
        var key = equals > 0 ? option[..equals] : option;
        var value = equals > 0 ? option[(equals + 1)..] : null;
        var valid = (fsType, key) switch
        {
            (FileSystems.Xfs, "logbsize") => value is not null && Size(value) is 16384 or 32768 or 65536 or 131072 or 262144,
            (FileSystems.Xfs, "logbufs") => value is not null && Number(value) is >= 2 and <= 8,
            (FileSystems.Xfs, "allocsize") => value is not null && Size(value) is { } bytes && bytes >= 4096 && bytes <= Sizes.GiB && long.IsPow2(bytes),
            (FileSystems.Ext4, "commit") => value is not null && Number(value) is >= 1 and <= 300,
            (FileSystems.Ext4, "data") => value is "ordered" or "writeback" or "journal",
            (FileSystems.Ext4, "errors") => value is "remount-ro" or "panic",
            _ => (bool?)null,
        };

        return valid switch
        {
            true => null,
            false => $"mount option '{option}' has a value that isn't allowed for {fsType}",
            null => $"mount option '{option}' isn't allowed for {fsType} (allowed: {string.Join(", ", Common.Order(StringComparer.Ordinal))}{FsSpecific(fsType)})",
        };
    }

    private static string FsSpecific(string fsType) => fsType switch
    {
        FileSystems.Xfs => ", logbsize=, logbufs=, allocsize=",
        FileSystems.Ext4 => ", commit=, data=, errors=",
        _ => "",
    };

    private static long? Number(string text) =>
        text.Length is > 0 and <= 6 && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>Bytes, or a number with a <c>k</c>/<c>m</c>/<c>g</c> suffix (either case).</summary>
    private static long? Size(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        var multiplier = char.ToLowerInvariant(text[^1]) switch
        {
            'k' => 1024L,
            'm' => Sizes.MiB,
            'g' => Sizes.GiB,
            _ => 1L,
        };
        var digits = multiplier == 1 ? text : text[..^1];
        return digits.Length is > 0 and <= 10 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n * multiplier
            : null;
    }
}
