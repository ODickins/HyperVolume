using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;

namespace HyperVolume.Csi.Devices;

/// <summary>The external tools the device layer may run. Nothing else is ever started.</summary>
public static class KnownTools
{
    public const string Blkid = "blkid";
    public const string Wipefs = "wipefs";
    public const string MkfsXfs = "mkfs.xfs";
    public const string MkfsExt4 = "mkfs.ext4";
    public const string Findmnt = "findmnt";
    public const string Mount = "mount";
    public const string Umount = "umount";
    public const string Blockdev = "blockdev";
    public const string XfsGrowfs = "xfs_growfs";
    public const string Resize2fs = "resize2fs";

    public static IReadOnlyList<string> All { get; } =
        [Blkid, Wipefs, MkfsXfs, MkfsExt4, Findmnt, Mount, Umount, Blockdev, XfsGrowfs, Resize2fs];

    /// <summary>
    /// Where tools are looked up, in order. A pinned list rather than the inherited <c>PATH</c>: the image puts
    /// util-linux, xfsprogs and e2fsprogs here, and nothing in the environment can redirect a tool elsewhere.
    /// </summary>
    public static IReadOnlyList<string> SearchPath { get; } = ["/usr/sbin", "/usr/bin", "/sbin", "/bin"];
}

/// <summary>The tool ran to completion (any exit code).</summary>
public sealed record ExecCompleted(int ExitCode, string Stdout, string Stderr)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>The tool ran past its timeout and was killed.</summary>
public sealed record ExecTimedOut(TimeSpan Timeout, string Stdout, string Stderr);

/// <summary>The tool isn't allowed, wasn't found, or couldn't be started.</summary>
public sealed record ExecNotStarted(string Reason);

public union ExecResult(ExecCompleted, ExecTimedOut, ExecNotStarted);

public static class ExecResultExtensions
{
    /// <summary>One line for logs and error messages (stderr trimmed; stdout never, it can be large).</summary>
    public static string Describe(this ExecResult result, string tool) => result.Value switch
    {
        ExecCompleted { ExitCode: 0 } => $"{tool} succeeded",
        ExecCompleted completed => $"{tool} exited with {completed.ExitCode}: {Trim(completed.Stderr)}",
        ExecTimedOut timedOut => $"{tool} didn't finish within {timedOut.Timeout.TotalSeconds:0} s and was killed",
        ExecNotStarted notStarted => $"{tool} couldn't be started: {notStarted.Reason}",
        _ => $"{tool}: unknown result",
    };

    private static string Trim(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 500 ? trimmed : trimmed[..500] + "…";
    }
}

/// <summary>
/// Runs a program with an argument list (never through a shell), environment <c>LC_ALL=C</c>, standard input closed,
/// and captures exit code, stdout and stderr. Only cancellation throws.
/// </summary>
public interface IExec
{
    /// <param name="tool">A <see cref="KnownTools"/> name.</param>
    /// <param name="timeout">The tool is killed (with its children) after this long → <see cref="ExecTimedOut"/>.</param>
    /// <param name="cancellationToken">Kills the tool and throws <see cref="OperationCanceledException"/>.</param>
    Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary><see cref="IExec"/> over <see cref="Process"/>.</summary>
public sealed class ProcessExec : IExec
{
    private readonly FrozenDictionary<string, string?> _tools;
    private readonly TimeProvider _time;

    /// <summary>The production set: <see cref="KnownTools.All"/>, resolved in <see cref="KnownTools.SearchPath"/>.</summary>
    public ProcessExec(TimeProvider? time = null)
        : this(KnownTools.All, time)
    {
    }

    /// <param name="allowedTools">Tool names (resolved in <see cref="KnownTools.SearchPath"/>) or absolute paths (tests).</param>
    public ProcessExec(IEnumerable<string> allowedTools, TimeProvider? time = null)
    {
        _tools = allowedTools.Distinct(StringComparer.Ordinal).ToFrozenDictionary(t => t, Resolve, StringComparer.Ordinal);
        _time = time ?? TimeProvider.System;
    }

    public async Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!_tools.TryGetValue(tool, out var path))
        {
            return new ExecNotStarted($"{tool} isn't an allowed tool");
        }

        if (path is null)
        {
            return new ExecNotStarted($"{tool} wasn't found in {string.Join(':', KnownTools.SearchPath)}");
        }

        var startInfo = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment.Remove("LANG");
        startInfo.Environment.Remove("LANGUAGE");

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new ExecNotStarted($"{tool} didn't start");
            }
        }
        catch (Win32Exception ex)
        {
            return new ExecNotStarted($"{tool}: {ex.Message}");
        }

        // Nothing is ever fed to a tool: a prompt (e.g. mkfs asking "proceed anyway?") reads EOF and gives up.
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var deadline = new CancellationTokenSource(timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new ExecTimedOut(timeout, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }

        return new ExecCompleted(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Exiting as we tried.
        }
    }

    private static string? Resolve(string tool)
    {
        if (Path.IsPathRooted(tool))
        {
            return File.Exists(tool) ? tool : null;
        }

        if (tool.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        return KnownTools.SearchPath.Select(dir => Path.Combine(dir, tool)).FirstOrDefault(File.Exists);
    }
}
