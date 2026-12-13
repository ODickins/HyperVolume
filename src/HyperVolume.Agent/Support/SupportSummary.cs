using System.Globalization;
using System.Text;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary>Everything <c>summary.txt</c> is written from: the collected facts, not new queries.</summary>
public sealed record SummaryInput(
    string Host,
    DateTimeOffset CreatedUtc,
    string AgentVersion,
    string Target,
    string? TargetNote,
    SupportRoot Root,
    SupportFacts Facts,
    IReadOnlyList<CollectorRecord> Collectors,
    int ScrubbedKeys,
    IReadOnlyList<string> KeyWarnings,
    IReadOnlyList<VolumeKey> TargetVolumes);

/// <summary>
/// <c>summary.txt</c>: one page per host. The targeted volumes first (<c>--volume</c>), then a <b>Problems</b> list
/// (everything the collectors found that the agent would warn about), then the host, cluster, agent, root, pools, keys,
/// VMs, the view's totals and the collectors' outcomes.
/// </summary>
public static class SupportSummary
{
    /// <summary>At most this many of the view's problems are repeated here (the rest are in <c>view\problems.txt</c>).</summary>
    public const int MaxViewProblems = 25;

    public static string Render(SummaryInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var f = input.Facts;
        var os = f.Get<OsFact>();
        var hotfixes = f.Get<HotfixFact>();
        var hardware = f.Get<HardwareFact>();
        var cluster = f.Get<ClusterFact>();
        var service = f.Get<ServiceFact>();
        var install = f.Get<InstallFact>();
        var config = f.Get<ConfigFact>();
        var pools = f.Get<PoolsFact>();
        var keys = f.Get<KeysFact>();
        var vms = f.Get<VmsFact>();
        var view = f.Get<HostViewResult>();

        var text = new StringBuilder();
        text.Append($"HyperVolume support snapshot: {input.Host} at {SupportText.Utc(input.CreatedUtc)} (agent {input.AgentVersion})\n");
        text.Append($"Written to: {input.Target}{(input.TargetNote is { } note ? $" ({note})" : "")}\n");

        if (input.TargetVolumes.Count > 0)
        {
            text.Append("\nTARGETED VOLUMES\n");
            foreach (var key in input.TargetVolumes)
            {
                var row = view?.Volumes.Volumes.FirstOrDefault(v => v.Pool == key.Pool && v.Name == key.Name);
                text.Append(row is null
                    ? $"  {key}: not in this host's view{(view is null ? " (the view wasn't collected)" : "")}\n"
                    : $"  {key}: VHDX {(row.Vhdx.Stat == ViewStat.No ? "NO" : row.Vhdx.Stat)}; lease {HostViewText.Lease(row.Lease, input.CreatedUtc)}; attached here {Attached(row)}; verdict: {row.VerdictText}\n");
                text.Append($"    full entry and log lines: view/{LogsCollector.VolumeFileName(key)}\n");
            }
        }

        var problems = Problems(input, os, cluster, service, config, keys, vms, view);
        text.Append($"\nPROBLEMS ({problems.Count})\n");
        text.Append(problems.Count == 0 ? "  none found\n" : string.Concat(problems.Select(p => $"  - {ControlChars.Escape(p)}\n")));

        text.Append("\nHOST\n");
        text.Append($"  OS:        {os?.Caption ?? "?"} build {os?.Build ?? "?"}.{os?.Ubr?.ToString(CultureInfo.InvariantCulture) ?? "?"}{(os?.DisplayVersion is { } dv ? $" ({dv})" : "")}{(os?.InstallationType is { } it ? $", {it}" : "")}\n");
        if (os?.LastBootUtc is { } boot)
        {
            text.Append($"  Last boot: {SupportText.Utc(boot)}\n");
        }

        text.Append($"  Reboot:    {(os is null ? "?" : os.RebootPending.Count > 0 ? "PENDING (" + string.Join(", ", os.RebootPending) + ")" : "not pending")}\n");
        text.Append($"  Hotfixes:  {(hotfixes is null ? "?" : hotfixes.Ids.Count == 0 ? "none listed" : $"{hotfixes.Ids.Count}: {string.Join(", ", hotfixes.Ids)}")}\n");
        text.Append($"  Hardware:  {Join(hardware?.Manufacturer, hardware?.Model)}; {hardware?.Cpu ?? "?"}; {SupportText.Size(hardware?.MemoryBytes)} RAM; domain {hardware?.Domain ?? "?"}\n");

        text.Append("\nCLUSTER\n");
        text.Append(cluster is null ? "  ? (not collected)\n"
            : !cluster.Clustered ? "  not clustered\n"
            : $"  {cluster.Name ?? "?"}: {cluster.Nodes} node(s) ({string.Join(", ", cluster.NodeStates)}); VHDX root on: {cluster.RootCsv ?? "not identified"}\n");

        text.Append("\nAGENT\n");
        text.Append($"  Version:   {input.AgentVersion} (exe {install?.ExeVersion ?? "?"}, MSI {install?.MsiVersion ?? "not found"})\n");
        text.Append(service is null ? "  Service:   ?\n"
            : !service.Installed ? "  Service:   NOT INSTALLED\n"
            : $"  Service:   {service.State}, start {service.StartMode}{(service.ProcessId is > 0 ? $", PID {service.ProcessId}" : "")}; instance mutex {service.Mutex}\n");

        text.Append("\nVHDX ROOT\n");
        text.Append($"  Root:      {input.Root.Path ?? "(not configured)"}: {(input.Root.Available ? "available" : $"UNAVAILABLE ({input.Root.Problem})")}\n");
        text.Append($"  Storage ID: {input.Root.Marker?.StorageId.ToString() ?? "?"}\n");
        if (config is not null)
        {
            text.Append($"  cluster.json: SHA-256 {config.SharedHash ?? "?"}, {(config.SharedValid switch { true => "valid", false => $"INVALID ({config.SharedErrors} error(s))", _ => "not read" })}; rules in effect from {config.Source}\n");
            text.Append($"  Applied here (from _hosts): {config.MyAppliedHash ?? "unknown"}\n");
            text.Append($"  Log levels here: {config.LogLevels}\n");
            text.Append(config.Hosts.Count == 0 ? "  Other hosts: none in _hosts\n" : "  Other hosts:\n");
            foreach (var h in config.Hosts)
            {
                text.Append($"    {h.Name}: {(h.Live ? "live" : "stale")} (heartbeat {SupportText.Utc(h.LastHeartbeatUtc)}), {(h.SameHash ? "same" : h.StillApplying ? "different (a change still applying)" : "DIFFERENT")} config hash, {(h.SameStorageId ? "same" : "DIFFERENT")} storage ID\n");
            }
        }

        text.Append("\nPOOLS\n");
        if (pools is null)
        {
            text.Append("  ? (not collected)\n");
        }
        else
        {
            text.Append($"  {pools.Pools.Count} pool(s); CSV free {SupportText.Size(pools.CsvFreeBytes)}, reserve {SupportText.Size(pools.CsvReserveBytes)}\n");
            foreach (var p in pools.Pools)
            {
                text.Append($"    {p.Name}{(p.Configured ? "" : " (implicit)")}: {(p.Volumes?.ToString(CultureInfo.InvariantCulture) ?? "?")} volume(s), {SupportText.Size(p.VirtualBytes)} virtual, {SupportText.Size(p.FileBytes)} on disk{(p.Problem is { } pp ? $"; usage unknown: {pp}" : "")}\n");
            }
        }

        text.Append("\nKEYS\n");
        text.Append(keys is null ? "  ? (not collected)\n" : keys.Problems.Count == 0 ? "  key files and _keys: no problems (hypervolume/keys.json)\n" : string.Concat(keys.Problems.Select(k => $"  {k}\n")));

        text.Append("\nVMS WITH HYPERVOLUME DISKS\n");
        if (vms is null)
        {
            text.Append("  ? (not collected)\n");
        }
        else
        {
            text.Append(vms.WithVolumes.Count == 0 ? "  none\n" : string.Concat(vms.WithVolumes.Select(v =>
                $"  {v.Name} ({v.State}): {v.ManagedDisks} disk(s) under the root; checkpoints {v.Checkpoints?.ToString(CultureInfo.InvariantCulture) ?? "?"} (type {v.CheckpointType ?? "?"})\n")));
            text.Append($"  ({vms.InScope} VM(s) in scope; {vms.Others} other VM(s) counted only)\n");
        }

        text.Append("\nTHIS HOST'S VIEW\n");
        text.Append(view is null ? "  not collected\n"
            : $"  {view.Volumes.Volumes.Count} volume(s) seen; {view.HeldBy.Leases.Count} lease(s) maintained here, {view.HeldBy.Disks.Count} disk(s) held; {view.Problems.Count} problem(s) (view/problems.txt)\n");

        text.Append("\nCOLLECTORS\n");
        var byStatus = input.Collectors.GroupBy(c => c.Status).ToDictionary(g => g.Key, g => g.Count());
        text.Append($"  {byStatus.GetValueOrDefault(CollectorStatus.Ok)} ok, {byStatus.GetValueOrDefault(CollectorStatus.Skipped)} skipped, {byStatus.GetValueOrDefault(CollectorStatus.Failed)} failed, {byStatus.GetValueOrDefault(CollectorStatus.TimedOut)} timed out\n");
        foreach (var c in input.Collectors.Where(c => c.Status != CollectorStatus.Ok))
        {
            text.Append($"    {c.Name}: {c.Status}{(c.Error is { } e ? $": {ControlChars.Escape(e)}" : "")}\n");
        }

        return text.ToString();
    }

    private static List<string> Problems(SummaryInput input, OsFact? os, ClusterFact? cluster, ServiceFact? service, ConfigFact? config, KeysFact? keys, VmsFact? vms, HostViewResult? view)
    {
        var problems = new List<string>();
        if (!input.Root.Available)
        {
            problems.Add($"the VHDX root is unavailable: {input.Root.Problem}");
        }

        if (service is { Installed: false })
        {
            problems.Add("the agent service isn't installed");
        }
        else if (service is { State: { } state } && !string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add($"the agent service is {state}");
        }

        if (config is not null)
        {
            if (config.SharedValid == false)
            {
                problems.Add($"the shared cluster.json is invalid ({config.SharedErrors} error(s); hypervolume/cluster-validation.txt)");
            }

            problems.AddRange(config.OutOfSync.Select(o => $"cluster settings out of sync: {o}"));
            problems.AddRange(config.StorageIdMismatches.Select(m => $"storage ID mismatch: {m}"));
        }

        if (keys is not null)
        {
            problems.AddRange(keys.Problems.Select(k => $"key: {k}"));
        }

        if (os is { RebootPending.Count: > 0 })
        {
            problems.Add($"a reboot is pending ({string.Join(", ", os.RebootPending)})");
        }

        if (cluster?.Problem is { } clusterProblem)
        {
            problems.Add($"cluster: {clusterProblem}");
        }

        if (vms is not null)
        {
            problems.AddRange(vms.WithVolumes
                .Where(v => v.Checkpoints is > 0 || (v.CheckpointType is { } t && t != "Disabled"))
                .Select(v => $"VM {v.Name} has HyperVolume disks and checkpoints {(v.Checkpoints is > 0 ? $"({v.Checkpoints})" : $"enabled ({v.CheckpointType})")}: disable checkpoints on node VMs"));
        }

        if (view is not null)
        {
            problems.AddRange(view.Problems.Take(MaxViewProblems).Select(p => $"view: {p}"));
            if (view.Problems.Count > MaxViewProblems)
            {
                problems.Add($"view: {view.Problems.Count - MaxViewProblems} more in view/problems.txt");
            }
        }

        problems.AddRange(input.Collectors.Where(c => c.Status is CollectorStatus.Failed or CollectorStatus.TimedOut)
            .Select(c => $"collector {c.Name} {c.Status}{(c.Error is { } e ? $": {e}" : "")}"));
        if (input.ScrubbedKeys > 0)
        {
            problems.Add($"{input.ScrubbedKeys} pool key occurrence(s) were scrubbed from this snapshot: a key was written somewhere it must never be (a bug against 'never log a key'; see manifest.json for which files)");
        }

        problems.AddRange(input.KeyWarnings.Select(w => $"scrubbing: {w}"));
        return problems;
    }

    private static string Attached(ViewVolume row) =>
        row.Attachments is null ? "?" : row.Attachments.Count == 0 ? "-" : string.Join(", ", row.Attachments.Select(a => $"{a.VmName} ({a.VmState}) {a.Controller}:{a.Location}"));

    private static string Join(string? a, string? b) => string.Join(" ", new[] { a, b }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } j ? j : "?";
}
