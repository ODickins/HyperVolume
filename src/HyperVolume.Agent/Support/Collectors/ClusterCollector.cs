using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>cluster</c> → <c>cluster\cluster.json</c>: the failover cluster from <c>root\MSCluster</c> (DCOM with packet
/// privacy, amendment 19): cluster, nodes, Cluster Shared Volumes and disk partitions, named properties only, and
/// which CSV holds the VHDX root. Skipped when the namespace doesn't exist (not clustered).
/// <b>Verify on a real host:</b> the CSV class's property names; a property that doesn't exist is simply absent.
/// </summary>
public sealed class ClusterCollector : ISupportCollector
{
    public const string Namespace = @"root\MSCluster";

    public string Name => "cluster";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var json = new JsonObject();
        switch (context.System.Cim.Query(Namespace, "SELECT * FROM MSCluster_Cluster", packetPrivacy: true).Value)
        {
            case CimNotPresent missing:
                output.Skip($"not clustered ({missing.What})");
                output.Fact(new ClusterFact(false, null, 0, [], null, null));
                return Task.CompletedTask;
            case CimFailed failed:
                throw new InvalidOperationException($"MSCluster_Cluster: {failed.Message}");
            case CimRows rows:
                json["cluster"] = new JsonArray([.. rows.Rows.Select(r => (JsonNode)Collect.Pick(r, "Name", "ClusterFunctionalLevel", "QuorumType", "QuorumTypeValue", "SharedVolumesRoot"))]);
                break;
        }

        var nodes = Query(context, json, "nodes", "MSCluster_Node", "Name", "State", "NodeWeight", "DynamicWeight", "NodeHighestVersion", "NodeLowestVersion");
        // Property names not verified on a real cluster (C4): whatever of these exists is written, the rest is unknown.
        var csvs = Query(context, json, "sharedVolumes", "MSCluster_ClusterSharedVolume", "Name", "VolumeName", "VolumeGuid", "OwnerNode", "FaultState", "BackupState",
            "RedirectedAccess", "State", "StateInfo", "Status", "SharedVolumeInfo");
        var partitions = Query(context, json, "diskPartitions", "MSCluster_DiskPartition", "Path", "VolumeLabel", "TotalSize", "FreeSpace", "FileSystem", "MountPoints", "VolumeGuid");

        string? rootCsv = null;
        if (context.Root.Path is { } root)
        {
            rootCsv = csvs?.OfType<JsonObject>().FirstOrDefault(c => HoldsRoot(c, root)) is { } csv
                ? DescribeCsv(csv)
                : partitions?.OfType<JsonObject>().FirstOrDefault(p => HoldsRoot(p, root)) is { } partition ? partition["Path"]?.ToString() : null;
            json["vhdRootCsv"] = rootCsv;
        }

        output.Json("cluster/cluster.json", json);
        var name = json["cluster"] is JsonArray and [JsonObject c, ..] ? c["Name"]?.ToString() : null;
        output.Fact(new ClusterFact(true, name, nodes?.Count ?? 0,
            [.. nodes?.OfType<JsonObject>().Select(n => (n["Name"]?.ToString() ?? "?") + " " + (n["State"]?.ToString() ?? "?")) ?? []], rootCsv, null));
        return Task.CompletedTask;
    }

    private static string DescribeCsv(JsonObject csv)
    {
        var known = new[] { ("state", "State"), ("fault state", "FaultState"), ("redirected access", "RedirectedAccess"), ("owner", "OwnerNode") }
            .Where(f => csv[f.Item2] is not null)
            .Select(f => $"{f.Item1} {csv[f.Item2]}")
            .ToList();
        return $"{csv["Name"]?.ToString() ?? "?"} ({(known.Count == 0 ? "state unknown" : string.Join(", ", known))})";
    }

    private static JsonArray? Query(SupportContext context, JsonObject json, string property, string className, params string[] names)
    {
        switch (context.System.Cim.Query(Namespace, $"SELECT * FROM {className}", packetPrivacy: true).Value)
        {
            case CimRows rows:
                var array = new JsonArray([.. rows.Rows.Select(r => (JsonNode)Collect.Pick(r, names))]);
                json[property] = array;
                return array;
            case CimNotPresent missing:
                json[property] = new JsonObject { ["notPresent"] = missing.What };
                return null;
            case CimFailed failed:
                json[property] = new JsonObject { ["error"] = failed.Message };
                return null;
            default:
                return null;
        }
    }

    /// <summary>True when a path the row names (volume name, path, mount points) is the VHDX root or a folder above it.</summary>
    internal static bool HoldsRoot(JsonObject row, string root)
    {
        var candidates = new List<string>();
        foreach (var name in new[] { "VolumeName", "Path", "Name" })
        {
            if (row[name] is JsonValue v && v.ToString() is { Length: > 0 } text)
            {
                candidates.Add(text);
            }
        }

        if (row["MountPoints"] is JsonArray mounts)
        {
            candidates.AddRange(mounts.Select(m => m?.ToString()).OfType<string>());
        }

        static string Folder(string path) => path.Replace('/', '\\').TrimEnd('\\') + "\\";
        var normalisedRoot = Folder(root);
        return candidates.Any(c => c.Length > 3 && normalisedRoot.StartsWith(Folder(c), StringComparison.OrdinalIgnoreCase));
    }
}
