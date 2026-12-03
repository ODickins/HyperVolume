using System.Text.Json;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Devices;

/// <summary>One mount as <c>findmnt</c> reports it.</summary>
/// <param name="Device">major:minor (for a bind mount, the device the bound tree lives on).</param>
/// <param name="Propagation"><c>shared</c>, <c>private</c>, <c>slave</c>, <c>unbindable</c> (with combinations).</param>
public sealed record MountEntry(string Target, string Source, DeviceNumber? Device, string FsType, string Options, string Propagation);

/// <summary>The host's mount table (PID 1's mount namespace), in <c>findmnt</c>'s order (parents before children).</summary>
public sealed record MountTable(IReadOnlyList<MountEntry> Entries)
{
    /// <summary>The topmost mount on exactly <paramref name="target"/> (already resolved), or null.</summary>
    public MountEntry? TopAt(string target) => Entries.LastOrDefault(e => e.Target == target);

    public IReadOnlyList<MountEntry> Of(DeviceNumber device) => [.. Entries.Where(e => e.Device == device)];
}

public sealed record MountTableUnavailable(string Reason);

public union MountTableResult(MountTable, MountTableUnavailable);

public sealed record MountPoint(MountEntry Top);

public sealed record NotAMountPoint;

public union MountPointResult(MountPoint, NotAMountPoint, MountTableUnavailable);

public sealed record DeviceMounts(IReadOnlyList<MountEntry> Entries);

public union DeviceMountsResult(DeviceMounts, MountTableUnavailable);

public union StagingObservationResult(StagingObservation, MountTableUnavailable);

public sealed record MountDone;

public sealed record MountFailed(string Reason);

public union MountResult(MountDone, MountFailed);

/// <summary>
/// The pinned mount options per filesystem (design §7 step 7). Deliberately few:
/// <list type="bullet">
/// <item>never <c>nouuid</c> (xfs): two devices with the same filesystem UUID (the same disk visible twice, or a copied
/// VHDX) must fail to mount; that refusal is a safety signal the design relies on;</item>
/// <item>no <c>discard</c>: online discard adds latency to every delete; space reclaim on the VHDX is better done
/// by a periodic <c>fstrim</c> (later);</item>
/// <item>xfs: the kernel defaults (<c>rw,relatime</c>), nothing else;</item>
/// <item>ext4: <c>errors=remount-ro</c> (mke2fs's default is <c>continue</c>: a data volume should stop writing once
/// corruption is found).</item>
/// </list>
/// </summary>
public static class MountOptions
{
    public static IReadOnlyList<string> Xfs { get; } = [];

    public static IReadOnlyList<string> Ext4 { get; } = ["errors=remount-ro"];

    /// <summary>Options refused whatever asks for them.</summary>
    public static IReadOnlyList<string> Forbidden { get; } = ["nouuid"];

    public static IReadOnlyList<string>? For(string fsType) => fsType switch
    {
        "xfs" => Xfs,
        "ext4" => Ext4,
        _ => null,
    };
}

/// <summary>
/// Mounts, and the host-namespace view of mounts. The view is PID 1's mount table (<c>findmnt --task 1</c>; the node
/// pod runs with <c>hostPID</c>), so a mount made in the driver's namespace counts only once it has propagated to the
/// host. Paths are compared after <c>realpath</c> (kubelet's paths are host paths, mounted at the same place in the
/// driver container).
/// </summary>
public interface IMounter
{
    Task<MountTableResult> ReadHostMountsAsync(CancellationToken cancellationToken);

    /// <summary><c>mount -t &lt;fs&gt; [-o &lt;pinned + extra&gt;] &lt;dev&gt; &lt;target&gt;</c>.</summary>
    Task<MountResult> MountAsync(string devicePath, string target, string fsType, IReadOnlyList<string> extraOptions, CancellationToken cancellationToken);

    /// <summary><c>mount --bind</c>, then (read-only) <c>mount -o remount,bind,ro</c>; a failed remount undoes the bind.</summary>
    Task<MountResult> BindMountAsync(string source, string target, bool readOnly, CancellationToken cancellationToken);

    /// <summary><c>umount &lt;target&gt;</c> if it is a mount point (host view); not mounted → done.</summary>
    Task<MountResult> UnmountAsync(string target, CancellationToken cancellationToken);

    /// <summary>Is <paramref name="target"/> a mount point in the host namespace (the post-publish check)?</summary>
    Task<MountPointResult> IsMountPointAsync(string target, CancellationToken cancellationToken);

    Task<DeviceMountsResult> MountsOfAsync(DeviceNumber device, CancellationToken cancellationToken);

    /// <summary>For <see cref="NodeUnstageRules"/>: is the staging path mounted, and from which device?</summary>
    Task<StagingObservationResult> ObserveStagingAsync(string stagingPath, CancellationToken cancellationToken);
}

public sealed class Mounter(IExec exec) : IMounter
{
    public static readonly TimeSpan FindmntTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan MountTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The <c>findmnt</c> command line: PID 1's mount table, flat JSON, the columns <see cref="FindmntJson"/> reads.</summary>
    public static IReadOnlyList<string> FindmntArguments { get; } =
        ["--task", "1", "--json", "--list", "--output", "TARGET,SOURCE,MAJ:MIN,FSTYPE,OPTIONS,PROPAGATION"];

    public async Task<MountTableResult> ReadHostMountsAsync(CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(KnownTools.Findmnt, FindmntArguments, FindmntTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } completed
            ? FindmntJson.Parse(completed.Stdout)
            : new MountTableUnavailable(result.Describe(KnownTools.Findmnt));
    }

    public async Task<MountResult> MountAsync(
        string devicePath, string target, string fsType, IReadOnlyList<string> extraOptions, CancellationToken cancellationToken)
    {
        if (MountOptions.For(fsType) is not { } pinned)
        {
            return new MountFailed($"{fsType} isn't a filesystem this driver mounts");
        }

        // An allowed extra option with the same key replaces a pinned one (ext4 errors=panic over errors=remount-ro);
        // the extras were checked by Rules.MountFlagRules.
        var extraKeys = extraOptions.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        var options = pinned.Where(p => !p.Contains('=', StringComparison.Ordinal) || !extraKeys.Contains(KeyOf(p))).Concat(extraOptions).ToArray();
        if (options.FirstOrDefault(o => MountOptions.Forbidden.Contains(o, StringComparer.Ordinal)
            || o.Length == 0 || o.Contains(',', StringComparison.Ordinal) || o.Any(char.IsWhiteSpace)) is { } bad)
        {
            return new MountFailed($"mount option '{bad}' isn't allowed");
        }

        List<string> arguments = ["-t", fsType];
        if (options.Length > 0)
        {
            arguments.AddRange(["-o", string.Join(',', options)]);
        }

        arguments.AddRange([devicePath, target]);
        return await RunMountAsync(KnownTools.Mount, arguments, cancellationToken).ConfigureAwait(false);
    }

    public async Task<MountResult> BindMountAsync(string source, string target, bool readOnly, CancellationToken cancellationToken)
    {
        var bound = await RunMountAsync(KnownTools.Mount, ["--bind", source, target], cancellationToken).ConfigureAwait(false);
        if (!readOnly || bound.Value is MountFailed)
        {
            return bound;
        }

        var remounted = await RunMountAsync(KnownTools.Mount, ["-o", "remount,bind,ro", target], cancellationToken).ConfigureAwait(false);
        if (remounted.Value is MountFailed failed)
        {
            // Never leave a read-only request mounted read-write.
            var undone = await RunMountAsync(KnownTools.Umount, [target], CancellationToken.None).ConfigureAwait(false);
            return new MountFailed(undone.Value is MountFailed undo
                ? $"{failed.Reason}; the read-write bind mount couldn't be undone: {undo.Reason}"
                : failed.Reason);
        }

        return remounted;
    }

    public async Task<MountResult> UnmountAsync(string target, CancellationToken cancellationToken)
    {
        switch ((await IsMountPointAsync(target, cancellationToken).ConfigureAwait(false)).Value)
        {
            case NotAMountPoint:
                return new MountDone();
            case MountTableUnavailable unavailable:
                return new MountFailed(unavailable.Reason);
        }

        var unmounted = await RunMountAsync(KnownTools.Umount, [target], cancellationToken).ConfigureAwait(false);
        return (await IsMountPointAsync(target, cancellationToken).ConfigureAwait(false)).Value switch
        {
            NotAMountPoint => new MountDone(),
            MountPoint when unmounted.Value is MountFailed failed => failed,
            MountPoint => new MountFailed($"{target} is still a mount point after umount (stacked mounts?)"),
            MountTableUnavailable unavailable => new MountFailed(unavailable.Reason),
            _ => throw new InvalidOperationException(),
        };
    }

    public async Task<MountPointResult> IsMountPointAsync(string target, CancellationToken cancellationToken)
    {
        var resolved = HostPaths.Resolve(target);
        return (await ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value switch
        {
            MountTable table when table.TopAt(resolved) is { } top => new MountPoint(top),
            MountTable => new NotAMountPoint(),
            MountTableUnavailable unavailable => unavailable,
            _ => throw new InvalidOperationException(),
        };
    }

    public async Task<DeviceMountsResult> MountsOfAsync(DeviceNumber device, CancellationToken cancellationToken) =>
        (await ReadHostMountsAsync(cancellationToken).ConfigureAwait(false)).Value switch
        {
            MountTable table => new DeviceMounts(table.Of(device)),
            MountTableUnavailable unavailable => unavailable,
            _ => throw new InvalidOperationException(),
        };

    public async Task<StagingObservationResult> ObserveStagingAsync(string stagingPath, CancellationToken cancellationToken) =>
        (await IsMountPointAsync(stagingPath, cancellationToken).ConfigureAwait(false)).Value switch
        {
            MountPoint mounted => new StagingObservation(true, mounted.Top.Device),
            NotAMountPoint => StagingObservation.NotMounted,
            MountTableUnavailable unavailable => unavailable,
            _ => throw new InvalidOperationException(),
        };

    private static string KeyOf(string option)
    {
        var equals = option.IndexOf('=', StringComparison.Ordinal);
        return equals > 0 ? option[..equals] : option;
    }

    private async Task<MountResult> RunMountAsync(string tool, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(tool, arguments, MountTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new MountDone() : new MountFailed(result.Describe(tool));
    }
}

/// <summary>Path comparison as the kernel sees it.</summary>
public static class HostPaths
{
    /// <summary><c>realpath</c>; for a path that doesn't exist (yet), the normalised absolute path.</summary>
    public static string Resolve(string path)
    {
        if (LinuxNative.RealPath(path, out _) is { } real)
        {
            return real;
        }

        var full = Path.GetFullPath(path);
        return full.Length > 1 ? full.TrimEnd('/') : full;
    }
}

/// <summary>Parses <c>findmnt --json --list</c> output (the columns in <see cref="Mounter.FindmntArguments"/>).</summary>
public static class FindmntJson
{
    public static MountTableResult Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new MountTableUnavailable("findmnt printed nothing");
        }

        try
        {
            using var document = JsonDocument.Parse(stdout);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("filesystems", out var filesystems)
                || filesystems.ValueKind != JsonValueKind.Array)
            {
                return new MountTableUnavailable("findmnt output has no \"filesystems\" array");
            }

            var entries = new List<MountEntry>();
            foreach (var item in filesystems.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || Text(item, "target") is not { Length: > 0 } target)
                {
                    return new MountTableUnavailable("a findmnt entry has no target");
                }

                entries.Add(new MountEntry(
                    target,
                    Text(item, "source") ?? "",
                    SysfsBlockDeviceLocator.ParseDeviceNumber(Text(item, "maj:min")),
                    Text(item, "fstype") ?? "",
                    Text(item, "options") ?? "",
                    Text(item, "propagation") ?? ""));
            }

            return new MountTable(entries);
        }
        catch (JsonException ex)
        {
            return new MountTableUnavailable($"findmnt output isn't valid JSON ({ex.Message})");
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
