using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.config</c> → <c>hypervolume\cluster.json</c> (masked) and <c>cluster-validation.txt</c>,
/// <c>hypervolume\config.json</c> (hash, validity, comments, the log levels in effect here), every
/// <c>_hosts\*.json</c> (masked) and <c>hypervolume\hosts.json</c> (live or stale per the 15-minute rule, and the
/// out-of-sync / storage-ID-mismatch findings <c>HostStatusService.Compare</c> computes), and the root marker (masked).
/// Skipped when the root isn't available.
/// </summary>
public sealed class HyperVolumeConfigCollector : ISupportCollector
{
    public string Name => "hypervolume.config";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Root.Usable is not { } root)
        {
            output.Skip($"the VHDX root isn't available: {context.Root.Problem}");
            return Task.CompletedTask;
        }

        var now = context.Time.GetUtcNow();
        var forbidden = Collect.Forbidden(context);
        var configFolder = VolumeFiles.ConfigFolderPath(root);
        var shared = ClusterConfigManager.SharedPath(root);
        if (SupportFiles.FolderProblem(configFolder) is { } configProblem)
        {
            // S3: a junctioned _config is never read through.
            output.Note($"{VolumeFiles.ConfigFolder} not read: {configProblem}");
        }
        else
        {
            output.MaskedCopy("hypervolume/cluster.json", shared, configFolder);
            if (Collect.Validation(shared, configFolder, forbidden, out _) is { } validation)
            {
                output.Text("hypervolume/cluster-validation.txt", validation);
            }
        }

        string? hash = null;
        bool? valid = null;
        var errors = 0;
        var levels = LogLevelPolicy.Describe(LogLevelPolicy.Bootstrap(context.AgentSettings.Logging.MinimumLevel));
        switch (context.SharedCluster?.Value)
        {
            case ClusterSettingsLoaded loaded:
                (hash, valid) = (loaded.Hash, true);
                levels = LogLevelPolicy.Describe(LogLevelPolicy.Resolve(
                    context.AgentSettings.Logging.MinimumLevel, ResolvedLogLevels.FromValidated(loaded.Settings.LogLevels), context.HostName, now));
                break;
            case ClusterSettingsInvalid invalid:
                (hash, valid, errors) = (invalid.Hash, false, invalid.Errors.Count);
                break;
        }

        // Host status files, only from a _hosts that is SYSTEM + Administrators only and no reparse point (S3); each read
        // through its handle, which must really be in _hosts. This host's applied hash comes from its own file.
        var hostsFolder = VolumeFiles.HostsFolderPath(root);
        var myStorageId = context.Root.Marker?.StorageId;
        var hosts = new JsonArray();
        var others = new List<OtherHost>();
        HostStatus? mine = null;
        var hostsProblem = Directory.Exists(hostsFolder) || File.Exists(hostsFolder) ? SupportTarget.Untrusted(hostsFolder, context.Acl) : null;
        var statuses = new List<(string File, string Stem, HostStatus? Status, string? Reason)>();
        if (hostsProblem is not null)
        {
            output.Note($"{VolumeFiles.HostsFolder} not read: {hostsProblem}");
        }
        else
        {
            foreach (var file in SupportFolders.Files(hostsFolder, "*.json"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var read = SupportFiles.ReadShared(file, hostsFolder, forbidden);
                var status = read.Content is { } content ? HostStatusService.Parse(content, out var reason) : null;
                statuses.Add((file, stem, status, read.Problem ?? (status is null ? "no host status in it" : null)));
                if (status is not null && string.Equals(stem, context.HostName, StringComparison.OrdinalIgnoreCase))
                {
                    mine = status;
                }
            }
        }

        var settle = HostStatusService.SettleTime(context.AgentSettings.Agent.ClusterConfigPollSeconds);
        var index = 0;
        var outOfSync = new List<string>();
        var mismatches = new List<string>();
        foreach (var (file, stem, status, reason) in statuses)
        {
            // S6: a file name is never used as a snapshot file name if it looks like a key (a GUID) or holds one.
            var copy = SupportPaths.IsValidHostName(stem) && !Guid.TryParse(stem, out _) && context.Scrubber.Scrub(stem).Hits == 0 ? stem : $"host-{++index}";
            output.MaskedCopy($"hypervolume/hosts/{copy}.json", file, hostsFolder);
            if (status is null)
            {
                hosts.Add(new JsonObject { ["file"] = $"{copy}.json", ["unreadable"] = reason });
                continue;
            }

            var live = HostStatusService.IsLive(status, now);
            var outOfSyncNow = HostStatusService.IsOutOfSync(mine?.AppliedConfigHash, mine?.AppliedAtUtc, status, now, settle);
            var sameHash = string.Equals(status.AppliedConfigHash, mine?.AppliedConfigHash, StringComparison.OrdinalIgnoreCase);
            var sameId = status.StorageId is null || myStorageId is null || status.StorageId == myStorageId;
            hosts.Add(new JsonObject
            {
                ["file"] = $"{copy}.json",
                ["hostName"] = status.HostName,
                ["agentVersion"] = status.AgentVersion,
                ["appliedConfigHash"] = status.AppliedConfigHash,
                ["lastHeartbeatUtc"] = Collect.Iso(status.LastHeartbeatUtc),
                ["live"] = live,
                ["sameHashAsThisHost"] = sameHash,
                ["appliedAtUtc"] = Collect.Iso(status.AppliedAtUtc),
                ["storageId"] = status.StorageId?.ToString("D"),
                ["sameStorageIdAsThisHost"] = sameId,
                ["hyperVUnavailableSinceUtc"] = Collect.Iso(status.HyperVUnavailableSinceUtc),
            });
            if (string.Equals(stem, context.HostName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            others.Add(new OtherHost(status.HostName, live, status.AppliedConfigHash, sameHash, status.StorageId, sameId, status.LastHeartbeatUtc, status.HyperVUnavailableSinceUtc,
                StillApplying: !sameHash && !outOfSyncNow));

            // The same rules as HostStatusService.Compare, over the files read safely above.
            var name = string.IsNullOrWhiteSpace(status.HostName) ? stem : status.HostName;
            if (live && outOfSyncNow)
            {
                outOfSync.Add($"{name} applied {status.AppliedConfigHash ?? "none"}");
            }

            if (live && status.StorageId is { } theirs && myStorageId is { } myId && theirs != myId)
            {
                mismatches.Add($"{name} reports {theirs}");
            }
        }

        outOfSync.Sort(StringComparer.OrdinalIgnoreCase);
        mismatches.Sort(StringComparer.OrdinalIgnoreCase);
        output.Json("hypervolume/hosts.json", new JsonObject
        {
            ["thisHostAppliedConfigHash"] = mine?.AppliedConfigHash,
            ["thisHostStorageId"] = myStorageId?.ToString("D"),
            ["staleAfterMinutes"] = HostStatusService.StaleAfter.TotalMinutes,
            ["outOfSyncAfterSeconds"] = settle.TotalSeconds,
            ["notRead"] = hostsProblem,
            ["hosts"] = hosts,
            ["configOutOfSync"] = new JsonArray([.. outOfSync.Select(h => (JsonNode)h)]),
            ["storageIdMismatch"] = new JsonArray([.. mismatches.Select(h => (JsonNode)h)]),
        });

        output.MaskedCopy("hypervolume/marker.json", VhdRootMarker.PathFor(root), root);
        output.Json("hypervolume/config.json", new JsonObject
        {
            ["sharedPath"] = shared,
            ["sha256"] = hash,
            ["valid"] = valid,
            ["errors"] = errors,
            ["rulesInEffectFrom"] = context.ClusterSource,
            ["note"] = context.ClusterNote,
            ["logLevelsOnThisHost"] = levels,
            ["storageId"] = myStorageId?.ToString("D"),
            ["markerCreatedUtc"] = Collect.Iso(context.Root.Marker?.CreatedUtc),
            ["markerCreatedByHost"] = context.Root.Marker?.CreatedByHost,
        });
        output.Fact(new ConfigFact(hash, valid, errors, context.ClusterSource, context.ClusterNote, mine?.AppliedConfigHash, others,
            outOfSync,
            mismatches,
            levels,
            mine?.HyperVUnavailableSinceUtc));
        return Task.CompletedTask;
    }
}
