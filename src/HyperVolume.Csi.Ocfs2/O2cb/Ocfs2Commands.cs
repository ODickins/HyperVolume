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

    /// <summary>The block size every data volume is made with (<see cref="MkfsData"/>: <c>-b 4K</c>).</summary>
    public const int DataBlockSize = 4096;

    /// <summary>
    /// Online grow to exactly <paramref name="sizeBytes"/> (every mounting node must see at least that first), never to
    /// whatever the device has grown to meanwhile: <c>tunefs.ocfs2 -S &lt;device&gt; &lt;blocks&gt;</c>. The new size is a
    /// count of filesystem blocks (verified with 1.8.8: a K/M/G suffix multiplies the block count, it isn't bytes), so it
    /// is given as a plain number of 4 KiB blocks.
    /// </summary>
    public static IReadOnlyList<string> TunefsGrow(string device, long sizeBytes)
    {
        if (sizeBytes <= 0 || sizeBytes % DataBlockSize != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), sizeBytes, "The size must be a positive whole number of 4 KiB blocks.");
        }

        return ["-S", device, (sizeBytes / DataBlockSize).ToString(CultureInfo.InvariantCulture)];
    }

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
        $"TimeoutStopSec={TimeoutStopSec}\n" +
        "\n" +
        "[Install]\n" +
        "WantedBy=multi-user.target\n";

    /// <summary>
    /// The script, for the cluster <paramref name="clusterName"/> (it stops only that cluster's heartbeat regions, never a
    /// foreign one). Best effort in time: eight bounded scans of at most <see cref="ScanTimeoutSec"/> s each (per pass: the
    /// users or holders before TERM and again before KILL), 12 s of grace sleeps, at most 10 s per umount attempt, and an
    /// overall deadline (<see cref="DeadlineSec"/>) after which it starts nothing new but the final check; systemd kills it
    /// at <see cref="TimeoutStopSec"/>. Not a hard bound: every pod bind mount of a volume is a mount too, and a umount
    /// stuck in uninterruptible sleep (D state) can't be killed by <c>timeout</c>.
    /// </summary>
    public static string Script(string clusterName)
    {
        if (string.IsNullOrEmpty(clusterName) || clusterName.Length > 16 || !clusterName.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new ArgumentException("The cluster name must be 1-16 characters of [A-Za-z0-9_-].", nameof(clusterName));
        }

        return ScriptTemplate.Replace("@CLUSTER@", clusterName, StringComparison.Ordinal);
    }

    /// <summary>The longest one scan (a link listing or the maps read) may take.</summary>
    public const int ScanTimeoutSec = 15;

    /// <summary>The script's bound without the umounts: eight scans and 12 s of grace sleeps.</summary>
    public const int FixedBoundSec = (8 * ScanTimeoutSec) + 12;

    /// <summary>The unit's stop timeout: systemd kills the script then.</summary>
    public const int TimeoutStopSec = 300;

    /// <summary>The script's own deadline: past it, only the final mount check and (if clean) the region rmdir run.</summary>
    public const int DeadlineSec = 270;

    private const string ScriptTemplate = """
        #!/bin/sh
        # HyperVolume OCFS2 leave script (installed by ocfs2.hypervolume.io for cluster @CLUSTER@; runs as the ExecStop of
        # hypervolume-ocfs2-leave.service). Stops the processes using any OCFS2 mount and unmounts them; then stops the
        # container processes (kubepods, containerd, CRI-O, Docker cgroups) in other mount namespaces that still hold an
        # OCFS2 mount; then, only if no OCFS2 mount is left, stops cluster @CLUSTER@'s heartbeat regions through configfs.
        # Each KILL goes only to processes found again after the TERM grace. Never signals PID 1 or itself; the second pass
        # never signals a process in the host's mount namespace. POSIX sh, coreutils and util-linux only. Best effort in
        # time: past a 270 s deadline it starts nothing but the final check (systemd kills it at 300 s).
        set -u
        PATH=/usr/sbin:/usr/bin:/sbin:/bin
        LC_ALL=C
        export PATH LC_ALL
        self=$$
        deadline=$(( $(date +%s) + 270 ))
        time_left() {
            [ "$(date +%s)" -lt "$deadline" ]
        }
        hostns=$(readlink /proc/1/ns/mnt)
        nl='
        '
        work=$(mktemp -d) || exit 1
        trap 'rm -rf "$work"' EXIT

        # OCFS2 mount points, one per line, unescaped (findmnt's list output, not -r: a space stays a space).
        mounts() {
            findmnt -ln -t ocfs2 -o TARGET 2>/dev/null
        }

        under_any() {
            # $1 = a path; true when it is one of the mount points in $all or under one.
            old_ifs=$IFS; IFS=$nl
            for m in $all; do
                case "$1" in "$m"|"$m"/*) IFS=$old_ifs; return 0 ;; esac
            done
            IFS=$old_ifs
            return 1
        }

        # The maps scan, run under timeout in its own shell ($1 = the mount points, one per line).
        maps_scan='
        nl="
        "
        all=$1
        under() {
            old_ifs=$IFS; IFS=$nl
            for m in $all; do
                case "$1" in "$m"|"$m"/*) IFS=$old_ifs; return 0 ;; esac
            done
            IFS=$old_ifs
            return 1
        }
        for p in /proc/[0-9]*; do
            [ -r "$p/maps" ] || continue
            ( while read -r _a _b _c _d _e path; do
                  if under "$path"; then echo "${p#/proc/}"; exit 0; fi
              done < "$p/maps" ) 2>/dev/null
        done
        '

        # Every PID whose cwd, root, open files or mapped files are under any OCFS2 mount: one bounded scan per kind of
        # link for all processes and all mounts at once.
        users() {
            timeout 15 ls -l --time-style=+%s /proc/[0-9]*/cwd /proc/[0-9]*/root 2>/dev/null |
                while read -r _perm _links _owner _group _size _time path _arrow target; do
                    if under_any "$target"; then p=${path#/proc/}; echo "${p%%/*}"; fi
                done
            timeout 15 ls -l --time-style=+%s /proc/[0-9]*/fd 2>/dev/null |
                while read -r first _links _owner _group _size _time _name _arrow target; do
                    case "$first" in /proc/*/fd:) owner=${first#/proc/}; owner=${owner%%/*}; continue ;; esac
                    if under_any "$target"; then echo "$owner"; fi
                done
            timeout 15 sh -c "$maps_scan" maps-scan "$all" 2>/dev/null
        }

        # A container process: its cgroup is a pod's or a container runtime's.
        in_container() {
            [ -r "/proc/$1/cgroup" ] || return 1
            c=$( { while read -r line; do
                    case "$line" in *kubepods*|*containerd*|*crio*|*docker*|*libpod*) echo y; break ;; esac
                done; } < "/proc/$1/cgroup" 2>/dev/null )
            [ -n "$c" ]
        }

        # Every container PID in another mount namespace that still holds an OCFS2 mount: one bounded listing of every
        # process's namespace, then one mountinfo read per namespace (a namespace counts as read only once a read worked).
        other_namespace_holders() {
            timeout 15 ls -l --time-style=+%s /proc/[0-9]*/ns/mnt 2>/dev/null |
                while read -r _perm _links _owner _group _size _time path _arrow ns; do
                    [ "$ns" = "$hostns" ] && continue
                    p=${path#/proc/}; p=${p%%/*}
                    echo "$ns $p"
                done | sort -k1,1 > "$work/ns"
            seen=""
            held=""
            while read -r ns p; do
                in_container "$p" || continue
                case "$seen" in *" $ns "*)
                    case "$held" in *" $ns "*) echo "$p" ;; esac
                    continue ;;
                esac
                r=$( { h=""
                    while read -r line; do
                        case "$line" in *" - ocfs2 "*) h=held; break ;; esac
                    done
                    echo "read$h"; } < "/proc/$p/mountinfo" 2>/dev/null )
                case "$r" in
                    readheld) seen="$seen $ns "; held="$held $ns "; echo "$p" ;;
                    read) seen="$seen $ns " ;;
                esac
            done < "$work/ns"
        }

        signal() {
            # $1 = signal, $2 = file of PIDs.
            for pid in $(sort -u "$2"); do
                [ "$pid" = 1 ] && continue
                [ "$pid" = "$self" ] && continue
                kill "-$1" "$pid" 2>/dev/null
            done
        }

        # Pod bind mounts (under a kubelet pods dir) first: they hold the staging mount, not the other way round.
        unmount_all() {
            mounts > "$work/mounts" || :
            for pass in pods rest; do
                while IFS= read -r m; do
                    [ -n "$m" ] || continue
                    case "$m" in */pods/*) [ "$pass" = pods ] || continue ;; *) [ "$pass" = rest ] || continue ;; esac
                    time_left || { echo "hypervolume-ocfs2-leave: out of time; $m stays mounted" >&2; continue; }
                    timeout 10 umount "$m" 2>/dev/null || echo "hypervolume-ocfs2-leave: couldn't unmount $m" >&2
                done < "$work/mounts"
            done
        }

        all=$(mounts)
        if [ -n "$all" ]; then
            users > "$work/users"
            if [ -s "$work/users" ]; then
                signal TERM "$work/users"
                sleep 5
                users > "$work/users"   # found again: still using a mount after the grace
                signal KILL "$work/users"
                sleep 1
            fi
            unmount_all
        fi

        # Second pass: container processes whose own mount namespace still holds an OCFS2 mount.
        : > "$work/others"
        time_left && other_namespace_holders > "$work/others"
        if [ -s "$work/others" ] && time_left; then
            signal TERM "$work/others"
            sleep 5
            other_namespace_holders > "$work/others"
            signal KILL "$work/others"
            sleep 1
        fi
        unmount_all

        # The heartbeat stops only when no OCFS2 mount is left at all (decided now, not from the passes above).
        if [ -n "$(mounts)" ]; then
            echo "hypervolume-ocfs2-leave: OCFS2 volumes are still mounted; the heartbeat keeps running" >&2
            exit 1
        fi

        for region in /sys/kernel/config/cluster/@CLUSTER@/heartbeat/*/; do
            [ -d "$region" ] || continue
            rmdir "$region" || echo "hypervolume-ocfs2-leave: couldn't stop heartbeat region $region" >&2
        done
        exit 0
        """ + "\n";
}
