extern alias driver;

using System.Collections.Concurrent;
using System.Diagnostics;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;

// Compiled into HyperVolume.Csi.Tests (the RequiresRoot tests) and HyperVolume.Csi.SanityHost (the csi-sanity harness), so
// both stand a loop device in for the hot-added SCSI disk the same way. Both reference the driver under the extern alias
// "driver". Root only.
namespace HyperVolume.Csi.Testing;

/// <summary>
/// A loop device over a sparse file in its own temp folder. <see cref="Detach"/> lets the device go but keeps the file (as
/// a VHDX outlives its attachment), <see cref="Reattach"/> gives it a new loop device; <see cref="Dispose"/> unmounts
/// anything mounted from the folder, detaches and deletes the file. The file is always named <c>hvcsi-loop.img</c>, which
/// the root-test and sanity scripts use to find leftovers.
/// </summary>
public sealed class LoopDevice : IDisposable
{
    public const long DefaultSize = 512L * 1024 * 1024;

    private readonly string _folder;

    public LoopDevice(long size = DefaultSize, Action<FileStream>? prepare = null)
    {
        // Short paths: mount points under it end up in findmnt output and Unix socket paths have a length limit.
        _folder = System.IO.Directory.CreateTempSubdirectory("hvcsi-").FullName;
        BackingFile = System.IO.Path.Combine(_folder, "hvcsi-loop.img");
        using (var file = new FileStream(BackingFile, FileMode.CreateNew))
        {
            file.SetLength(size);
            prepare?.Invoke(file);
        }

        Size = size;
        Reattach();
    }

    public string BackingFile { get; }

    public string Path { get; private set; } = string.Empty;

    public long Size { get; private set; }

    public DeviceNumber Number { get; private set; }

    public bool Attached { get; private set; }

    public string Directory(string name) => System.IO.Directory.CreateDirectory(System.IO.Path.Combine(_folder, name)).FullName;

    /// <summary>A fresh loop device over the same file.</summary>
    public void Reattach()
    {
        Path = Tool.Run("losetup", "--find", "--show", BackingFile).Trim();
        Number = SysfsBlockDeviceLocator.ParseDeviceNumber(File.ReadAllText($"/sys/class/block/{System.IO.Path.GetFileName(Path)}/dev"))!.Value;
        Attached = true;
    }

    /// <summary>
    /// Grows the backing file to <paramref name="size"/> and tells the loop driver (<c>losetup --set-capacity</c>), as a
    /// capacity rescan makes the guest see a grown SCSI disk. Never shrinks.
    /// </summary>
    public void Grow(long size)
    {
        if (size <= Size)
        {
            return;
        }

        using (var file = new FileStream(BackingFile, FileMode.Open))
        {
            file.SetLength(size);
        }

        Size = size;
        if (Attached)
        {
            Tool.Run("losetup", "--set-capacity", Path);
        }
    }

    /// <summary>
    /// <c>losetup --detach</c>. A device something (udev's probe) still has open only gets autoclear; the kernel lets go
    /// on the last close.
    /// </summary>
    public (int Exit, string Stderr) Detach()
    {
        var (exit, _, stderr) = Tool.TryRun("losetup", "--detach", Path);
        if (exit == 0)
        {
            Attached = false;
        }

        return (exit, stderr);
    }

    public void Dispose()
    {
        foreach (var target in File.ReadAllLines("/proc/self/mountinfo")
                     .Select(l => l.Split(' '))
                     .Where(f => f.Length > 4 && f[4].StartsWith(_folder, StringComparison.Ordinal))
                     .Select(f => f[4])
                     .Reverse())
        {
            Tool.TryRun("umount", "--lazy", target);
        }

        if (Attached)
        {
            Tool.TryRun("losetup", "--detach", Path);
        }

        try
        {
            System.IO.Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Runs a tool (PATH lookup, argument list, no shell).</summary>
public static class Tool
{
    public static string Run(string tool, params string[] arguments)
    {
        var (exit, stdout, stderr) = TryRun(tool, arguments);
        return exit == 0 ? stdout : throw new InvalidOperationException($"{tool} {string.Join(' ', arguments)} exited with {exit}: {stderr}");
    }

    public static (int Exit, string Stdout, string Stderr) TryRun(string tool, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>The volume attached to this node at a VMBus controller + LUN, as the agent sees it.</summary>
public sealed record LoopTarget(string Name, long SizeBytes);

/// <summary>
/// The agent's attachments, seen by the guest as loop devices: the first lookup of an attached volume creates a loop device
/// of the volume's size over a file kept per volume; <c>device/delete</c> detaches it (as the kernel removes a deleted SCSI
/// disk) and the next lookup after a re-attach gives the same file a new loop device, so data survives unstage/stage.
/// <paramref name="attachmentAt"/> says which volume the agent has at a controller + LUN (null: nothing there). Everything
/// else in the device layer is real.
/// </summary>
public sealed class LoopLocator(Func<Guid, int, LoopTarget?> attachmentAt) : IBlockDeviceLocator, IDisposable
{
    private readonly ConcurrentDictionary<string, LoopDevice> _loops = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Guid VmbusId, int Lun)> _placements = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public LoopDevice? LoopOf(string volume) => _loops.GetValueOrDefault(volume);

    public LocateResult Locate(Guid vmbusId, int lun)
    {
        var target = attachmentAt(vmbusId, lun);
        if (target is null)
        {
            return new DeviceNotLocated(LocateFailureKind.LunAbsent, "not attached (loop locator)", 0);
        }

        LoopDevice loop;
        lock (_gate)
        {
            loop = _loops.GetOrAdd(target.Name, _ => new LoopDevice(target.SizeBytes));
            if (!loop.Attached)
            {
                loop.Reattach();
            }
        }

        _placements[loop.Path] = (vmbusId, lun);
        return new BlockDevice(System.IO.Path.GetFileName(loop.Path), loop.Path, loop.Number, 0, lun);
    }

    public RescanResult Rescan(Guid vmbusId, int lun) => new Rescanned(0);

    public DeviceDeleteResult Delete(BlockDevice device)
    {
        lock (_gate)
        {
            var loop = _loops.Values.FirstOrDefault(l => l.Attached && l.Path == device.DevicePath && l.Number == device.Number);
            if (loop is null)
            {
                return new DeviceDeleteRefused("no such loop device (loop locator)");
            }

            var (exit, stderr) = loop.Detach();
            return exit == 0 ? new DeviceDeleted() : new DeviceDeleteFailed(stderr);
        }
    }

    public DeviceSizeResult ReadSize(BlockDevice device)
    {
        var text = File.ReadAllText($"/sys/class/block/{device.Name}/size").Trim();
        return new DeviceSize(long.Parse(text, System.Globalization.CultureInfo.InvariantCulture) * 512);
    }

    /// <summary>A capacity rescan: the loop device grows to the agent's current size of the volume attached there.</summary>
    public RescanResult RescanDevice(BlockDevice device)
    {
        if (!_placements.TryGetValue(device.DevicePath, out var placement) || attachmentAt(placement.VmbusId, placement.Lun) is not { } target)
        {
            return new Rescanned(0);
        }

        lock (_gate)
        {
            if (_loops.TryGetValue(target.Name, out var loop) && loop.Attached && loop.Path == device.DevicePath)
            {
                loop.Grow(target.SizeBytes);
            }
        }

        return new Rescanned(0);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var loop in _loops.Values)
            {
                loop.Dispose();
            }

            _loops.Clear();
        }
    }
}
