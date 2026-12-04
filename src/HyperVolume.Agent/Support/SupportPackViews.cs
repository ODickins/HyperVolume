using System.Text;
using HyperVolume.Agent.Support.View;

namespace HyperVolume.Agent.Support;

/// <summary>One host's view, as read back from its snapshot (<c>view\volumes.json</c>, <c>view\held-by-this-host.json</c>).</summary>
public sealed record HostSnapshotView(string Host, string Snapshot, VolumesDocument? Volumes, HeldByDocument? HeldBy);

/// <summary>
/// The pack's cross-host files, rendered from the hosts' own views (no new reads): <c>cross-host.txt</c> (every volume
/// any host saw, one row per host, disagreements flagged; amendment 11) and <c>held-by-host.txt</c> (every host's
/// "leases maintained" table merged).
/// </summary>
public static class SupportPackViews
{
    /// <summary>Two snapshots this close together can be compared (amendment 11).</summary>
    public static readonly TimeSpan ComparableWithin = TimeSpan.FromMinutes(2);

    public static string CrossHost(IReadOnlyList<HostSnapshotView> views)
    {
        ArgumentNullException.ThrowIfNull(views);
        var withVolumes = views.Where(v => v.Volumes is not null).ToList();
        var text = new StringBuilder();
        text.Append("# Every volume any host saw, one row per host, as each host read it. Start here for \"pod can't mount pvc-X\".\n");
        text.Append($"# DISAGREE: the hosts' snapshots were taken within {ComparableWithin.TotalMinutes:0} minutes of each other, yet they saw different things:\n");
        text.Append("#   one sees the .vhdx and another doesn't (and the file didn't change in between); a different lease owner at the same generation,\n");
        text.Append("#   or a lower generation read by the later snapshot (a lease can't go back); attached on two hosts.\n");
        text.Append("# 'changed between snapshots': they differ in a way time explains (snapshots too far apart, the file changed, or a lease handed\n");
        text.Append("#   over to a new owner at a higher generation, as normal), so it isn't called a disagreement.\n");
        foreach (var view in views)
        {
            text.Append(view.Volumes is { } doc
                ? $"# {view.Host}: snapshot {view.Snapshot}, observed {SupportText.Utc(doc.ObservedAtUtc)}{(doc.Complete ? "" : " (INCOMPLETE view)")}\n"
                : $"# {view.Host}: snapshot {view.Snapshot} has no view (the VHDX root wasn't available, or the view collector failed)\n");
        }

        var keys = withVolumes.SelectMany(v => v.Volumes!.Volumes.Select(r => (r.Pool, r.Name))).Distinct().OrderBy(k => k.Pool, StringComparer.Ordinal).ThenBy(k => k.Name, StringComparer.Ordinal).ToList();
        var rows = new List<IReadOnlyList<string>>();
        var flags = new List<string>();
        foreach (var (pool, name) in keys)
        {
            var seen = withVolumes.Select(v => (View: v, Row: v.Volumes!.Volumes.FirstOrDefault(r => r.Pool == pool && r.Name == name))).ToList();
            foreach (var flag in Disagreements(pool, name, seen))
            {
                flags.Add(flag);
            }

            foreach (var (view, row) in seen)
            {
                rows.Add(
                [
                    $"{pool}/{name}",
                    view.Host,
                    SupportText.Utc(view.Volumes!.ObservedAtUtc),
                    row is null ? view.Volumes.CouldSeeAbsence(pool) ? "(not seen)" : "? (folder not listed)" : row.Vhdx.Stat == ViewStat.No ? "NO" : row.Vhdx.Stat,
                    row is null ? "-" : LeaseText(row.Lease),
                    row?.Attachments is null ? row is null ? "-" : "?" : row.Attachments.Count == 0 ? "-" : string.Join(", ", row.Attachments.Select(a => $"{a.VmName} ({a.VmState}) {a.Controller}:{a.Location}")),
                    row?.VerdictText ?? "-",
                ]);
            }
        }

        text.Append($"\nDISAGREEMENTS ({flags.Count(f => f.Contains("DISAGREE", StringComparison.Ordinal))}) AND CHANGES BETWEEN SNAPSHOTS ({flags.Count(f => f.Contains("changed between snapshots", StringComparison.Ordinal))})\n");
        text.Append(flags.Count == 0 ? "none\n" : string.Concat(flags.Select(f => f + "\n")));
        text.Append('\n');
        text.Append(keys.Count == 0 ? "No volumes in any host's view.\n" : SupportText.Table(["VOLUME", "HOST", "OBSERVED", "VHDX", "LEASE (AS READ)", "ATTACHED THERE", "VERDICT THERE"], rows));
        return text.ToString();
    }

    /// <summary>The flags for one volume across hosts (amendment 11's time rule).</summary>
    internal static IEnumerable<string> Disagreements(string pool, string name, IReadOnlyList<(HostSnapshotView View, ViewVolume? Row)> seen)
    {
        var key = $"{pool}/{name}";
        for (var i = 0; i < seen.Count; i++)
        {
            for (var j = i + 1; j < seen.Count; j++)
            {
                var (a, ra) = seen[i];
                var (b, rb) = seen[j];
                var oa = a.Volumes!.ObservedAtUtc;
                var ob = b.Volumes!.ObservedAtUtc;
                var close = (oa - ob).Duration() <= ComparableWithin;
                var earliest = oa < ob ? oa : ob;

                // Existence: one host has the .vhdx, the other confirmed it isn't there (or its complete view lacks it).
                var aHas = ra?.Vhdx.Stat == ViewStat.Yes;
                var bHas = rb?.Vhdx.Stat == ViewStat.Yes;
                // No row is "not there" only when that host listed the root and the pool folder completely (C2).
                var aNo = ra is null ? a.Volumes.Complete && a.Volumes.CouldSeeAbsence(pool) : ra.Vhdx.Stat == ViewStat.No;
                var bNo = rb is null ? b.Volumes.Complete && b.Volumes.CouldSeeAbsence(pool) : rb.Vhdx.Stat == ViewStat.No;
                if ((aHas && bNo) || (bHas && aNo))
                {
                    var (has, hasRow, lacks) = aHas ? (a.Host, ra!, b.Host) : (b.Host, rb!, a.Host);
                    var unchanged = hasRow.Vhdx.LastWriteUtc is { } written && written < earliest;
                    yield return Flag(close && unchanged, key, $"{has} sees the .vhdx, {lacks} doesn't");
                }

                // Lease (C12): a live lease is rewritten every RenewInterval, so write times say little. Compare who owns it: a
                // different owner within the window is a disagreement; the same owner at another generation was re-acquired
                // between the snapshots; the same owner and generation is just renewal (nothing to say).
                if (ra?.Lease is { OwnerVmId: { } ownerA, Generation: { } genA } la && rb?.Lease is { OwnerVmId: { } ownerB, Generation: { } genB } lb)
                {
                    var read = $"{a.Host} read lease {la.OwnerVmName}@{la.HostName} generation {genA}, {b.Host} read {lb.OwnerVmName}@{lb.HostName} generation {genB}";
                    if (ownerA != ownerB)
                    {
                        // A hand-over raises the generation; the later snapshot seeing the higher one is normal (5). Equal
                        // generations with different owners, or the later snapshot seeing a lower one, can't both be right.
                        var aLater = oa > ob;
                        var backwards = genA != genB && (oa == ob || (aLater ? genA < genB : genB < genA));
                        var conflict = genA == genB || backwards;
                        yield return Flag(close && conflict, key, read + (conflict ? " (different owner)" : " (handed over to a new owner)"));
                    }
                    else if (genA != genB)
                    {
                        yield return Flag(false, key, read + " (same owner, re-acquired)");
                    }
                }

                // Attached on two hosts at once.
                if (ra?.Attachments is { Count: > 0 } aa && rb?.Attachments is { Count: > 0 } ab)
                {
                    yield return Flag(close, key, $"attached on both {a.Host} ({aa[0].VmName}) and {b.Host} ({ab[0].VmName})");
                }
            }
        }
    }

    private static string Flag(bool disagree, string key, string what) =>
        disagree ? $"{key}: <- DISAGREE: {what}" : $"{key}: changed between snapshots: {what}";

    private static string LeaseText(ViewLease lease) => lease.State switch
    {
        ViewLeaseState.Live or ViewLeaseState.Expired => $"{lease.State} {lease.OwnerVmName}@{lease.HostName} gen {lease.Generation}",
        ViewLeaseState.None => "-",
        ViewLeaseState.Corrupt => "corrupt",
        ViewLeaseState.Locked => "? (locked)",
        _ => "?",
    };

    /// <summary><c>held-by-host.txt</c>: every host's totals, then all "leases maintained" rows merged (by volume, then host).</summary>
    public static string HeldByHost(IReadOnlyList<HostSnapshotView> views)
    {
        ArgumentNullException.ThrowIfNull(views);
        var text = new StringBuilder("# For any volume: which host holds its lease and whether that host is renewing it. Ages are as of each host's snapshot.\n");
        foreach (var view in views)
        {
            text.Append(view.HeldBy is { } held
                ? $"# {view.Host}: {held.Leases.Count} lease(s) maintained ({held.LeaseProblems} problem(s)), {held.Disks.Count} disk(s) held ({held.DiskProblems} problem(s)); observed {SupportText.Utc(held.ObservedAtUtc)}{(held.ServiceState is { } s && s != "Running" ? $"; service {s}" : "")}\n"
                : $"# {view.Host}: no held-by-this-host view in snapshot {view.Snapshot}\n");
        }

        var rows = views
            .Where(v => v.HeldBy is not null)
            .SelectMany(v => v.HeldBy!.Leases.Select(l => (Host: v.Host, Now: v.HeldBy.ObservedAtUtc, Lease: l)))
            .OrderBy(r => r.Lease.Pool, StringComparer.Ordinal).ThenBy(r => r.Lease.Name, StringComparer.Ordinal).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .Select(r => (IReadOnlyList<string>)
            [
                r.Lease.Pool,
                r.Lease.Name,
                r.Host,
                $"{r.Lease.VmName} ({r.Lease.VmState ?? "not here"})",
                r.Lease.RenewedUtc is { } renewed ? SupportText.Near(renewed, r.Now) : "-",
                r.Lease.AgeSeconds is { } age ? SupportText.Age(TimeSpan.FromSeconds(age)) : "-",
                r.Lease.ExpiresUtc is { } expires ? SupportText.Near(expires, r.Now) : "-",
                r.Lease.Status,
                r.Lease.DiskAttached is { } at ? $"yes {at}" : r.Lease.VmState is null ? "-" : "no",
            ])
            .ToList();
        text.Append('\n');
        text.Append(rows.Count == 0 ? "No host maintains a lease.\n" : SupportText.Table(["POOL", "NAME", "HOST", "VM (STATE)", "RENEWED", "AGE", "EXPIRES", "STATUS", "DISK ATTACHED?"], rows));
        return text.ToString();
    }
}
