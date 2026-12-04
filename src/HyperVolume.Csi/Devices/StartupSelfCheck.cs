using System.Globalization;
using System.Text;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Devices;

/// <summary>One line of <c>/proc/&lt;pid&gt;/mountinfo</c> (proc(5)).</summary>
/// <param name="OptionalFields"><c>shared:N</c>, <c>master:N</c>, <c>propagate_from:N</c>, <c>unbindable</c>.</param>
public sealed record MountInfoEntry(
    int MountId,
    int ParentId,
    DeviceNumber Device,
    string Root,
    string MountPoint,
    string Options,
    IReadOnlyList<string> OptionalFields,
    string FsType,
    string Source)
{
    public bool IsShared => OptionalFields.Any(f => f.StartsWith("shared:", StringComparison.Ordinal));

    /// <summary><c>shared</c>, <c>slave</c>, <c>shared,slave</c>, <c>unbindable</c> or <c>private</c>.</summary>
    public string Propagation
    {
        get
        {
            var kinds = new List<string>();
            if (IsShared)
            {
                kinds.Add("shared");
            }

            if (OptionalFields.Any(f => f.StartsWith("master:", StringComparison.Ordinal)))
            {
                kinds.Add("slave");
            }

            if (OptionalFields.Contains("unbindable"))
            {
                kinds.Add("unbindable");
            }

            return kinds.Count == 0 ? "private" : string.Join(',', kinds);
        }
    }
}

public sealed record MountInfoParseFailure(int Line, string Reason);

public sealed record MountInfoEntries(IReadOnlyList<MountInfoEntry> Entries);

public union MountInfoParseResult(MountInfoEntries, MountInfoParseFailure);

public static class MountInfo
{
    /// <summary>Parses mountinfo text; paths are unescaped (<c>\040</c> etc.).</summary>
    public static MountInfoParseResult Parse(string text)
    {
        var entries = new List<MountInfoEntry>();
        var number = 0;
        foreach (var line in text.Split('\n'))
        {
            number++;
            if (line.Length == 0)
            {
                continue;
            }

            var fields = line.Split(' ');
            var separator = fields.Length < 10 ? -1 : Array.IndexOf(fields, "-", 6);
            if (separator < 0 || fields.Length < separator + 3
                || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
                || SysfsBlockDeviceLocator.ParseDeviceNumber(fields[2]) is not { } device)
            {
                return new MountInfoParseFailure(number, "not a mountinfo line");
            }

            entries.Add(new MountInfoEntry(
                id, parent, device, Unescape(fields[3]), Unescape(fields[4]), fields[5], fields[6..separator], fields[separator + 1], Unescape(fields[separator + 2])));
        }

        return new MountInfoEntries(entries);
    }

    /// <summary>The mount that <paramref name="resolvedPath"/> lives on: the longest mount point containing it (topmost if stacked).</summary>
    public static MountInfoEntry? Containing(IReadOnlyList<MountInfoEntry> entries, string resolvedPath) =>
        entries
            .Select((entry, index) => (entry, index))
            .Where(e => e.entry.MountPoint == "/" || resolvedPath == e.entry.MountPoint
                || resolvedPath.StartsWith(e.entry.MountPoint + "/", StringComparison.Ordinal))
            .OrderByDescending(e => e.entry.MountPoint.Length)
            .ThenByDescending(e => e.index)
            .Select(e => e.entry)
            .FirstOrDefault();

    private static string Unescape(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 3 < value.Length
                && value[i + 1] is >= '0' and <= '7' && value[i + 2] is >= '0' and <= '7' && value[i + 3] is >= '0' and <= '7')
            {
                builder.Append((char)Convert.ToInt32(value.Substring(i + 1, 3), 8));
                i += 3;
            }
            else
            {
                builder.Append(value[i]);
            }
        }

        return builder.ToString();
    }
}

public sealed record SelfCheckPassed;

/// <summary>Every problem found (not just the first), each a sentence an operator can act on.</summary>
public sealed record SelfCheckFailed(IReadOnlyList<string> Problems);

public union SelfCheckResult(SelfCheckPassed, SelfCheckFailed);

/// <summary>
/// Design §3 startup self-check (node mode); Stage 6 turns a failure into "not ready" + an event.
/// <list type="bullet">
/// <item><c>kubeletDir</c> exists, contains kubelet's <c>pods/</c> and <c>plugins/</c> (catches a wrong
/// <c>kubeletDir</c> override, e.g. k3s' <c>/var/lib/rancher/k3s/agent/kubelet</c>), and the mount it lives on is
/// <c>shared</c> in our <c>/proc/self/mountinfo</c> (the hostPath needs <c>mountPropagation: Bidirectional</c>, or
/// staging mounts never reach kubelet).</item>
/// <item><c>/dev</c> is the host's: the mount at <c>/dev</c> is <c>devtmpfs</c>. A container runtime's own
/// <c>/dev</c> is a <c>tmpfs</c> with device nodes copied in at start, which never shows a hot-added disk; the kernel's
/// <c>devtmpfs</c> is one instance shared by every mount of it, so it always does. More robust than looking for a
/// host-only path (e.g. <c>/dev/disk/by-id</c>, which needs udev) or counting devices.</item>
/// </list>
/// </summary>
public sealed class StartupSelfCheck(string mountInfoPath = "/proc/self/mountinfo")
{
    public SelfCheckResult Run(string kubeletDir)
    {
        string text;
        try
        {
            text = File.ReadAllText(mountInfoPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SelfCheckFailed([$"{mountInfoPath} can't be read: {ex.Message}"]);
        }

        return Check(kubeletDir, text);
    }

    public static SelfCheckResult Check(string kubeletDir, string mountInfoText)
    {
        IReadOnlyList<MountInfoEntry> entries;
        switch (MountInfo.Parse(mountInfoText).Value)
        {
            case MountInfoEntries parsed:
                entries = parsed.Entries;
                break;
            case MountInfoParseFailure failure:
                return new SelfCheckFailed([$"mountinfo line {failure.Line} couldn't be parsed: {failure.Reason}"]);
            default:
                throw new InvalidOperationException();
        }

        var problems = new List<string>();

        if (LinuxNative.RealPath(kubeletDir, out _) is not { } resolved || !Directory.Exists(resolved))
        {
            problems.Add($"kubeletDir {kubeletDir} doesn't exist in the driver container (check the kubeletDir setting and the hostPath volume)");
        }
        else
        {
            var missing = new[] { "pods", "plugins" }.Where(d => !Directory.Exists(Path.Combine(resolved, d))).ToArray();
            if (missing.Length > 0)
            {
                problems.Add($"kubeletDir {kubeletDir} has no {string.Join(" or ", missing.Select(m => m + "/"))}: it isn't kubelet's root directory (check the kubeletDir setting, e.g. k3s uses /var/lib/rancher/k3s/agent/kubelet)");
            }

            switch (MountInfo.Containing(entries, resolved))
            {
                case null:
                    problems.Add($"no mount contains kubeletDir {kubeletDir}");
                    break;
                case { IsShared: false } mount:
                    problems.Add($"kubeletDir {kubeletDir} is on mount {mount.MountPoint} with {mount.Propagation} propagation; it must be shared (hostPath volume with mountPropagation: Bidirectional)");
                    break;
            }
        }

        if (entries.LastOrDefault(e => e.MountPoint == "/dev") is not { FsType: "devtmpfs" })
        {
            var dev = entries.LastOrDefault(e => e.MountPoint == "/dev");
            problems.Add(dev is null
                ? "/dev isn't a mount: the host's /dev must be mounted (hostPath /dev), or hot-added disks never appear"
                : $"/dev is {dev.FsType}, not the host's devtmpfs: mount the host's /dev (hostPath /dev), or hot-added disks never appear");
        }

        return problems.Count == 0 ? new SelfCheckPassed() : new SelfCheckFailed(problems);
    }
}
