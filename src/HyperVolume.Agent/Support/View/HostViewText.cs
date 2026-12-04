using System.Text;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Support.View;

/// <summary>
/// The host view's text files, rendered from its documents (no reads): <c>volumes.txt</c> (one line per volume, built
/// to be searched across every host's snapshot), <c>held-by-this-host.txt</c> and <c>problems.txt</c>.
/// </summary>
public static class HostViewText
{
    public static readonly IReadOnlyList<string> VolumeHeaders = ["POOL", "NAME", "VHDX", "VIRTUAL", "FILE", "LEASE", "ATTACHED HERE", "CHAIN", "VERDICT"];

    /// <summary><c>view\volumes.txt</c>.</summary>
    public static string Volumes(VolumesDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var now = document.ObservedAtUtc;
        var text = new StringBuilder();
        text.Append($"# Volumes as {document.Host} saw them at {SupportText.Utc(now)}")
            .Append(document.ListedAtUtc is { } listed ? $" (VMs listed at {SupportText.Utc(listed)})" : $" (VMs NOT listed: {document.ListingProblem})")
            .Append(document.Complete ? "" : " -- INCOMPLETE: the view ran out of time; the rows below are the ones read")
            .Append(".\n");
        text.Append("# VHDX: yes, NO (confirmed not there) or ? (can't tell: the stat failed). Times are UTC. Search: Select-String <name> */view/volumes.txt\n");
        text.Append(SupportText.Table(VolumeHeaders, document.Volumes.Select(v => (IReadOnlyList<string>)
        [
            v.Pool,
            v.Name,
            v.Vhdx.Stat switch { ViewStat.Yes => "yes", ViewStat.No => "NO", _ => "?" },
            v.Vhdx.VirtualSizeBytes is { } size ? SupportText.Size(size) : v.Vhdx.Stat == ViewStat.Yes && v.Vhdx.InfoProblem is not null ? "?" : "-",
            v.Vhdx.SizeBytes is { } file ? SupportText.Size(file) : "-",
            Lease(v.Lease, now),
            v.Attachments is null ? "?" : v.Attachments.Count == 0 ? "-" : string.Join(", ", v.Attachments.Select(a =>
                $"{a.VmName} ({a.VmState}) {a.Controller}:{a.Location}{(a.ThroughChain ? " via chain" : "")}")),
            v.Vhdx.Stat == ViewStat.Unknown ? "?" : v.Chain.Children.Count > 0 || v.Chain.AttachedThrough ? $"yes ({v.Chain.Children.Count})" : v.Vhdx.Stat == ViewStat.No ? "-" : "no",
            v.VerdictText,
        ])));

        var untraced = document.CheckpointFiles.Where(c => c.Volume is null).ToList();
        if (untraced.Count > 0)
        {
            text.Append("\n# Checkpoint files not traced to a volume\n");
            text.Append(SupportText.Table(["POOL", "FILE", "SIZE", "LAST WRITE"], untraced.Select(c => (IReadOnlyList<string>)
                [c.Pool, c.FileName, SupportText.Size(c.SizeBytes), c.LastWriteUtc is { } w ? SupportText.Utc(w) : "-"])));
        }

        return text.ToString();
    }

    /// <summary>The LEASE column: <c>live vm@HOST until 10:42:13Z</c>, <c>expired vm@HOST 09:58:02Z</c>, <c>corrupt …</c>, <c>-</c>, <c>?</c>.</summary>
    public static string Lease(ViewLease lease, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return lease.State switch
        {
            ViewLeaseState.Live when lease.Pinned => $"pinned {lease.OwnerVmName}@{lease.HostName} (expires never)",
            ViewLeaseState.Live => $"live {lease.OwnerVmName}@{lease.HostName} until {SupportText.Near(lease.ExpiresUtc!.Value, now)}",
            ViewLeaseState.Expired => $"expired {lease.OwnerVmName}@{lease.HostName} {SupportText.Near(lease.ExpiresUtc!.Value, now)}",
            ViewLeaseState.Corrupt => $"corrupt (held until {SupportText.Near(lease.HeldUntilUtc!.Value, now)})",
            ViewLeaseState.Locked => "? (locked)",
            ViewLeaseState.None => "-",
            _ => "?",
        };
    }

    /// <summary><c>view\held-by-this-host.txt</c>: totals first (a healthy host reads as one line), then the two tables.</summary>
    public static string HeldBy(HeldByDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var now = document.ObservedAtUtc;
        var text = new StringBuilder();
        var problems = document.LeaseProblems + document.DiskProblems;
        text.Append($"HELD BY {document.Host} at {SupportText.Utc(now)}: {document.Leases.Count} lease(s) maintained")
            .Append(document.LeaseProblems > 0 ? $" ({document.LeaseProblems} problem(s))" : "")
            .Append($", {document.Disks.Count} disk(s) held")
            .Append(document.DiskProblems > 0 ? $" ({document.DiskProblems} problem(s))" : "")
            .Append(problems == 0 ? ", no problems.\n" : ".\n");
        if (document.ServiceState is { } state && !string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
        {
            text.Append($"The {AgentInfo.ServiceName} service is {state}: nothing renews these leases until it runs again, so stale renewals below are expected.\n");
        }
        else if (document.ServiceState is null)
        {
            text.Append($"The {AgentInfo.ServiceName} service's state is unknown (see agent/service.json).\n");
        }

        if (document.HyperVUnavailableSinceUtc is { } since)
        {
            text.Append($"Hyper-V isn't answering the agent since {SupportText.Utc(since)}: it only holds the leases it last saw (hold-only) and changes nothing.\n");
        }

        if (document.ListingProblem is { } listing)
        {
            text.Append($"This host's VMs couldn't be listed ({listing}): which VM has which disk is unknown.\n");
        }

        text.Append($"\nLEASES THIS HOST MAINTAINS (lease hostName = {document.Host}, or owner VM is a VM on this host)\n");
        text.Append(document.Leases.Count == 0 ? "(none)\n" : SupportText.Table(
            ["POOL", "NAME", "VM (STATE)", "RENEWED", "AGE", "EXPIRES", "STATUS", "DISK ATTACHED TO VM?", ""],
            document.Leases.Select(l => (IReadOnlyList<string>)
            [
                l.Pool,
                l.Name,
                $"{l.VmName} ({l.VmState ?? "not here"})",
                l.RenewedUtc is { } r ? SupportText.Near(r, now) : "-",
                l.AgeSeconds is { } age ? SupportText.Age(TimeSpan.FromSeconds(age)) : "-",
                l.ExpiresUtc is { } e ? (e >= Leases.Lease.PinnedExpiry ? "never (pinned)" : SupportText.Near(e, now)) : "-",
                l.Status,
                l.DiskAttached is { } at ? $"yes {at}{(l.ThroughChain ? " via chain" : "")}" : l.VmState is null ? "-" : "no",
                l.Hint ?? "",
            ])));

        text.Append("\nDISKS HELD BY THIS HOST'S VMs (managed disks attached, any pool)\n");
        text.Append(document.Disks.Count == 0 ? "(none)\n" : SupportText.Table(
            ["VM (STATE)", "CTRL:LUN", "POOL", "NAME", "FILE", "LEASE"],
            document.Disks.Select(d => (IReadOnlyList<string>)
                [$"{d.VmName} ({d.VmState})", $"{d.Controller}:{d.Location}", d.Pool, d.Name, d.FileName, d.Lease])));
        return text.ToString();
    }

    /// <summary><c>view\problems.txt</c>: what the view found, one line each.</summary>
    public static string Problems(string host, DateTimeOffset now, IReadOnlyList<string> problems)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var text = new StringBuilder($"# Problems {host}'s view of the VHDX root found at {SupportText.Utc(now)}: {problems.Count}\n");
        if (problems.Count == 0)
        {
            text.Append("No problems found.\n");
        }

        foreach (var problem in problems)
        {
            text.Append("- ").Append(ControlChars.Escape(problem)).Append('\n');
        }

        return text.ToString();
    }
}
