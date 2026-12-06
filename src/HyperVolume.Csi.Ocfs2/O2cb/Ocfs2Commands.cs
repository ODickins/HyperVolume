using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.O2cb;

/// <summary>
/// The external tools the OCFS2 driver may run (its own list: the existing driver's <c>KnownTools</c> is unchanged).
/// Resolved in the same pinned search path; every one is checked by the image's build-time tool check.
/// </summary>
public static class Ocfs2Tools
{
    public const string MkfsOcfs2 = "mkfs.ocfs2";
    public const string TunefsOcfs2 = "tunefs.ocfs2";
    public const string FsckOcfs2 = "fsck.ocfs2";
    public const string DebugfsOcfs2 = "debugfs.ocfs2";
    public const string O2cb = "o2cb";
    public const string Mount = "mount";
    public const string Umount = "umount";
    public const string Findmnt = "findmnt";
    public const string Blkid = "blkid";
    public const string Wipefs = "wipefs";
    public const string Blockdev = "blockdev";
    public const string Nsenter = "nsenter";

    public static IReadOnlyList<string> All { get; } =
        [MkfsOcfs2, TunefsOcfs2, FsckOcfs2, DebugfsOcfs2, O2cb, Mount, Umount, Findmnt, Blkid, Wipefs, Blockdev, Nsenter];

    /// <summary>The kernel modules loaded on the host (<c>nsenter -t 1 -m -- modprobe</c>).</summary>
    public static IReadOnlyList<string> Modules { get; } = ["ocfs2_stack_o2cb", "ocfs2_dlmfs", "ocfs2"];
}

/// <summary>
/// Argument lists for the ocfs2-tools the driver runs, and parsers for their output (plan 07 D11, o2cb operations).
/// Pure: the root tests run the same arguments against loop devices and check the parsers against real output.
/// </summary>
public static partial class Ocfs2Commands
{
    /// <summary>
    /// The pinned feature list: every feature ocfs2-tools 1.8.8/1.8.9 turn on by default with --global-heartbeat
    /// (<c>mkfs.ocfs2 --dry-run</c> lists sparse extended-slotmap backup-super unwritten inline-data strict-journal-super
    /// metaecc xattr indexed-dirs refcount discontig-bg clusterinfo append-dio), named explicitly, and quotas off, so a
    /// newer mkfs can't change the on-disk format. clusterinfo is required by --global-heartbeat; append-dio needs
    /// kernel 4.6+. strict-journal-super is always on and can't be named (mkfs refuses it: found by the root test).
    /// </summary>
    public const string FsFeatures =
        "backup-super,sparse,extended-slotmap,inline-data,metaecc,xattr,indexed-dirs,refcount,discontig-bg,clusterinfo,unwritten,append-dio,nousrquota,nogrpquota";

    public static readonly TimeSpan MkfsTimeout = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A data volume: 4 KiB blocks and clusters, 64 MiB journals, one slot per node that may mount it. Never <c>-F</c>.</summary>
    public static IReadOnlyList<string> MkfsData(string device, int slots, string clusterName, string uuid, string label) =>
    [
        "-b", "4K", "-C", "4K", "-J", "size=64M", "-N", slots.ToString(CultureInfo.InvariantCulture), "-L", label, "-U", uuid,
        "--cluster-stack=o2cb", $"--cluster-name={clusterName}", "--global-heartbeat", $"--fs-features={FsFeatures}", device,
    ];

    /// <summary>The heartbeat volume (plan 07 D11): one slot, label o2hb, global heartbeat. Never <c>-F</c>.</summary>
    public static IReadOnlyList<string> MkfsHeartbeat(string device, string clusterName, string uuid) =>
    [
        "-b", "4K", "-C", "4K", "-N", "1", "-L", "o2hb", "-U", uuid, "--cluster-stack=o2cb", $"--cluster-name={clusterName}", "--global-heartbeat", device,
    ];

    /// <summary><c>mount -t ocfs2 -o &lt;allowed&gt;,errors=remount-ro,heartbeat=global</c>.</summary>
    public static IReadOnlyList<string> MountData(string device, string target, string options) => ["-t", "ocfs2", "-o", options, device, target];

    /// <summary>Online grow to the device size (every mounting node must see the larger device first).</summary>
    public static IReadOnlyList<string> TunefsGrow(string device) => ["-S", device];

    public static IReadOnlyList<string> Debugfs(string device, string command) => ["-R", command, device];

    public static IReadOnlyList<string> WipeAll(string device) => ["-a", device];

    public static IReadOnlyList<string> Blkid(string device) => ["-p", "-o", "export", device];

    public static IReadOnlyList<string> HostModprobe(string module) => ["-t", "1", "-m", "--", "modprobe", "-q", module];

    public static IReadOnlyList<string> HostSystemctl(params string[] arguments) => ["-t", "1", "-m", "--", "systemctl", .. arguments];

    /// <summary>The superblock's size in bytes (<c>Clusters</c> × 2^<c>Cluster Size Bits</c> from <c>stats</c>), or null.</summary>
    public static long? ParseFilesystemSize(string statsOutput)
    {
        var bits = ClusterBits().Match(statsOutput);
        var clusters = Clusters().Match(statsOutput);
        if (!bits.Success || !clusters.Success
            || !int.TryParse(bits.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var b)
            || !long.TryParse(clusters.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var c))
        {
            return null;
        }

        return c << b;
    }

    /// <summary>The superblock's <c>Max Node Slots</c>, or null.</summary>
    public static int? ParseMaxSlots(string statsOutput)
    {
        var match = MaxSlots().Match(statsOutput);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>The node numbers holding a slot (<c>slotmap</c>: rows <c>&lt;slot&gt; &lt;node&gt;</c>).</summary>
    public static IReadOnlyList<int>? ParseSlotmap(string output)
    {
        if (!output.Contains("Slot#", StringComparison.Ordinal))
        {
            return null;
        }

        var nodes = new List<int>();
        foreach (Match row in SlotRow().Matches(output))
        {
            nodes.Add(int.Parse(row.Groups[2].Value, CultureInfo.InvariantCulture));
        }

        return nodes;
    }

    /// <summary>
    /// The heartbeat region (<c>hb</c>): per node number, its sequence; slots with a zero sequence and generation are
    /// empty and left out. Rows look like <c>  3: 3 000000005a8d1f3b 2b2f3e0f19e2c1f5 0x6f0b2c5e</c>.
    /// </summary>
    public static IReadOnlyDictionary<int, ulong>? ParseHeartbeat(string output)
    {
        if (!output.Contains("node:", StringComparison.Ordinal) && !output.Contains("seq", StringComparison.Ordinal))
        {
            return null;
        }

        var slots = new Dictionary<int, ulong>();
        foreach (Match row in HeartbeatRow().Matches(output))
        {
            var node = int.Parse(row.Groups[2].Value, CultureInfo.InvariantCulture);
            var seq = ulong.Parse(row.Groups[3].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var generation = ulong.Parse(row.Groups[4].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (seq != 0 || generation != 0)
            {
                slots[node] = seq;
            }
        }

        return slots;
    }

    /// <summary>Renders <c>/etc/ocfs2/cluster.conf</c> from the record, with the global heartbeat stanza (plan 07 D11).</summary>
    public static string RenderClusterConf(SharedClusterRecord record)
    {
        var text = new StringBuilder();
        text.Append("cluster:\n");
        text.Append("\tname = ").Append(record.ClusterName).Append('\n');
        text.Append("\theartbeat_mode = global\n");
        text.Append("\tnode_count = ").Append(record.Nodes.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var node in record.Nodes.OrderBy(n => n.Number))
        {
            text.Append("\nnode:\n");
            text.Append("\tcluster = ").Append(record.ClusterName).Append('\n');
            text.Append("\tnumber = ").Append(node.Number.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("\tip_port = ").Append(record.Port.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("\tip_address = ").Append(node.Ip).Append('\n');
            text.Append("\tname = ").Append(node.Hostname).Append('\n');
        }

        if (record.HeartbeatRegionUuid is { } uuid)
        {
            text.Append("\nheartbeat:\n");
            text.Append("\tcluster = ").Append(record.ClusterName).Append('\n');
            text.Append("\tregion = ").Append(Rules.AdoptRules.RegionName(uuid)).Append('\n');
        }

        return text.ToString();
    }

    [GeneratedRegex(@"Cluster Size Bits:\s*(\d+)")]
    private static partial Regex ClusterBits();

    [GeneratedRegex(@"\bClusters:\s*(\d+)")]
    private static partial Regex Clusters();

    [GeneratedRegex(@"Max Node Slots:\s*(\d+)")]
    private static partial Regex MaxSlots();

    [GeneratedRegex(@"^\s*(\d+)\s+(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex SlotRow();

    [GeneratedRegex(@"^\s*(\d+):\s+(\d+)\s+([0-9a-fA-F]+)\s+([0-9a-fA-F]+)", RegexOptions.Multiline)]
    private static partial Regex HeartbeatRow();
}

/// <summary>
/// The shutdown unit and leave script the OCFS2 driver installs on the host (plan 07 D11, Shutdown unit). The script is
/// POSIX sh with coreutils/util-linux only. It never signals PID 1, its own process, or (in its second pass) any process
/// in the host's mount namespace.
/// </summary>
public static class LeaveScript
{
    public const string ScriptPath = "/opt/hypervolume/ocfs2-leave.sh";
    public const string UnitName = "hypervolume-ocfs2-leave.service";
    public const string UnitPath = "/etc/systemd/system/" + UnitName;

    public static string Unit() =>
        "# Installed by the HyperVolume OCFS2 driver (ocfs2.hypervolume.io). On host shutdown it unmounts every OCFS2\n" +
        "# volume and stops this node's OCFS2 heartbeat after kubelet and the container runtime have stopped, so peers\n" +
        "# don't wait out the dead threshold. A no-op without OCFS2 mounts. Removed when the node leaves the cluster.\n" +
        "[Unit]\n" +
        "Description=HyperVolume OCFS2: leave the cluster cleanly at shutdown\n" +
        "After=network-online.target\n" +
        "Wants=network-online.target\n" +
        "Before=kubepods.slice kubelet.service containerd.service k3s.service k3s-agent.service\n" +
        "\n" +
        "[Service]\n" +
        "Type=oneshot\n" +
        "RemainAfterExit=yes\n" +
        "ExecStart=/bin/true\n" +
        $"ExecStop={ScriptPath}\n" +
        "TimeoutStopSec=120\n" +
        "\n" +
        "[Install]\n" +
        "WantedBy=multi-user.target\n";

    public static string Script() => """
        #!/bin/sh
        # HyperVolume OCFS2 leave script (installed by ocfs2.hypervolume.io; runs as the ExecStop of
        # hypervolume-ocfs2-leave.service). For each OCFS2 mount: stop the processes using it and unmount it; then stop
        # processes in other mount namespaces that still hold an OCFS2 mount; then, only if every unmount worked, stop
        # this node's OCFS2 heartbeat through configfs. Never signals PID 1 or itself; the second pass never signals a
        # process in the host's mount namespace. POSIX sh, coreutils and util-linux only.
        set -u
        PATH=/usr/sbin:/usr/bin:/sbin:/bin
        LC_ALL=C
        export PATH LC_ALL
        self=$$
        hostns=$(readlink /proc/1/ns/mnt)
        failed=0
        work=$(mktemp -d) || exit 1
        trap 'rm -rf "$work"' EXIT

        # OCFS2 mount points, one per line, unescaped (findmnt's list output, not -r: a space stays a space).
        ocfs2_mounts() {
            findmnt -ln -t ocfs2 -o TARGET > "$work/mounts" 2>/dev/null || : > "$work/mounts"
        }

        # The PIDs whose cwd, root, open files or mapped files are under $1: one ls per kind of link for every process
        # (bounded by timeout), and the maps read without forking.
        users_of() {
            m=$1
            timeout 30 ls -l --time-style=+%s /proc/[0-9]*/cwd /proc/[0-9]*/root 2>/dev/null |
                while read -r _perm _links _owner _group _size _time path _arrow target; do
                    case "$target" in "$m"|"$m"/*) p=${path#/proc/}; echo "${p%%/*}" ;; esac
                done
            timeout 30 ls -l --time-style=+%s /proc/[0-9]*/fd 2>/dev/null |
                while read -r first _links _owner _group _size _time _name _arrow target; do
                    case "$first" in /proc/*/fd:) owner=${first#/proc/}; owner=${owner%%/*}; continue ;; esac
                    case "$target" in "$m"|"$m"/*) echo "$owner" ;; esac
                done
            for p in /proc/[0-9]*; do
                [ -r "$p/maps" ] || continue
                while read -r _a _b _c _d _e path; do
                    case "$path" in "$m"|"$m"/*) echo "${p#/proc/}"; break ;; esac
                done < "$p/maps" 2>/dev/null
            done
        }

        signal_users() {
            # $1 = signal, $2 = mount point.
            for pid in $(users_of "$2" | sort -u); do
                [ "$pid" = 1 ] && continue
                [ "$pid" = "$self" ] && continue
                kill "-$1" "$pid" 2>/dev/null
            done
        }

        ocfs2_mounts
        while IFS= read -r m; do
            [ -n "$m" ] || continue
            signal_users TERM "$m"
            sleep 5
            signal_users KILL "$m"
            sleep 1
            umount "$m" || failed=1
        done < "$work/mounts"

        # Second pass: processes whose own mount namespace still holds an OCFS2 mount (containers).
        signal_other_namespaces() {
            for p in /proc/[0-9]*; do
                pid=${p#/proc/}
                [ "$pid" = 1 ] && continue
                [ "$pid" = "$self" ] && continue
                ns=$(readlink "$p/ns/mnt" 2>/dev/null) || continue
                [ "$ns" = "$hostns" ] && continue
                if [ -n "$(findmnt -rn -t ocfs2 -N "$pid" -o TARGET 2>/dev/null)" ]; then
                    kill "-$1" "$pid" 2>/dev/null
                fi
            done
        }

        signal_other_namespaces TERM
        sleep 5
        signal_other_namespaces KILL
        sleep 1

        ocfs2_mounts
        while IFS= read -r m; do
            [ -n "$m" ] || continue
            umount "$m" || failed=1
        done < "$work/mounts"

        if [ "$failed" -ne 0 ]; then
            echo "hypervolume-ocfs2-leave: an OCFS2 volume couldn't be unmounted; the heartbeat keeps running" >&2
            exit 1
        fi

        for region in /sys/kernel/config/cluster/*/heartbeat/*/; do
            [ -d "$region" ] || continue
            rmdir "$region" || echo "hypervolume-ocfs2-leave: couldn't stop heartbeat region $region" >&2
        done
        exit 0
        """ + "\n";
}
