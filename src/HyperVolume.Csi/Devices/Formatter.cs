using HyperVolume.Csi.Hosting;
using Microsoft.Extensions.Hosting;

namespace HyperVolume.Csi.Devices;

/// <summary>
/// The pinned mkfs command lines (design §3: option sets pinned per filesystem, no feature flags beyond the minimum
/// guest kernel, no discard pass). Every feature that changes what a kernel can mount is stated explicitly, so a newer
/// xfsprogs/e2fsprogs in the image doesn't silently change the on-disk format. Never <c>-f</c>/<c>-F</c>: mkfs runs only
/// after <see cref="Rules.FormatRules"/> found the device blank, and a tool that finds something anyway must refuse.
/// Minimum guest kernel for these sets: 5.10 (xfs <c>bigtime</c>/<c>inobtcount</c>).
/// </summary>
public static class MkfsOptions
{
    /// <summary>
    /// xfs (needs xfsprogs ≥ 6.13 for <c>metadir</c>/<c>exchange</c>/<c>parent</c>; the image has 7.0.1): <c>-K</c> no
    /// discard pass (a fresh VHDX reads zeros; discarding a large one is slow); v5 format with CRCs; <c>finobt</c>,
    /// <c>reflink</c>, <c>bigtime</c> (y2038), <c>inobtcount</c> on (kernel ≥ 5.10); off, because newer xfsprogs turn
    /// them on by default and kernel 5.10 can't mount them: <c>rmapbt</c>, <c>nrext64</c> (kernel ≥ 5.19),
    /// <c>exchange</c> (≥ 6.10), <c>parent</c> (≥ 6.12; xfsprogs 7.0 turns both on), <c>metadir</c> (≥ 6.13); sparse
    /// inodes and <c>ftype</c> (overlayfs) on. Matches xfsprogs' own <c>lts_5.10.conf</c> apart from bigtime/inobtcount.
    /// </summary>
    public static IReadOnlyList<string> Xfs { get; } =
        [
            "-K", "-m", "crc=1,finobt=1,reflink=1,rmapbt=0,bigtime=1,inobtcount=1,metadir=0",
            "-i", "sparse=1,nrext64=0,exchange=0", "-n", "ftype=1,parent=0",
        ];

    /// <summary>
    /// ext4 (e2fsprogs ≥ 1.47; M2, enabled through <c>FileSystems.Enabled</c>): 4 KiB blocks whatever the size (mke2fs
    /// picks 1 KiB blocks under 512 MiB, which a volume that is grown later would keep for ever); no discard pass (like
    /// xfs <c>-K</c>); <c>orphan_file</c> off (e2fsprogs 1.47 turns it on by default; it needs kernel ≥ 5.15 and
    /// e2fsck ≥ 1.47); <c>metadata_csum_seed</c> off (Alpine's e2fsprogs 1.47.4 turns it on; kernel 5.10 could mount it,
    /// but e2fsprogs before 1.43 couldn't check it, and it keeps the format identical to the one first verified).
    /// </summary>
    public static IReadOnlyList<string> Ext4 { get; } =
        ["-b", "4096", "-E", "nodiscard", "-O", "^orphan_file,^metadata_csum_seed"];

    /// <summary>The tool and its arguments for <paramref name="fsType"/>, or null for a filesystem we don't make.</summary>
    public static (string Tool, IReadOnlyList<string> Arguments)? For(string fsType, string devicePath) => fsType switch
    {
        "xfs" => (KnownTools.MkfsXfs, [.. Xfs, devicePath]),
        "ext4" => (KnownTools.MkfsExt4, [.. Ext4, devicePath]),
        _ => null,
    };
}

public sealed record Formatted(string FsType);

/// <summary>Shutdown has started: mkfs isn't started (a rollout must not kill it half-way).</summary>
public sealed record FormatRefusedShuttingDown;

public sealed record FormatFailed(string Reason);

public union FormatResult(Formatted, FormatRefusedShuttingDown, FormatFailed);

public interface IFormatter
{
    /// <summary>
    /// Makes <paramref name="fsType"/> on <paramref name="devicePath"/> with the pinned options. Refuses once shutdown
    /// has started. mkfs runs detached from <paramref name="cancellationToken"/> (tracked by
    /// <see cref="DetachedOperations"/>, so shutdown waits for it): cancelling only stops the wait.
    /// </summary>
    Task<FormatResult> FormatAsync(string devicePath, string fsType, CancellationToken cancellationToken);
}

public sealed class Formatter(IExec exec, DetachedOperations detached, IHostApplicationLifetime lifetime) : IFormatter
{
    /// <summary>A hung mkfs is killed after this long (→ <see cref="FormatFailed"/>; the volume then needs the runbook).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public Task<FormatResult> FormatAsync(string devicePath, string fsType, CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return Task.FromResult<FormatResult>(new FormatRefusedShuttingDown());
        }

        if (MkfsOptions.For(fsType, devicePath) is not var (tool, arguments))
        {
            return Task.FromResult<FormatResult>(new FormatFailed($"{fsType} isn't a filesystem this driver makes"));
        }

        var run = RunAsync(fsType, tool, arguments);
        detached.Track(run);
        return run.WaitAsync(cancellationToken);
    }

    private async Task<FormatResult> RunAsync(string fsType, string tool, IReadOnlyList<string> arguments)
    {
        var result = await exec.RunAsync(tool, arguments, Timeout, CancellationToken.None).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 }
            ? new Formatted(fsType)
            : new FormatFailed(result.Describe(tool));
    }
}
