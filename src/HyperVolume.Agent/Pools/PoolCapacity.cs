using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// The volume holding the pool folder (the CSV). <see cref="ReserveBytes"/> = <c>Capacity:ReservePercent</c> of
/// <see cref="TotalBytes"/>; <see cref="AvailableBytes"/> = free − reserve, and may be negative.
/// </summary>
public sealed record CsvSpace(long TotalBytes, long FreeBytes, long ReserveBytes)
{
    public long AvailableBytes => FreeBytes - ReserveBytes;
}

public union CsvSpaceResult(CsvSpace, DiskSpaceUnavailable);

/// <summary>Live usage of a pool folder: every valid <c>&lt;name&gt;.vhdx</c> in it right now.</summary>
/// <param name="LargestVirtualBytes">The largest volume's virtual size (0 with no volumes).</param>
public sealed record PoolUsageNow(int VolumeCount, long VirtualBytes, long FileBytes, long LargestVirtualBytes = 0);

public sealed record PoolUsageUnknown(string Reason);

public union PoolUsageResult(PoolUsageNow, PoolUsageUnknown);

/// <summary>There isn't room on the CSV beyond the reserve.</summary>
public sealed record InsufficientSpace(long RequestedBytes, long AvailableBytes);

public union SpaceCheckResult(AllocationAllowed, QuotaExceeded, InsufficientSpace);

/// <summary>
/// Capacity and space rules, shared by the <c>capacity</c> request and by create/resize enforcement:
/// <list type="bullet">
/// <item>allocatable = min(quota − usedVirtual if a quota is set, csvFree − reserve), clamped to 0;</item>
/// <item>an allocation is refused over quota (<see cref="QuotaExceeded"/>), or when csvFree − reserve ≤ 0
/// (<see cref="InsufficientSpace"/>). VHDXs are dynamic, so their virtual size is not taken from the CSV up front.</item>
/// </list>
/// </summary>
public sealed class PoolCapacity(IDiskSpaceProbe diskSpace, IOptionsMonitor<CapacityOptions> options, VirtualDiskSizeCache sizes)
{
    public CsvSpaceResult MeasureSpace(string poolPath) => diskSpace.Measure(poolPath).Value switch
    {
        DiskSpace space => new CsvSpace(space.TotalBytes, space.FreeBytes, ReserveFor(space.TotalBytes, options.CurrentValue.ReservePercent)),
        DiskSpaceUnavailable unavailable => unavailable,
        _ => new DiskSpaceUnavailable("unexpected disk space result"),
    };

    /// <summary>Sums the pool folder now (sizes cached by path + last write), so it sees what other hosts just created.</summary>
    public Task<PoolUsageResult> MeasureUsageAsync(string poolPath, CancellationToken cancellationToken) =>
        MeasureUsageAsync(poolPath, sizes, cancellationToken);

    /// <summary><see cref="MeasureUsageAsync(string, CancellationToken)"/> with the given size cache (the <c>pool</c> commands).</summary>
    public static async Task<PoolUsageResult> MeasureUsageAsync(string poolPath, VirtualDiskSizeCache sizes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        int count = 0;
        long virtualBytes = 0;
        long fileBytes = 0;
        long largest = 0;
        foreach (var file in new DirectoryInfo(poolPath).EnumerateFiles("*" + VolumeFiles.DiskExtension))
        {
            if (!IsVolume(file))
            {
                continue;
            }

            switch ((await sizes.GetAsync(file.FullName, file.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false)).Value)
            {
                case VirtualDiskSize size:
                    count++;
                    virtualBytes += size.VirtualSizeBytes;
                    fileBytes += file.Length;
                    largest = Math.Max(largest, size.VirtualSizeBytes);
                    break;
                case HyperVError error:
                    return new PoolUsageUnknown($"{file.Name}: {error.Message}");
            }
        }

        return new PoolUsageNow(count, virtualBytes, fileBytes, largest);
    }

    /// <summary>
    /// How many volumes (valid <c>&lt;name&gt;.vhdx</c> files) the pool folder holds now, for <c>MaxVolumes</c>; no sizes
    /// are read. Null when the folder can't be listed.
    /// </summary>
    public static int? CountVolumes(string poolPath)
    {
        try
        {
            return new DirectoryInfo(poolPath).EnumerateFiles("*" + VolumeFiles.DiskExtension).Count(IsVolume);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A file the usage sum and the volume count include: a valid <c>&lt;name&gt;.vhdx</c>, not a reserved file.</summary>
    public static bool IsVolume(FileInfo file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return !VolumeFiles.IsReservedFile(file.Name) && VolumeFiles.Parse(file.Name) is { Kind: VolumeFileKind.Disk, Name: not null };
    }

    public static long ReserveFor(long totalBytes, int reservePercent) => (long)(totalBytes * (reservePercent / 100m));

    /// <summary>What the future CSI <c>GetCapacity</c> reports.</summary>
    public static long Allocatable(CsvSpace space, long? quotaBytes, long usedVirtualBytes)
    {
        var allocatable = space.AvailableBytes;
        if (quotaBytes is { } quota)
        {
            allocatable = Math.Min(allocatable, quota - usedVirtualBytes);
        }

        return Math.Max(0, allocatable);
    }

    /// <summary>
    /// Can <paramref name="requestedBytes"/> more virtual bytes be allocated? Quota first (usage must then be known),
    /// then the CSV reserve. For a resize, pass the increase only.
    /// </summary>
    public static SpaceCheckResult Check(CsvSpace space, long? quotaBytes, long usedVirtualBytes, long requestedBytes)
    {
        long? remaining = null;
        if (quotaBytes is { } quota)
        {
            if (PoolQuota.Check(quota, usedVirtualBytes, requestedBytes).Value is QuotaExceeded exceeded)
            {
                return exceeded;
            }

            remaining = quota - usedVirtualBytes - requestedBytes;
        }

        return space.AvailableBytes <= 0
            ? new InsufficientSpace(requestedBytes, Math.Max(0, space.AvailableBytes))
            : new AllocationAllowed(remaining);
    }
}
