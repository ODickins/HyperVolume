using System.Globalization;
using System.Text;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Devices;

/// <summary>The guest block device for a VMBus controller + LUN.</summary>
/// <param name="Name">The kernel name (<c>sdc</c>): for messages only, never for identity.</param>
/// <param name="DevicePath"><c>/dev/&lt;name&gt;</c>.</param>
/// <param name="Number">major:minor from sysfs <c>dev</c>: the identity compared everywhere else.</param>
/// <param name="ScsiHost">The SCSI host number <c>N</c> (probe-order dependent; only for sysfs paths in this boot).</param>
public sealed record BlockDevice(string Name, string DevicePath, DeviceNumber Number, int ScsiHost, int Lun)
{
    public string ScsiAddress => $"{ScsiHost}:0:0:{Lun}";

    public DeviceLocation ToRuleLocation() => new DeviceFound(Number);
}

public enum LocateFailureKind
{
    /// <summary><c>/sys/bus/vmbus/devices/&lt;guid&gt;</c> doesn't exist.</summary>
    ControllerMissing,

    /// <summary>The VMBus device's <c>class_id</c> isn't Hyper-V synthetic SCSI (or can't be read).</summary>
    NotScsiController,

    /// <summary>No <c>hostN</c> under the controller (storvsc hasn't probed it yet).</summary>
    NoScsiHost,

    /// <summary>More than one <c>hostN</c> under the controller.</summary>
    MultipleScsiHosts,

    /// <summary>No <c>/sys/class/scsi_device/N:0:0:&lt;lun&gt;</c>: the disk isn't (yet) visible.</summary>
    LunAbsent,

    /// <summary>The SCSI device exists but has no block device (yet).</summary>
    NoBlockDevice,

    /// <summary>More than one block device under the SCSI device.</summary>
    MultipleBlockDevices,

    /// <summary>The SCSI device isn't under this controller's <c>hostN</c> in <c>/sys/devices</c>.</summary>
    WrongController,

    /// <summary>A sysfs file was missing or malformed where it must exist (e.g. <c>dev</c>).</summary>
    Unreadable,
}

/// <summary>No single device: <see cref="Kind"/> says why.</summary>
/// <param name="ScsiHost">The controller's <c>hostN</c>, when it was found (rescan needs it).</param>
public sealed record DeviceNotLocated(LocateFailureKind Kind, string Reason, int? ScsiHost = null)
{
    /// <summary>More than one candidate: never pick one.</summary>
    public bool IsAmbiguous => Kind is LocateFailureKind.MultipleScsiHosts or LocateFailureKind.MultipleBlockDevices;

    /// <summary>Could still appear by itself (hot-add in progress): worth polling for.</summary>
    public bool MayAppear => Kind is LocateFailureKind.ControllerMissing or LocateFailureKind.NoScsiHost
        or LocateFailureKind.LunAbsent or LocateFailureKind.NoBlockDevice;

    /// <summary>
    /// For <see cref="NodeUnstageRules"/>: every failure is "not found". That is safe there: not found → one rescan →
    /// still not found → <c>Aborted</c>, never a detach.
    /// </summary>
    public DeviceLocation ToRuleLocation() => new DeviceNotFound();
}

public union LocateResult(BlockDevice, DeviceNotLocated);

/// <summary>The targeted rescan was written to <c>scsi_host/hostN/scan</c>.</summary>
public sealed record Rescanned(int ScsiHost);

public sealed record RescanFailed(string Reason);

public union RescanResult(Rescanned, RescanFailed);

/// <summary><c>1</c> was written to the SCSI device's <c>delete</c>.</summary>
public sealed record DeviceDeleted;

/// <summary>The SCSI address no longer leads to the same major:minor (or to any device): nothing was written.</summary>
public sealed record DeviceDeleteRefused(string Reason);

/// <summary>The write to <c>delete</c> failed.</summary>
public sealed record DeviceDeleteFailed(string Reason);

public union DeviceDeleteResult(DeviceDeleted, DeviceDeleteRefused, DeviceDeleteFailed);

/// <summary>
/// Finds the guest block device for the agent's VMBus ID + LUN (CLAUDE.md "Guest disk lookup", steps 2–4) and does the
/// sysfs writes on it: the targeted rescan and <c>device/delete</c>. Never uses <c>/dev/disk/by-path</c>, the host
/// number from elsewhere, an <c>sdX</c> name or "the newest disk".
/// </summary>
public interface IBlockDeviceLocator
{
    LocateResult Locate(Guid vmbusId, int lun);

    /// <summary><c>echo "0 0 &lt;lun&gt;" &gt; /sys/class/scsi_host/hostN/scan</c> for the controller's <c>hostN</c>.</summary>
    RescanResult Rescan(Guid vmbusId, int lun);

    /// <summary>
    /// Re-checks that <c>/sys/class/scsi_device/N:0:0:&lt;lun&gt;/device/block/&lt;name&gt;/dev</c> is still
    /// <see cref="BlockDevice.Number"/>, then writes <c>1</c> to <c>/sys/class/scsi_device/N:0:0:&lt;lun&gt;/device/delete</c>.
    /// </summary>
    DeviceDeleteResult Delete(BlockDevice device);

    /// <summary>The device's size from sysfs (<c>block/&lt;name&gt;/size</c> × 512), without opening it (NodeStage step 5).</summary>
    DeviceSizeResult ReadSize(BlockDevice device);

    /// <summary><c>echo 1 &gt; /sys/class/scsi_device/N:0:0:&lt;lun&gt;/device/rescan</c>: re-reads the capacity (step 5, once).</summary>
    RescanResult RescanDevice(BlockDevice device);
}

/// <summary><see cref="IBlockDeviceLocator"/> over a sysfs tree (default <c>/sys</c>; tests use a fixture copy).</summary>
public sealed class SysfsBlockDeviceLocator(string sysfsRoot = "/sys") : IBlockDeviceLocator
{
    /// <summary>Hyper-V synthetic SCSI controller (storvsc) VMBus class.</summary>
    public const string StorvscClassId = "ba6163d9-04a1-4d29-b605-72e2ffb1dc7f";

    public string SysfsRoot { get; } = sysfsRoot;

    public LocateResult Locate(Guid vmbusId, int lun)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lun);
        if (FindHost(vmbusId, out var host) is { } missing)
        {
            return missing;
        }

        var address = $"{host.Number}:0:0:{lun}";
        var scsiDevice = Path.Combine(SysfsRoot, "class", "scsi_device", address, "device");
        if (!Directory.Exists(scsiDevice))
        {
            return new DeviceNotLocated(LocateFailureKind.LunAbsent, $"no SCSI device {address}", host.Number);
        }

        // Cross-check in /sys/devices: the SCSI device must sit under this controller's hostN.
        var deviceReal = LinuxNative.RealPath(scsiDevice, out _);
        var hostReal = LinuxNative.RealPath(host.Path, out _);
        if (deviceReal is null || hostReal is null)
        {
            return new DeviceNotLocated(LocateFailureKind.Unreadable, $"SCSI device {address} or host{host.Number} couldn't be resolved", host.Number);
        }

        if (!deviceReal.StartsWith(hostReal + "/", StringComparison.Ordinal))
        {
            return new DeviceNotLocated(LocateFailureKind.WrongController, $"SCSI device {address} isn't under controller {vmbusId}", host.Number);
        }

        var blockDir = Path.Combine(scsiDevice, "block");
        var blocks = Directory.Exists(blockDir) ? Directory.GetFileSystemEntries(blockDir).Select(Path.GetFileName).ToArray() : [];
        switch (blocks.Length)
        {
            case 0:
                return new DeviceNotLocated(LocateFailureKind.NoBlockDevice, $"SCSI device {address} has no block device", host.Number);
            case > 1:
                return new DeviceNotLocated(
                    LocateFailureKind.MultipleBlockDevices, $"SCSI device {address} has {blocks.Length} block devices", host.Number);
        }

        var name = blocks[0]!;
        if (!IsSafeName(name))
        {
            return new DeviceNotLocated(LocateFailureKind.Unreadable, $"SCSI device {address} has an unexpected block device name", host.Number);
        }

        if (ReadDeviceNumber(Path.Combine(blockDir, name, "dev")) is not { } number)
        {
            return new DeviceNotLocated(LocateFailureKind.Unreadable, $"{name}: sysfs dev is missing or malformed", host.Number);
        }

        return new BlockDevice(name, "/dev/" + name, number, host.Number, lun);
    }

    public RescanResult Rescan(Guid vmbusId, int lun)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lun);
        if (FindHost(vmbusId, out var host) is { } missing)
        {
            return new RescanFailed(missing.Reason);
        }

        var scan = Path.Combine(SysfsRoot, "class", "scsi_host", $"host{host.Number}", "scan");
        return WriteSysfs(scan, $"0 0 {lun.ToString(CultureInfo.InvariantCulture)}") is { } error
            ? new RescanFailed($"host{host.Number}/scan: {error}")
            : new Rescanned(host.Number);
    }

    public DeviceDeleteResult Delete(BlockDevice device)
    {
        if (!IsSafeName(device.Name))
        {
            return new DeviceDeleteRefused("unexpected block device name");
        }

        var scsiDevice = Path.Combine(SysfsRoot, "class", "scsi_device", device.ScsiAddress, "device");
        var current = ReadDeviceNumber(Path.Combine(scsiDevice, "block", device.Name, "dev"));
        if (current != device.Number)
        {
            return new DeviceDeleteRefused(current is null
                ? $"SCSI device {device.ScsiAddress} no longer has {device.Name}"
                : $"SCSI device {device.ScsiAddress} is now {current}, not {device.Number}");
        }

        return WriteSysfs(Path.Combine(scsiDevice, "delete"), "1") is { } error
            ? new DeviceDeleteFailed($"{device.ScsiAddress}/delete: {error}")
            : new DeviceDeleted();
    }

    public DeviceSizeResult ReadSize(BlockDevice device)
    {
        if (!IsSafeName(device.Name))
        {
            return new DeviceUnreadable("unexpected block device name");
        }

        var text = ReadText(Path.Combine(SysfsRoot, "class", "scsi_device", device.ScsiAddress, "device", "block", device.Name, "size"))?.Trim();
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var sectors) && sectors <= long.MaxValue / 512
            ? new DeviceSize(sectors * 512)
            : new DeviceUnreadable($"{device.Name}: sysfs size is missing or malformed");
    }

    public RescanResult RescanDevice(BlockDevice device)
    {
        var rescan = Path.Combine(SysfsRoot, "class", "scsi_device", device.ScsiAddress, "device", "rescan");
        return WriteSysfs(rescan, "1") is { } error
            ? new RescanFailed($"{device.ScsiAddress}/rescan: {error}")
            : new Rescanned(device.ScsiHost);
    }

    private sealed record FoundHost(int Number, string Path);

    private DeviceNotLocated? FindHost(Guid vmbusId, out FoundHost host)
    {
        host = new FoundHost(-1, "");
        var id = vmbusId.ToString("D");
        var controller = Path.Combine(SysfsRoot, "bus", "vmbus", "devices", id);
        if (!Directory.Exists(controller))
        {
            return new DeviceNotLocated(LocateFailureKind.ControllerMissing, $"no VMBus device {id}");
        }

        var classId = ReadText(Path.Combine(controller, "class_id"))?.Trim().Trim('{', '}');
        if (!string.Equals(classId, StorvscClassId, StringComparison.OrdinalIgnoreCase))
        {
            return new DeviceNotLocated(
                LocateFailureKind.NotScsiController,
                classId is null ? $"VMBus device {id} has no readable class_id" : $"VMBus device {id} isn't a SCSI controller (class_id {classId})");
        }

        var hosts = Directory.EnumerateDirectories(controller)
            .Select(Path.GetFileName)
            .Select(name => name is { Length: > 4 } && name.StartsWith("host", StringComparison.Ordinal)
                && int.TryParse(name.AsSpan(4), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1)
            .Where(n => n >= 0)
            .ToArray();
        switch (hosts.Length)
        {
            case 0:
                return new DeviceNotLocated(LocateFailureKind.NoScsiHost, $"VMBus device {id} has no SCSI host yet");
            case > 1:
                return new DeviceNotLocated(LocateFailureKind.MultipleScsiHosts, $"VMBus device {id} has {hosts.Length} SCSI hosts");
        }

        host = new FoundHost(hosts[0], Path.Combine(controller, $"host{hosts[0]}"));
        return null;
    }

    private static bool IsSafeName(string name) =>
        name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Parses sysfs <c>dev</c> (<c>"8:32\n"</c>).</summary>
    public static DeviceNumber? ParseDeviceNumber(string? text)
    {
        var parts = text?.Trim().Split(':');
        return parts is [var major, var minor]
            && uint.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out var ma)
            && uint.TryParse(minor, NumberStyles.None, CultureInfo.InvariantCulture, out var mi)
            ? new DeviceNumber(ma, mi)
            : null;
    }

    private static DeviceNumber? ReadDeviceNumber(string path) => ParseDeviceNumber(ReadText(path));

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>One write at offset 0 of an existing file (sysfs attributes take a single write); null on success.</summary>
    private static string? WriteSysfs(string path, string value)
    {
        using var handle = LinuxNative.Open(path, LinuxNative.O_WRONLY | LinuxNative.O_CLOEXEC, out var errno);
        if (handle is null)
        {
            return LinuxNative.Describe(errno);
        }

        try
        {
            RandomAccess.Write(handle, Encoding.ASCII.GetBytes(value), 0);
            return null;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }
}

/// <summary>How long and how to wait for a hot-added disk (CLAUDE.md "Guest disk lookup", step 5).</summary>
/// <param name="Budget">Total time to wait.</param>
/// <param name="ScanAfter">Poll this long before the one targeted rescan.</param>
/// <param name="PollInterval">Time between lookups.</param>
public sealed record DeviceWaitOptions(TimeSpan Budget, TimeSpan ScanAfter, TimeSpan PollInterval)
{
    public static DeviceWaitOptions Default { get; } = new(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
}

public static class DeviceWaiter
{
    /// <summary>
    /// Polls <see cref="IBlockDeviceLocator.Locate"/> until the device appears; after <see cref="DeviceWaitOptions.ScanAfter"/>
    /// writes one targeted rescan and keeps waiting until <see cref="DeviceWaitOptions.Budget"/> is spent; the rescan is
    /// written even when the clock has already passed the budget, then the device is looked up once more (a
    /// <see cref="DeviceWaitOptions.ScanAfter"/> at or past the budget means no rescan at all). Returns at
    /// once on a failure that can't fix itself (wrong class, ambiguous, wrong controller, unreadable); otherwise the
    /// last result. Only cancellation throws.
    /// </summary>
    public static async Task<LocateResult> WaitForDeviceAsync(
        this IBlockDeviceLocator locator, Guid vmbusId, int lun, DeviceWaitOptions options, TimeProvider time, CancellationToken cancellationToken)
    {
        var start = time.GetTimestamp();
        var scanned = false;
        while (true)
        {
            var result = locator.Locate(vmbusId, lun);
            if (result.Value is BlockDevice || result.Value is DeviceNotLocated { MayAppear: false })
            {
                return result;
            }

            // The scan comes before the budget check: a stall (a paused VM, a starved thread pool) can carry one poll
            // from before ScanAfter to past the budget, and the planned rescan must still happen once, followed by a
            // last look. ScanAfter >= Budget plans no scan (NodeUnstage's wait after its own rescan).
            var elapsed = time.GetElapsedTime(start);
            if (!scanned && options.ScanAfter < options.Budget && elapsed >= options.ScanAfter)
            {
                scanned = true;
                locator.Rescan(vmbusId, lun);
                continue;
            }

            if (elapsed >= options.Budget)
            {
                return result;
            }

            var wait = options.PollInterval;
            if (options.Budget - elapsed < wait)
            {
                wait = options.Budget - elapsed;
            }

            await Task.Delay(wait, time, cancellationToken).ConfigureAwait(false);
        }
    }
}
