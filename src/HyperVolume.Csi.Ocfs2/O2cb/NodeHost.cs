using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Rules;

namespace HyperVolume.Csi.Ocfs2.O2cb;

public sealed record ConfigfsDone;

public sealed record ConfigfsFailed(int Errno, string Reason)
{
    /// <summary>EBUSY: the kernel pins a region or node while a DLM domain still uses it.</summary>
    public bool IsBusy => Errno == 16;
}

public union ConfigfsResult(ConfigfsDone, ConfigfsFailed);

/// <summary>The o2cb configfs tree (<c>/sys/kernel/config/cluster</c>, host-global). Paths are relative to the configfs root.</summary>
public interface IConfigfs
{
    ConfigfsSnapshot Read();

    ConfigfsResult Mkdir(string relative);

    ConfigfsResult Rmdir(string relative);

    ConfigfsResult Write(string relative, string value);
}

/// <summary><see cref="IConfigfs"/> on the real (or a scratch) tree.</summary>
public sealed partial class LinuxConfigfs(string root) : IConfigfs
{
    public string Root { get; } = root;

    public ConfigfsSnapshot Read()
    {
        var clusterRoot = Path.Combine(Root, "cluster");
        if (!Directory.Exists(clusterRoot))
        {
            return ConfigfsSnapshot.Empty;
        }

        var clusters = new List<ConfigfsCluster>();
        foreach (var dir in Directory.EnumerateDirectories(clusterRoot).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            var nodes = new List<ConfigfsNode>();
            var nodeRoot = Path.Combine(dir, "node");
            if (Directory.Exists(nodeRoot))
            {
                foreach (var node in Directory.EnumerateDirectories(nodeRoot).Order(StringComparer.Ordinal))
                {
                    // Unset attributes read as the kernel's zeroed defaults; a read that fails means "can't tell".
                    var num = ReadInt(Path.Combine(node, "num"));
                    var address = ReadText(Path.Combine(node, "ipv4_address"));
                    var port = ReadInt(Path.Combine(node, "ipv4_port"));
                    nodes.Add(new ConfigfsNode(
                        Path.GetFileName(node),
                        num ?? -1,
                        address ?? "",
                        port ?? 0,
                        ReadInt(Path.Combine(node, "local")) == 1,
                        Unreadable: num is null || address is null || port is null));
                }
            }

            var regions = new List<ConfigfsRegion>();
            var heartbeat = Path.Combine(dir, "heartbeat");
            if (Directory.Exists(heartbeat))
            {
                foreach (var region in Directory.EnumerateDirectories(heartbeat).Order(StringComparer.Ordinal))
                {
                    var pid = ReadInt(Path.Combine(region, "pid"));
                    var dev = ReadText(Path.Combine(region, "dev"));
                    regions.Add(new ConfigfsRegion(Path.GetFileName(region), pid is > 0 || !string.IsNullOrEmpty(dev)));
                }
            }

            var idle = ReadInt(Path.Combine(dir, "idle_timeout_ms"));
            var keepalive = ReadInt(Path.Combine(dir, "keepalive_delay_ms"));
            var reconnect = ReadInt(Path.Combine(dir, "reconnect_delay_ms"));
            var dead = ReadInt(Path.Combine(heartbeat, "dead_threshold"));
            var timeouts = idle is { } i && keepalive is { } k && reconnect is { } r && dead is { } d ? new ConfigfsTimeouts(i, k, r, d) : null;
            clusters.Add(new ConfigfsCluster(name, nodes, regions, timeouts));
        }

        return new ConfigfsSnapshot(clusters);
    }

    public ConfigfsResult Mkdir(string relative)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(Root, relative));
            return new ConfigfsDone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ConfigfsFailed(0, $"mkdir {relative}: {e.Message}");
        }
    }

    public ConfigfsResult Rmdir(string relative)
    {
        var path = Path.Combine(Root, relative);
        if (!Directory.Exists(path))
        {
            return new ConfigfsDone();
        }

        // rmdir(2), not Directory.Delete: configfs directories hold attribute files that can't be deleted, and the
        // errno (EBUSY) decides whether a leave is refused.
        if (NativeRmdir(path) == 0)
        {
            return new ConfigfsDone();
        }

        var errno = Marshal.GetLastPInvokeError();
        return new ConfigfsFailed(errno, $"rmdir {relative}: {Marshal.GetPInvokeErrorMessage(errno)}");
    }

    public ConfigfsResult Write(string relative, string value)
    {
        try
        {
            File.WriteAllText(Path.Combine(Root, relative), value);
            return new ConfigfsDone();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ConfigfsFailed(0, $"write {relative}: {e.Message}");
        }
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int? ReadInt(string path) =>
        ReadText(path) is { } text && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;

    [LibraryImport("libc", EntryPoint = "rmdir", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int NativeRmdir(string path);
}

/// <summary>Every OCFS2 mount in every mount namespace on the node (<c>/proc/*/mountinfo</c>, the pod is hostPID).</summary>
public interface IMountScanner
{
    MountScan Scan();
}

public sealed class ProcMountScanner(string procRoot = "/proc") : IMountScanner
{
    public MountScan Scan()
    {
        var mounts = new List<Ocfs2Mount>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? problem = null;
        IEnumerable<string> pids;
        try
        {
            pids = Directory.EnumerateDirectories(procRoot).Where(d => Path.GetFileName(d).All(char.IsAsciiDigit)).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new MountScan([], false, $"{procRoot} can't be listed: {e.Message}");
        }

        foreach (var dir in pids)
        {
            string ns;
            string text;
            try
            {
                ns = new FileInfo(Path.Combine(dir, "ns", "mnt")).LinkTarget ?? dir;
                if (seen.Contains(ns))
                {
                    continue;
                }

                text = File.ReadAllText(Path.Combine(dir, "mountinfo"));
                seen.Add(ns); // only once read: another process of the namespace gets a chance after a failed read
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // the process exited
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problem ??= $"{dir}: {e.Message}";
                continue;
            }

            var pid = int.Parse(Path.GetFileName(dir), CultureInfo.InvariantCulture);
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (ParseOcfs2(line) is { } mount)
                {
                    mounts.Add(new Ocfs2Mount(ns, mount.Target, mount.Source, pid));
                }
            }
        }

        return new MountScan(mounts, problem is null, problem);
    }

    /// <summary>One mountinfo line → (target, source) when its fstype is ocfs2.</summary>
    public static (string Target, string Source)? ParseOcfs2(string line)
    {
        var separator = line.IndexOf(" - ", StringComparison.Ordinal);
        if (separator < 0)
        {
            return null;
        }

        var before = line[..separator].Split(' ');
        var after = line[(separator + 3)..].Split(' ');
        if (before.Length < 5 || after.Length < 2 || after[0] != "ocfs2")
        {
            return null;
        }

        return (Unescape(before[4]), Unescape(after[1]));
    }

    private static string Unescape(string field) => field.Replace("\\040", " ", StringComparison.Ordinal).Replace("\\011", "\t", StringComparison.Ordinal)
        .Replace("\\012", "\n", StringComparison.Ordinal).Replace("\\134", "\\", StringComparison.Ordinal);
}

public sealed record HostStepDone;

public sealed record HostStepFailed(string Reason);

public union HostStepResult(HostStepDone, HostStepFailed);

/// <summary>The node-level steps of bring-up and leave that touch the host (fakes in tests).</summary>
public interface INodeHost
{
    /// <summary>The UTS hostname (a hostNetwork pod shares the host's UTS namespace).</summary>
    string Hostname { get; }

    IReadOnlyCollection<IPAddress> Addresses();

    /// <summary>Loads ocfs2_stack_o2cb, ocfs2_dlmfs and ocfs2 on the host.</summary>
    Task<HostStepResult> EnsureModulesAsync(CancellationToken cancellationToken);

    /// <summary>configfs at the configfs root, dlmfs at <c>/dlm</c> in this container's mount namespace.</summary>
    Task<HostStepResult> EnsureFilesystemsAsync(CancellationToken cancellationToken);

    /// <summary>Writes cluster.conf and runs <c>o2cb register-cluster</c>.</summary>
    Task<HostStepResult> RegisterClusterAsync(string clusterName, string clusterConf, CancellationToken cancellationToken);

    /// <summary>Rewrites cluster.conf only (after online additions).</summary>
    Task<HostStepResult> WriteClusterConfAsync(string clusterConf, CancellationToken cancellationToken);

    Task<HostStepResult> StartHeartbeatAsync(string clusterName, CancellationToken cancellationToken);

    /// <summary>The unit and the script for <paramref name="clusterName"/> (the script stops only that cluster's regions).</summary>
    Task<HostStepResult> InstallShutdownUnitAsync(string clusterName, CancellationToken cancellationToken);

    Task<HostStepResult> RemoveShutdownUnitAsync(CancellationToken cancellationToken);

    /// <summary><c>systemctl is-system-running</c> says <c>stopping</c>: host shutdown runs the unit itself.</summary>
    Task<bool> IsSystemStoppingAsync(CancellationToken cancellationToken);
}

/// <summary><see cref="INodeHost"/> through the driver's own <see cref="IExec"/> (ocfs2-tools run in the container, never via nsenter).</summary>
public sealed class LinuxNodeHost(IExec exec, Ocfs2Options options, ILogger<LinuxNodeHost> logger) : INodeHost
{
    public string Hostname => HostnameReader.Read(options.ProcRoot);

    public IReadOnlyCollection<IPAddress> Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(i => i.OperationalStatus == OperationalStatus.Up)
                .SelectMany(i => i.GetIPProperties().UnicastAddresses.Select(a => a.Address))
                .ToList();
        }
        catch (NetworkInformationException e)
        {
            logger.LogWarning("The node's addresses can't be listed: {Error}", e.Message);
            return [];
        }
    }

    public async Task<HostStepResult> EnsureModulesAsync(CancellationToken cancellationToken)
    {
        foreach (var module in Ocfs2Tools.Modules)
        {
            if (Directory.Exists(Path.Combine(options.SysfsRoot, "module", module)))
            {
                continue;
            }

            var result = await exec.RunAsync(Ocfs2Tools.Nsenter, Ocfs2Commands.HostModprobe(module), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
            if (result.Value is not ExecCompleted { ExitCode: 0 })
            {
                return new HostStepFailed(
                    $"this kernel flavour has no {module} module ({result.Describe("modprobe")}); Ubuntu's generic kernel ships it in linux-modules, some flavours need linux-modules-extra");
            }
        }

        return new HostStepDone();
    }

    public async Task<HostStepResult> EnsureFilesystemsAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(options.ConfigfsRoot, "cluster")))
        {
            var configfs = await exec.RunAsync(Ocfs2Tools.Mount, ["-t", "configfs", "configfs", options.ConfigfsRoot], Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
            if (!Directory.Exists(Path.Combine(options.ConfigfsRoot, "cluster")))
            {
                return new HostStepFailed($"configfs isn't available at {options.ConfigfsRoot} ({configfs.Describe("mount")})");
            }
        }

        var mounted = await exec.RunAsync(Ocfs2Tools.Findmnt, ["-rn", "-t", "ocfs2_dlmfs", "-o", "TARGET", options.DlmfsMount], Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        if (mounted.Value is ExecCompleted { ExitCode: 0 } found && found.Stdout.Trim().Length > 0)
        {
            return new HostStepDone();
        }

        Directory.CreateDirectory(options.DlmfsMount);
        var dlmfs = await exec.RunAsync(Ocfs2Tools.Mount, ["-t", "ocfs2_dlmfs", "ocfs2_dlmfs", options.DlmfsMount], Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return dlmfs.Value is ExecCompleted { ExitCode: 0 } ? new HostStepDone() : new HostStepFailed($"dlmfs can't be mounted at {options.DlmfsMount}: {dlmfs.Describe("mount")}");
    }

    public async Task<HostStepResult> RegisterClusterAsync(string clusterName, string clusterConf, CancellationToken cancellationToken)
    {
        if ((await WriteClusterConfAsync(clusterConf, cancellationToken).ConfigureAwait(false)).Value is HostStepFailed failed)
        {
            return failed;
        }

        var result = await exec.RunAsync(Ocfs2Tools.O2cb, ["register-cluster", clusterName], Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new HostStepDone() : new HostStepFailed(result.Describe("o2cb register-cluster"));
    }

    public Task<HostStepResult> WriteClusterConfAsync(string clusterConf, CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.ClusterConfPath)!);
            var temp = options.ClusterConfPath + ".tmp";
            File.WriteAllText(temp, clusterConf);
            File.Move(temp, options.ClusterConfPath, overwrite: true);
            return Task.FromResult<HostStepResult>(new HostStepDone());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult<HostStepResult>(new HostStepFailed($"{options.ClusterConfPath} can't be written: {e.Message}"));
        }
    }

    public async Task<HostStepResult> StartHeartbeatAsync(string clusterName, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(Ocfs2Tools.O2cb, ["start-heartbeat", clusterName], Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new HostStepDone() : new HostStepFailed(result.Describe("o2cb start-heartbeat"));
    }

    public async Task<HostStepResult> InstallShutdownUnitAsync(string clusterName, CancellationToken cancellationToken)
    {
        try
        {
            WriteHostFile(LeaveScript.ScriptPath, LeaveScript.Script(clusterName), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            WriteHostFile(LeaveScript.UnitPath, LeaveScript.Unit(), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new HostStepFailed($"the shutdown unit can't be written through {options.HostRoot}: {e.Message}");
        }

        foreach (var arguments in new[] { new[] { "daemon-reload" }, new[] { "enable", "--now", LeaveScript.UnitName } })
        {
            var result = await exec.RunAsync(Ocfs2Tools.Nsenter, Ocfs2Commands.HostSystemctl(arguments), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
            if (result.Value is not ExecCompleted { ExitCode: 0 })
            {
                return new HostStepFailed(result.Describe("systemctl " + string.Join(' ', arguments)));
            }
        }

        return new HostStepDone();
    }

    public async Task<HostStepResult> RemoveShutdownUnitAsync(CancellationToken cancellationToken)
    {
        // disable without --now: stopping the unit would run its ExecStop (the leave script). The files go, then
        // daemon-reload; the still-loaded unit's ExecStop at the next shutdown finds no script and does nothing.
        var disable = await exec.RunAsync(Ocfs2Tools.Nsenter, Ocfs2Commands.HostSystemctl("disable", LeaveScript.UnitName), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        try
        {
            File.Delete(HostPath(LeaveScript.UnitPath));
            File.Delete(HostPath(LeaveScript.ScriptPath));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new HostStepFailed($"the shutdown unit can't be removed: {e.Message}");
        }

        await exec.RunAsync(Ocfs2Tools.Nsenter, Ocfs2Commands.HostSystemctl("daemon-reload"), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return disable.Value is ExecCompleted { ExitCode: 0 or 1 } ? new HostStepDone() : new HostStepFailed(disable.Describe("systemctl disable"));
    }

    public async Task<bool> IsSystemStoppingAsync(CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(Ocfs2Tools.Nsenter, Ocfs2Commands.HostSystemctl("is-system-running"), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted completed && completed.Stdout.Trim() == "stopping";
    }

    private string HostPath(string path) => options.HostRoot.TrimEnd('/') + path;

    private void WriteHostFile(string path, string content, UnixFileMode mode)
    {
        var target = HostPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".tmp";
        File.WriteAllText(temp, content);
        File.SetUnixFileMode(temp, mode);
        File.Move(temp, target, overwrite: true);
    }
}

/// <summary>
/// The UTS hostname as <c>uname -n</c> prints it (plan 07 D11, Identity), from <c>/proc/sys/kernel/hostname</c>:
/// <see cref="Environment.MachineName"/> stops at the first dot on Linux.
/// </summary>
public static class HostnameReader
{
    public static string Read(string procRoot = "/proc")
    {
        try
        {
            var text = File.ReadAllText(Path.Combine(procRoot, "sys", "kernel", "hostname")).Trim();
            if (text.Length > 0)
            {
                return text;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return Environment.MachineName;
    }
}

/// <summary>
/// One OCFS2 driver per node at a time (plan 07 D11): an exclusive lock on <c>&lt;pluginDir&gt;/locks/ocfs2-node</c>,
/// held until the process exits. <see cref="FileShare.None"/> makes .NET take <c>flock(LOCK_EX|LOCK_NB)</c> on Linux. The
/// file is never deleted.
/// </summary>
public sealed class NodeLock : IDisposable
{
    private readonly FileStream _stream;

    private NodeLock(FileStream stream) => _stream = stream;

    public static async Task<NodeLock?> AcquireAsync(string path, TimeSpan wait, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var started = time.GetTimestamp();
        var logged = false;
        while (true)
        {
            try
            {
                return new NodeLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }
            catch (IOException) when (time.GetElapsedTime(started) < wait)
            {
                if (!logged)
                {
                    logger.LogInformation("Another OCFS2 driver holds {Lock} (a rollout?); waiting for it to exit", path);
                    logged = true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), time, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}
