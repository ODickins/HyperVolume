using System.Text.Json.Nodes;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.pools</c> → <c>hypervolume\pools.json</c>: every pool folder (and every configured pool without one):
/// its settings and limits, its usage (count, virtual and file sizes, as <c>PoolCapacity</c> sums them; each disk's info
/// asked once for the whole snapshot), and which of this host's VMs it is assigned. A pool whose usage can't be read is
/// marked, not fatal. Up to 5 minutes (amendment 3).
/// </summary>
public sealed class HyperVolumePoolsCollector : ISupportCollector
{
    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromMinutes(5);

    public string Name => "hypervolume.pools";

    public TimeSpan Timeout(SupportContext context) => Max(context.Options.CollectorTimeout, MinimumTimeout);

    public async Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Root.Usable is not { } root)
        {
            output.Skip($"the VHDX root isn't available: {context.Root.Problem}");
            return;
        }

        var options = context.Cluster.Pools;
        var folders = SupportFolders.PoolFolders(root) ?? throw new IOException("the VHDX root can't be listed");
        var configured = options.EffectiveOverrides
            .Select(o => PoolNames.Normalise(o.Name).Value is ValidPoolName valid ? valid.Name : null)
            .OfType<string>()
            .Concat(options.Default.Enabled ? [PoolNames.DefaultFolder] : []);
        var names = folders.Concat(configured).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var scope = await context.VmScopeAsync(cancellationToken).ConfigureAwait(false);
        var catalog = context.Catalog;
        var assignments = (scope.Listing is null ? [] : scope.InScope)
            .Select(vm => (Vm: vm.Name, Pool: catalog.Assign(vm.Name, vm.Notes).Value is PoolAssigned a ? a.Pool.Name : null))
            .Where(a => a.Pool is not null)
            .ToList();

        var sizes = new VirtualDiskSizeCache(context.HyperV);
        var pools = new JsonArray();
        var facts = new List<PoolFact>();
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = PoolCatalog.Describe(options, name);
            var isConfigured = PoolCatalog.DescribeConfigured(options, name) is not null;
            var entry = options.EffectiveOverrides.FirstOrDefault(o => PoolNames.Normalise(o.Name).Value is ValidPoolName v && v.Name == name);
            var path = VolumeFiles.PoolPath(root, name);
            var pool = new JsonObject
            {
                ["name"] = name,
                ["folderExists"] = folders.Contains(name),
                ["configured"] = isConfigured,
                ["implicit"] = !isConfigured,
                ["quotaGB"] = info.QuotaGB,
                ["maxVolumeGB"] = info.MaxVolumeGB,
                ["maxVolumes"] = info.MaxVolumes,
                ["suspended"] = info.Suspended,
                ["description"] = entry?.Description,
                ["vmNamePatterns"] = entry?.VmNamePatterns is { } patterns ? new JsonArray([.. patterns.Select(p => (JsonNode?)p)]) : null,
                ["vmsOnThisHost"] = new JsonArray([.. assignments.Where(a => a.Pool == name).Select(a => (JsonNode)a.Vm)]),
            };
            PoolFact fact;
            if (!folders.Contains(name))
            {
                fact = new PoolFact(name, isConfigured, 0, 0, 0, null);
            }
            else
            {
                try
                {
                    switch ((await PoolCapacity.MeasureUsageAsync(path, sizes, cancellationToken).ConfigureAwait(false)).Value)
                    {
                        case PoolUsageNow usage:
                            pool["usage"] = new JsonObject
                            {
                                ["volumes"] = usage.VolumeCount,
                                ["virtualBytes"] = usage.VirtualBytes,
                                ["fileBytes"] = usage.FileBytes,
                                ["largestVirtualBytes"] = usage.LargestVirtualBytes,
                            };
                            fact = new PoolFact(name, isConfigured, usage.VolumeCount, usage.VirtualBytes, usage.FileBytes, null);
                            break;
                        case PoolUsageUnknown unknown:
                            pool["usage"] = new JsonObject { ["unknown"] = unknown.Reason, ["volumes"] = PoolCapacity.CountVolumes(path) };
                            fact = new PoolFact(name, isConfigured, PoolCapacity.CountVolumes(path), null, null, unknown.Reason);
                            break;
                        default:
                            fact = new PoolFact(name, isConfigured, null, null, null, "unknown");
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    pool["usage"] = new JsonObject { ["unknown"] = ex.Message };
                    fact = new PoolFact(name, isConfigured, null, null, null, ex.Message);
                }
            }

            pools.Add(pool);
            facts.Add(fact);
        }

        long? free = null;
        long? reserve = null;
        var json = new JsonObject { ["pools"] = pools, ["allowImplicit"] = options.AllowImplicit, ["defaultEnabled"] = options.Default.Enabled };
        if (context.DiskSpace.Measure(root).Value is DiskSpace space)
        {
            free = space.FreeBytes;
            reserve = PoolCapacity.ReserveFor(space.TotalBytes, context.Cluster.Capacity.ReservePercent);
            json["csv"] = new JsonObject { ["totalBytes"] = space.TotalBytes, ["freeBytes"] = free, ["reserveBytes"] = reserve, ["availableBytes"] = free - reserve };
        }

        output.Json("hypervolume/pools.json", json);
        output.Fact(new PoolsFact(facts, free, reserve));
    }

    internal static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
