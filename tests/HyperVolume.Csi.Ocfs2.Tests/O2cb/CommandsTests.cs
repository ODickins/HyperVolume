using System.Diagnostics;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

public class CommandsTests
{
    [LinuxFact]
    public void MkfsData_IsPinned_WithTheClaimUuid_AndNeverForced()
    {
        var args = Ocfs2Commands.MkfsData("/dev/sdb", 8, "hvocfs2", "u-1", "pvc-1");
        Assert.Equal(
            ["-b", "4K", "-C", "4K", "-J", "size=64M", "-N", "8", "-L", "pvc-1", "-U", "u-1", "--cluster-stack=o2cb", "--cluster-name=hvocfs2", "--global-heartbeat",
             $"--fs-features={Ocfs2Commands.FsFeatures}", "/dev/sdb"],
            args);
        Assert.DoesNotContain("-F", args);
        Assert.DoesNotContain("--force", args);
        Assert.Contains("clusterinfo", Ocfs2Commands.FsFeatures, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void MkfsHeartbeat_OneSlot_LabelO2hb()
    {
        var args = Ocfs2Commands.MkfsHeartbeat("/dev/sdc", "hvocfs2", "u-2");
        Assert.Contains("-N", args);
        Assert.Equal("1", args[args.ToList().IndexOf("-N") + 1]);
        Assert.Equal("o2hb", args[args.ToList().IndexOf("-L") + 1]);
        Assert.Contains("--global-heartbeat", args);
        Assert.Equal("u-2", args[args.ToList().IndexOf("-U") + 1]);
        Assert.DoesNotContain("-F", args);
    }

    [LinuxFact]
    public void Mount_And_Tunefs_Arguments()
    {
        Assert.Equal(["-t", "ocfs2", "-o", "noatime,errors=remount-ro,heartbeat=global", "/dev/sdb", "/staging"],
            Ocfs2Commands.MountData("/dev/sdb", "/staging", Ocfs2CapabilityRules.MountOptionString(["noatime"])));
        Assert.Equal(["-S", "/dev/sdb", "1572864"], Ocfs2Commands.TunefsGrow("/dev/sdb", 6L << 30)); // 4 KiB blocks
        Assert.Throws<ArgumentOutOfRangeException>(() => Ocfs2Commands.TunefsGrow("/dev/sdb", 1000));
        Assert.Equal(["-R", "slotmap", "/dev/sdb"], Ocfs2Commands.Debugfs("/dev/sdb", "slotmap"));
        Assert.Equal(["-t", "1", "-m", "--", "modprobe", "-q", "ocfs2"], Ocfs2Commands.HostModprobe("ocfs2"));
    }

    [LinuxFact]
    public void ToolList_IsTheDriversOwn_AndIncludesEveryToolItRuns()
    {
        foreach (var tool in new[] { "mkfs.ocfs2", "tunefs.ocfs2", "debugfs.ocfs2", "o2cb", "mount", "umount", "findmnt", "blkid", "wipefs", "blockdev", "nsenter" })
        {
            Assert.Contains(tool, Ocfs2Tools.All);
        }

        Assert.DoesNotContain("mkfs.xfs", Ocfs2Tools.All);
        Assert.DoesNotContain("mkfs.ocfs2", KnownTools.All); // the existing driver's list is unchanged
    }

    private const string Stats = """
        	Revision: 0.90
        	Mount Count: 0   Max Mount Count: 20
        	State: 0   Errors: 0
        	Block Size Bits: 12   Cluster Size Bits: 12
        	Max Node Slots: 8
        	Label: pvc-1
        	UUID: 0B9C6C1E7C2A4F559C1B2D3E4F5A6B7C
        	Cluster stack: o2cb
        	Inode: 2   Mode: 00   Generation: 3467011061 (0xcea6b5f5)
        	FS Generation: 3467011061 (0xcea6b5f5)
        	Type: Unknown   Attr: 0x0   Flags: Valid System Superblock
        	User: 0 (root)   Group: 0 (root)   Size: 0
        	Links: 0   Clusters: 262144
        """;

    [LinuxFact]
    public void Stats_GiveTheFilesystemSize_AndSlots()
    {
        Assert.Equal(262144L << 12, Ocfs2Commands.ParseFilesystemSize(Stats));
        Assert.Equal(8, Ocfs2Commands.ParseMaxSlots(Stats));
        Assert.Null(Ocfs2Commands.ParseFilesystemSize("garbage"));
    }

    [LinuxFact]
    public void Slotmap_ListsTheNodesHoldingSlots()
    {
        const string output = "\tSlot#   Node#\n\t    0       3\n\t    1       0\n";
        Assert.Equal([3, 0], Ocfs2Commands.ParseSlotmap(output));
        Assert.Null(Ocfs2Commands.ParseSlotmap("debugfs.ocfs2: error"));
    }

    [LinuxFact]
    public void Heartbeat_LeavesEmptySlotsOut()
    {
        const string output = """
            	node: node              seq       generation checksum
            	   0:    0 000000005a8d1f3b 2b2f3e0f19e2c1f5 0x6f0b2c5e
            	   1:    1 0000000000000000 0000000000000000 0x00000000
            	   3:    3 000000005a8d1f40 7c1d0a9e33aa0b11 0x11223344
            """;
        var slots = Ocfs2Commands.ParseHeartbeat(output)!;
        Assert.Equal(2, slots.Count);
        Assert.Equal(0x5a8d1f3bUL, slots[0]);
        Assert.Equal(0x5a8d1f40UL, slots[3]);
    }

    [LinuxFact]
    public void ClusterConf_HasEveryNode_AndTheGlobalHeartbeatStanza()
    {
        var record = ClusterRecordRules.NewRecord(O2cbSeed.Default) with
        {
            HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c",
            Nodes = [new("vm-b", "node-b", TestIds.Vm2, "10.0.0.2", 1), new("vm-a", "node-a", TestIds.Vm1, "10.0.0.1", 0)],
        };
        Assert.Equal(
            "cluster:\n\tname = hvocfs2\n\theartbeat_mode = global\n\tnode_count = 2\n" +
            "\nnode:\n\tcluster = hvocfs2\n\tnumber = 0\n\tip_port = 7777\n\tip_address = 10.0.0.1\n\tname = vm-a\n" +
            "\nnode:\n\tcluster = hvocfs2\n\tnumber = 1\n\tip_port = 7777\n\tip_address = 10.0.0.2\n\tname = vm-b\n" +
            "\nheartbeat:\n\tcluster = hvocfs2\n\tregion = 0B9C6C1E7C2A4F559C1B2D3E4F5A6B7C\n",
            Ocfs2Commands.RenderClusterConf(record));
    }

    [LinuxFact]
    public void MountInfo_FindsOcfs2Lines()
    {
        Assert.Equal(("/var/lib/kubelet/plugins/x", "/dev/sdc"),
            ProcMountScanner.ParseOcfs2("36 35 8:32 / /var/lib/kubelet/plugins/x rw,relatime shared:1 - ocfs2 /dev/sdc rw,heartbeat=global"));
        Assert.Equal(("/with space", "/dev/sdd"), ProcMountScanner.ParseOcfs2("36 35 8:48 / /with\\040space rw - ocfs2 /dev/sdd rw"));
        Assert.Null(ProcMountScanner.ParseOcfs2("36 35 8:1 / / rw - xfs /dev/sda1 rw"));
    }
}

public class LeaveScriptTests
{
    [LinuxFact]
    public void Unit_IsOrderedAfterKubeletAndTheRuntime_AtShutdown()
    {
        var unit = LeaveScript.Unit();
        Assert.Contains("Type=oneshot\n", unit, StringComparison.Ordinal);
        Assert.Contains("RemainAfterExit=yes\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=/bin/true\n", unit, StringComparison.Ordinal);
        Assert.Contains("ExecStop=/opt/hypervolume/ocfs2-leave.sh\n", unit, StringComparison.Ordinal);
        Assert.Contains("After=network-online.target\n", unit, StringComparison.Ordinal);
        Assert.Contains("Before=kubepods.slice kubelet.service containerd.service k3s.service k3s-agent.service\n", unit, StringComparison.Ordinal);
        Assert.Contains($"TimeoutStopSec={LeaveScript.TimeoutStopSec}\n", unit, StringComparison.Ordinal);
        Assert.True(LeaveScript.DeadlineSec < LeaveScript.TimeoutStopSec, "the script stops starting work before systemd kills it");
        Assert.True(LeaveScript.DeadlineSec >= LeaveScript.FixedBoundSec + (20 * 6), "the deadline leaves room for the scans and a few mounts");
        Assert.Contains("[Install]\nWantedBy=multi-user.target\n", unit, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Script_NeverSignalsPid1_OrItself_InEitherPass()
    {
        var script = LeaveScript.Script("hvocfs2");
        Assert.StartsWith("#!/bin/sh\n", script, StringComparison.Ordinal);
        // One signalling function for both passes; the second pass's PIDs never include the host namespace (PID 1 is in it).
        Assert.Equal(1, Count(script, "[ \"$pid\" = 1 ] && continue"));
        Assert.Equal(1, Count(script, "[ \"$pid\" = \"$self\" ] && continue"));
        Assert.Equal(1, Count(script, "kill \"-$1\" \"$pid\""));
        Assert.Contains("[ \"$ns\" = \"$hostns\" ] && continue", script, StringComparison.Ordinal);
        Assert.DoesNotContain("kill -9 1", script, StringComparison.Ordinal);
        Assert.DoesNotContain("killall", script, StringComparison.Ordinal);
        Assert.DoesNotContain("awk", script, StringComparison.Ordinal); // coreutils/util-linux only
    }

    [LinuxFact]
    public void Script_StopsTheHeartbeat_OnlyWhenEveryUnmountWorked()
    {
        var script = LeaveScript.Script("hvocfs2");
        // Decided from the final mount table, not from a flag set in the first pass.
        var check = script.IndexOf("if [ -n \"$(mounts)\" ]; then", StringComparison.Ordinal);
        var region = script.IndexOf("rmdir \"$region\"", StringComparison.Ordinal);
        Assert.True(check > 0 && region > check);
        Assert.DoesNotContain("failed=", script, StringComparison.Ordinal);
        Assert.Contains("/sys/kernel/config/cluster/hvocfs2/heartbeat/*/", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/sys/kernel/config/cluster/*/", script, StringComparison.Ordinal); // never a foreign cluster's regions
    }

    [LinuxFact]
    public void Script_IsValidPosixSh()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ocfs2-leave-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, LeaveScript.Script("hvocfs2"));
        try
        {
            using var sh = Process.Start(new ProcessStartInfo("/bin/sh", ["-n", path]) { RedirectStandardError = true })!;
            var errors = sh.StandardError.ReadToEnd();
            sh.WaitForExit();
            Assert.True(sh.ExitCode == 0, errors);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [LinuxFact]
    public void Script_WithNoOcfs2Mounts_SignalsNothing()
    {
        // Run the script's first and second pass with a findmnt that finds nothing and a kill that records: no signal at all.
        var dir = Directory.CreateTempSubdirectory("ocfs2-leave-run").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "findmnt"), "#!/bin/sh\nexit 1\n");
            File.WriteAllText(Path.Combine(dir, "kill"), $"#!/bin/sh\necho \"$@\" >> {dir}/killed\n");
            File.WriteAllText(Path.Combine(dir, "sleep"), "#!/bin/sh\nexit 0\n");
            foreach (var tool in new[] { "findmnt", "kill", "sleep" })
            {
                File.SetUnixFileMode(Path.Combine(dir, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // The script pins PATH; prepend ours by rewriting that one line for the test.
            var script = LeaveScript.Script("hvocfs2").Replace("PATH=/usr/sbin:/usr/bin:/sbin:/bin", $"PATH={dir}:/usr/sbin:/usr/bin:/sbin:/bin", StringComparison.Ordinal)
                .Replace("kill \"-$1\"", $"{dir}/kill \"-$1\"", StringComparison.Ordinal)
                .Replace("/sys/kernel/config/cluster/", $"{dir}/nocluster/", StringComparison.Ordinal);
            var path = Path.Combine(dir, "leave.sh");
            File.WriteAllText(path, script);
            using var sh = Process.Start(new ProcessStartInfo("/bin/sh", [path]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            sh.WaitForExit(60_000);
            Assert.Equal(0, sh.ExitCode);
            Assert.False(File.Exists(Path.Combine(dir, "killed")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [LinuxFact]
    public void Script_StopsTheProcessesUsingAMountWithASpace_ThenUnmountsIt()
    {
        // A real child process with its cwd under a mount point containing a space; findmnt, kill, umount and sleep are
        // recorders, so nothing on this machine is signalled or unmounted.
        var dir = Directory.CreateTempSubdirectory("ocfs2-leave-space").FullName;
        var mount = Path.Combine(dir, "mnt with space");
        Directory.CreateDirectory(mount);
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep", ["30"]) { WorkingDirectory = mount })!;
        try
        {
            File.WriteAllText(Path.Combine(dir, "findmnt"), $"#!/bin/sh\n[ -f '{dir}/umounted' ] && exit 1\nprintf '%s\\n' '{mount}'\n");
            File.WriteAllText(Path.Combine(dir, "kill"), $"#!/bin/sh\necho \"$@\" >> '{dir}/killed'\n");
            File.WriteAllText(Path.Combine(dir, "umount"), $"#!/bin/sh\necho \"$@\" >> '{dir}/umounted'\n");
            File.WriteAllText(Path.Combine(dir, "sleep"), "#!/bin/sh\nexit 0\n");
            foreach (var tool in new[] { "findmnt", "kill", "umount", "sleep" })
            {
                File.SetUnixFileMode(Path.Combine(dir, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var script = LeaveScript.Script("hvocfs2").Replace("PATH=/usr/sbin:/usr/bin:/sbin:/bin", $"PATH={dir}:/usr/sbin:/usr/bin:/sbin:/bin", StringComparison.Ordinal)
                .Replace("kill \"-$1\"", $"{dir}/kill \"-$1\"", StringComparison.Ordinal)
                .Replace("/sys/kernel/config/cluster/", $"{dir}/nocluster/", StringComparison.Ordinal);
            var path = Path.Combine(dir, "leave.sh");
            File.WriteAllText(path, script);
            using var sh = Process.Start(new ProcessStartInfo("/bin/sh", [path]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            Assert.True(sh.WaitForExit(90_000));
            Assert.Equal(0, sh.ExitCode);

            var killed = File.ReadAllLines(Path.Combine(dir, "killed"));
            Assert.Contains($"-TERM {child.Id}", killed);
            Assert.Contains($"-KILL {child.Id}", killed);
            Assert.DoesNotContain(killed, l => l.EndsWith(" 1", StringComparison.Ordinal));
            Assert.Contains(mount, File.ReadAllLines(Path.Combine(dir, "umounted")));
        }
        finally
        {
            child.Kill();
            child.WaitForExit();
            Directory.Delete(dir, recursive: true);
        }
    }

    [LinuxFact]
    public void Script_IsForItsOwnCluster_AndRefusesAnUnsafeName()
    {
        Assert.Contains("cluster/prodocfs/heartbeat/*/", LeaveScript.Script("prodocfs"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => LeaveScript.Script("a b"));
        Assert.Throws<ArgumentException>(() => LeaveScript.Script("x/../y"));
    }

    [LinuxFact]
    public void Script_ForksNoReadlinkPerFile_AndBoundsItsListings()
    {
        var script = LeaveScript.Script("hvocfs2");
        Assert.DoesNotContain("\"$p\"/fd/*", script, StringComparison.Ordinal);
        Assert.Equal(3, Count(script, "timeout 15 ls -l"));
        Assert.Equal(1, Count(script, "timeout 15 sh -c \"$maps_scan\""));            // the maps read is bounded too
        Assert.Equal(8 * LeaveScript.ScanTimeoutSec + 12, LeaveScript.FixedBoundSec);
        Assert.Contains("timeout 10 umount", script, StringComparison.Ordinal);
        Assert.Equal(2, Count(script, "users > "));                                  // one scan for all mounts, again before KILL
        Assert.Equal(2, Count(script, "other_namespace_holders > "));
        Assert.Contains("findmnt -ln -t ocfs2 -o TARGET", script, StringComparison.Ordinal); // list output: no \x20 escapes
    }

    [LinuxFact]
    public void Unit_PassesSystemdAnalyzeVerify_WhereAvailable()
    {
        if (!File.Exists("/usr/bin/systemd-analyze"))
        {
            return; // CI images without systemd: the ordering is checked above.
        }

        var root = Directory.CreateTempSubdirectory("ocfs2-unit").FullName;
        try
        {
            var unit = Path.Combine(root, LeaveScript.UnitName);
            File.WriteAllText(unit, LeaveScript.Unit().Replace(LeaveScript.ScriptPath, "/bin/true", StringComparison.Ordinal));
            using var verify = Process.Start(new ProcessStartInfo("/usr/bin/systemd-analyze", ["verify", "--man=no", unit]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            var errors = verify.StandardError.ReadToEnd();
            verify.WaitForExit();
            Assert.DoesNotContain(LeaveScript.UnitName + ":", errors.Split('\n').Where(l => l.Contains("Unknown", StringComparison.Ordinal) || l.Contains("Invalid", StringComparison.Ordinal)).FirstOrDefault() ?? "", StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static int Count(string text, string needle)
    {
        var count = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = text.IndexOf(needle, i + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
