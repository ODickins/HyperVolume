using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Devices;

/// <summary>
/// Reads every identity a guest block device exposes, for <see cref="DiskIdentityRules.Compare"/>. Where Hyper-V puts
/// the VHDX's disk ID inside a Linux guest is <b>unverified</b>, so this reads all the candidates:
/// <c>/sys/class/scsi_device/N:0:0:L/device/vpd_pg83</c> (device identification, one source per designator),
/// <c>vpd_pg80</c> (unit serial number), <c>wwid</c>, and the names of the <c>/dev/disk/by-id</c> links that point at the
/// device (udev's <c>wwn-*</c> / <c>scsi-*</c>). <c>tools/capture-sysfs.sh</c> captures the same files.
/// </summary>
public interface IDiskIdentityProbe
{
    /// <summary>Never throws: unreadable files are skipped.</summary>
    IReadOnlyList<IdentitySource> Read(BlockDevice device);
}

public sealed class SysfsDiskIdentityProbe(string sysfsRoot = "/sys", string devRoot = "/dev") : IDiskIdentityProbe
{
    public IReadOnlyList<IdentitySource> Read(BlockDevice device)
    {
        var sources = new List<IdentitySource>();
        var scsiDevice = Path.Combine(sysfsRoot, "class", "scsi_device", device.ScsiAddress, "device");

        if (ReadBytes(Path.Combine(scsiDevice, "vpd_pg83")) is { } page83)
        {
            sources.AddRange(VpdPages.ParsePage83(page83));
        }

        if (ReadBytes(Path.Combine(scsiDevice, "vpd_pg80")) is { } page80 && VpdPages.ParsePage80(page80) is { } serial)
        {
            sources.Add(serial);
        }

        if (ReadBytes(Path.Combine(scsiDevice, "wwid")) is { } wwid
            && System.Text.Encoding.UTF8.GetString(wwid).Trim('\0', ' ', '\n') is { Length: > 0 } text)
        {
            sources.Add(new IdentitySource("wwid", text, null));
        }

        sources.AddRange(ByIdNames(device.Name).Select(name => new IdentitySource("by-id/" + name, name, null)));
        return sources;
    }

    private IEnumerable<string> ByIdNames(string deviceName)
    {
        var byId = Path.Combine(devRoot, "disk", "by-id");
        string[] links;
        try
        {
            links = Directory.Exists(byId) ? Directory.GetFiles(byId) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var link in links.Order(StringComparer.Ordinal))
        {
            string? target;
            try
            {
                target = new FileInfo(link).LinkTarget;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            // Only the whole device (../../sdb), never a partition (../../sdb1).
            if (target is not null && Path.GetFileName(target) == deviceName)
            {
                yield return Path.GetFileName(link);
            }
        }
    }

    private static byte[]? ReadBytes(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            // Read to EOF: sysfs reports 4096 as every attribute's size, which File.ReadAllBytes would trust.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
