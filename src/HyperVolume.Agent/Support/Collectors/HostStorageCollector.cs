using System.Text.Json.Nodes;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>host.storage</c> → <c>host\storage.json</c>: volumes (<c>Win32_Volume</c>), disks (<c>MSFT_Disk</c>, never a
/// serial), and the VHDX root's volume: total, free and reserve as the agent computes them (<c>PoolCapacity</c>).
/// </summary>
public sealed class HostStorageCollector : ISupportCollector
{
    public string Name => "host.storage";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var json = new JsonObject();
        Collect.Rows(context, json, "volumes", @"root\cimv2",
            "SELECT Name, DriveLetter, Label, FileSystem, Capacity, FreeSpace, BlockSize FROM Win32_Volume",
            "Name", "DriveLetter", "Label", "FileSystem", "Capacity", "FreeSpace", "BlockSize");
        Collect.Rows(context, json, "disks", @"root\Microsoft\Windows\Storage",
            "SELECT * FROM MSFT_Disk",
            "Number", "Model", "BusType", "PartitionStyle", "Size", "IsClustered", "OperationalStatus");

        if (context.Root.Usable is { } root)
        {
            json["vhdRootVolume"] = context.DiskSpace.Measure(root).Value switch
            {
                DiskSpace space => new JsonObject
                {
                    ["totalBytes"] = space.TotalBytes,
                    ["freeBytes"] = space.FreeBytes,
                    ["reservePercent"] = context.Cluster.Capacity.ReservePercent,
                    ["reserveBytes"] = PoolCapacity.ReserveFor(space.TotalBytes, context.Cluster.Capacity.ReservePercent),
                    ["availableBytes"] = space.FreeBytes - PoolCapacity.ReserveFor(space.TotalBytes, context.Cluster.Capacity.ReservePercent),
                },
                DiskSpaceUnavailable unavailable => new JsonObject { ["error"] = unavailable.Reason },
                _ => null,
            };
        }
        else
        {
            json["vhdRootVolume"] = new JsonObject { ["notRead"] = context.Root.Problem ?? "no VHDX root" };
        }

        output.Json("host/storage.json", json);
        return Task.CompletedTask;
    }
}
