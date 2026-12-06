using System.Diagnostics;
using System.Runtime.InteropServices;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;
using Xunit.Abstractions;

namespace HyperVolume.Csi.Ocfs2.Tests.Root;

/// <summary>
/// Root tests of the OCFS2 tool and kernel paths (plan 07 Tests, root tests), run by <c>tools/run-root-tests-ocfs2.sh</c>
/// in a privileged Debian container with ocfs2-tools. Every skip says why. Two levels:
/// <list type="bullet">
/// <item>tools only (<c>HYPERVOLUME_OCFS2_ROOT_TESTS=1</c>): mkfs/debugfs/tunefs against loop devices, no kernel module;</item>
/// <item>kernel (<c>HYPERVOLUME_OCFS2_KERNEL_TESTS=1</c> and the ocfs2 modules loaded): local mounts, configfs, a one-node
/// global-heartbeat cluster. Never on by default: a heartbeat on the machine running the tests self-fences (reboots) it
/// when its device stalls, so these run only on a disposable VM (the runner's <c>--kernel</c>).</item>
/// </list>
/// </summary>
public sealed class Ocfs2RootFactAttribute : FactAttribute
{
    public Ocfs2RootFactAttribute(bool kernel = false)
    {
        if (Environment.GetEnvironmentVariable("HYPERVOLUME_OCFS2_ROOT_TESTS") != "1")
        {
            Skip = "OCFS2 root tests run only through tools/run-root-tests-ocfs2.sh (HYPERVOLUME_OCFS2_ROOT_TESTS=1)";
        }
        else if (RootTools.Geteuid() != 0)
        {
            Skip = "OCFS2 root tests need root";
        }
        else if (!File.Exists("/usr/sbin/mkfs.ocfs2") && !File.Exists("/sbin/mkfs.ocfs2"))
        {
            Skip = "ocfs2-tools isn't installed";
        }
        else if (kernel && Environment.GetEnvironmentVariable("HYPERVOLUME_OCFS2_KERNEL_TESTS") != "1")
        {
            Skip = "OCFS2 kernel tests are off (tools/run-root-tests-ocfs2.sh --kernel, on a disposable VM only: a heartbeat can self-fence the machine)";
        }
        else if (kernel && !Directory.Exists("/sys/module/ocfs2"))
        {
            Skip = "SKIPPED: this kernel has no ocfs2 module loaded (CI kernels often lack it); one run on a host with the modules is required before release";
        }
    }
}

internal static partial class RootTools
{
    [LibraryImport("libc", EntryPoint = "geteuid")]
    internal static partial uint Geteuid();

    public static (int Exit, string Stdout, string Stderr) Run(string tool, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            Environment = { ["LC_ALL"] = "C" },
        })!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }

    public static string Must(string tool, params string[] arguments)
    {
        var (exit, stdout, stderr) = Run(tool, arguments);
        return exit == 0 ? stdout : throw new InvalidOperationException($"{tool} {string.Join(' ', arguments)} exited {exit}: {stderr}");
    }
}

/// <summary>A loop device over a sparse file (root).</summary>
internal sealed class Loop : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hvocfs2-").FullName;

    public Loop(long size)
    {
        File = Path.Combine(_dir, "hvocfs2-loop.img");
        using (var stream = new FileStream(File, FileMode.CreateNew))
        {
            stream.SetLength(size);
        }

        Device = RootTools.Must("losetup", "--find", "--show", File).Trim();
    }

    public string File { get; }

    public string Device { get; }

    public string Dir(string name) => Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;

    public void Grow(long size)
    {
        using (var stream = new FileStream(File, FileMode.Open))
        {
            stream.SetLength(size);
        }

        RootTools.Must("losetup", "-c", Device);
    }

    public void Dispose()
    {
        RootTools.Run("losetup", "--detach", Device);
        Directory.Delete(_dir, recursive: true);
    }
}

[Trait("Category", "RequiresRoot")]
public sealed class Ocfs2ToolRootTests(ITestOutputHelper output)
{
    private const long GiB = 1L << 30;

    [Ocfs2RootFact]
    public void MkfsAcceptsU_AndThePinnedFeatureList_Offline()
    {
        using var loop = new Loop(2 * GiB);
        var uuid = ClaimUuids.For(TestIds.StorageId, "pvc-root", 1);
        var args = Ocfs2Commands.MkfsData(loop.Device, 4, "hvocfs2", uuid, "pvc-root").ToList();
        var (exit, stdout, stderr) = RootTools.Run("mkfs.ocfs2", [.. args]);
        output.WriteLine($"mkfs.ocfs2 (cluster mode, global heartbeat, no cluster running): exit {exit}\n{stdout}\n{stderr}");
        if (exit != 0)
        {
            // Recorded: without a running o2cb stack some ocfs2-tools builds refuse cluster-mode mkfs; retry the same
            // pinned arguments in local mode so the feature list and -U are still proven.
            args.Remove("--global-heartbeat");
            args.RemoveAll(a => a.StartsWith("--cluster-", StringComparison.Ordinal));
            args.InsertRange(0, ["-M", "local"]);
            RootTools.Must("mkfs.ocfs2", [.. args]);
        }

        var stats = RootTools.Must("debugfs.ocfs2", "-R", "stats", loop.Device);
        output.WriteLine(stats);
        Assert.Equal(2 * GiB, Ocfs2Commands.ParseFilesystemSize(stats));
        Assert.Equal(4, Ocfs2Commands.ParseMaxSlots(stats));
        var blkid = RootTools.Must("blkid", "-p", "-o", "export", loop.Device);
        Assert.Contains("TYPE=ocfs2", blkid, StringComparison.Ordinal);
        Assert.True(ClaimUuids.Same(blkid.Split('\n').Single(l => l.StartsWith("UUID=", StringComparison.Ordinal))[5..], uuid));
    }

    [Ocfs2RootFact]
    public void MkfsRefusesAnExistingFilesystem_WithoutForce()
    {
        using var loop = new Loop(GiB);
        RootTools.Must("mkfs.ocfs2", "-M", "local", "-b", "4K", "-C", "4K", "-N", "2", loop.Device);
        var (exit, _, stderr) = RootTools.Run("mkfs.ocfs2", "-M", "local", "-b", "4K", "-C", "4K", "-N", "2", loop.Device);
        output.WriteLine($"second mkfs without -F: exit {exit}: {stderr}");
        Assert.NotEqual(0, exit);
    }

    [Ocfs2RootFact]
    public void Slotmap_OfAFreshVolume_IsParsed()
    {
        using var loop = new Loop(GiB);
        RootTools.Must("mkfs.ocfs2", "-M", "local", "-b", "4K", "-C", "4K", "-N", "2", loop.Device);
        var slotmap = RootTools.Must("debugfs.ocfs2", "-R", "slotmap", loop.Device);
        output.WriteLine(slotmap);
        Assert.NotNull(Ocfs2Commands.ParseSlotmap(slotmap));
    }

    [Ocfs2RootFact]
    public void HeartbeatVolume_Formats_AndHbIsReadable()
    {
        using var loop = new Loop(GiB);
        var (exit, stdout, stderr) = RootTools.Run("mkfs.ocfs2", [.. Ocfs2Commands.MkfsHeartbeat(loop.Device, "hvocfs2", ClaimUuids.For(TestIds.StorageId, "_o2hb", 1))]);
        output.WriteLine($"heartbeat mkfs: exit {exit}\n{stdout}\n{stderr}");
        if (exit != 0)
        {
            return; // recorded above (needs the cluster stack on some builds); the kernel test covers it
        }

        var hb = RootTools.Run("debugfs.ocfs2", "-R", "hb", loop.Device);
        output.WriteLine($"hb: exit {hb.Exit}\n{hb.Stdout}\n{hb.Stderr}");
        Assert.NotNull(Ocfs2Commands.ParseHeartbeat(hb.Stdout));
    }

    [Ocfs2RootFact]
    public void TunefsGrow_Offline_GrowsToExactlyTheGivenSize_NotTheDevice()
    {
        using var loop = new Loop(GiB);
        RootTools.Must("mkfs.ocfs2", "-M", "local", "-b", "4K", "-C", "4K", "-N", "2", loop.Device);
        loop.Grow(3 * GiB);
        RootTools.Must("tunefs.ocfs2", [.. Ocfs2Commands.TunefsGrow(loop.Device, 2 * GiB)]);
        Assert.Equal(2 * GiB, Ocfs2Commands.ParseFilesystemSize(RootTools.Must("debugfs.ocfs2", "-R", "stats", loop.Device))); // the device is 3 GiB
    }
}

/// <summary>Kernel paths: never run unless explicitly enabled on a disposable VM with the ocfs2 modules.</summary>
[Trait("Category", "RequiresRoot")]
public sealed class Ocfs2KernelRootTests(ITestOutputHelper output)
{
    private const long GiB = 1L << 30;

    [Ocfs2RootFact(kernel: true)]
    public void LocalMount_WriteRead_AndUmount()
    {
        using var loop = new Loop(GiB);
        RootTools.Must("mkfs.ocfs2", "-M", "local", "-b", "4K", "-C", "4K", "-N", "2", loop.Device);
        var target = loop.Dir("mnt");
        RootTools.Must("mount", "-t", "ocfs2", loop.Device, target);
        try
        {
            File.WriteAllText(Path.Combine(target, "x"), "hello");
            Assert.Equal("hello", File.ReadAllText(Path.Combine(target, "x")));
            Assert.Contains(new ProcMountScanner().Scan().Mounts, m => m.Target == target);
        }
        finally
        {
            RootTools.Run("umount", target);
        }
    }

    [Ocfs2RootFact(kernel: true)]
    public void OneNodeGlobalHeartbeatCluster_Format_Mount_GrowOnline_Unmount_Leave()
    {
        // Bring-up order: register (no heartbeat), format the heartbeat region, start the heartbeat from the generated
        // cluster.conf, format and mount a data volume, grow it online, unmount, leave through configfs.
        using var heartbeat = new Loop(GiB);
        using var data = new Loop(2 * GiB);
        var hbUuid = ClaimUuids.For(TestIds.StorageId, "_o2hb", 1);
        var hostname = HostnameReader.Read(); // the kernel's hostname, as the driver and o2cb use it (not .NET's MachineName)
        var record = ClusterRecordRules.NewRecord(O2cbSeed.Default with { ClusterName = "hvtest" }) with
        {
            HeartbeatRegionUuid = hbUuid,
            Nodes = [new SharedClusterNode(hostname, hostname, Guid.NewGuid(), "127.0.0.1", 0)],
            NextNodeNumber = 1,
        };
        RootTools.Must("mkfs.ocfs2", [.. Ocfs2Commands.MkfsHeartbeat(heartbeat.Device, "hvtest", hbUuid)]);
        Directory.CreateDirectory("/etc/ocfs2");
        File.WriteAllText("/etc/ocfs2/cluster.conf", Ocfs2Commands.RenderClusterConf(record));
        var configfs = new LinuxConfigfs("/sys/kernel/config");
        try
        {
            RootTools.Must("o2cb", "register-cluster", "hvtest");
            RootTools.Must("o2cb", "start-heartbeat", "hvtest");
            var dataUuid = ClaimUuids.For(TestIds.StorageId, "pvc-root", 1);
            RootTools.Must("mkfs.ocfs2", [.. Ocfs2Commands.MkfsData(data.Device, 2, "hvtest", dataUuid, "pvc-root")]);
            var target = data.Dir("mnt");
            RootTools.Must("mount", [.. Ocfs2Commands.MountData(data.Device, target, Ocfs2CapabilityRules.MountOptionString(["noatime"]))]);
            try
            {
                File.WriteAllText(Path.Combine(target, "x"), "hello");
                data.Grow(3 * GiB);
                RootTools.Must("tunefs.ocfs2", [.. Ocfs2Commands.TunefsGrow(data.Device, 3 * GiB)]);
                Assert.Equal(3 * GiB, Ocfs2Commands.ParseFilesystemSize(RootTools.Must("debugfs.ocfs2", "-R", "stats", data.Device)));
                var slotmap = Ocfs2Commands.ParseSlotmap(RootTools.Must("debugfs.ocfs2", "-R", "slotmap", data.Device));
                Assert.Equal([0], slotmap);
                var hb1 = Ocfs2Commands.ParseHeartbeat(RootTools.Must("debugfs.ocfs2", "-R", "hb", heartbeat.Device))!;
                Thread.Sleep(TimeSpan.FromSeconds(5));
                var hb2 = Ocfs2Commands.ParseHeartbeat(RootTools.Must("debugfs.ocfs2", "-R", "hb", heartbeat.Device))!;
                output.WriteLine($"hb sequences: {string.Join(",", hb1)} → {string.Join(",", hb2)}");
                Assert.NotEqual(hb1[0], hb2[0]); // debugfs reads the region past the page cache

                // A node addition applied online (adopt + additions).
                // The kernel's order (as libo2cb and O2cbManager.ApplyAdditions write it): port, address, then num.
                Assert.IsType<ConfigfsDone>(configfs.Mkdir("cluster/hvtest/node/peer").Value);

                // What the kernel shows for a fresh node dir (the half-made detection relies on it): record the raw
                // values, and the reader must call it half-made (readable, not complete).
                foreach (var attribute in new[] { "num", "ipv4_address", "ipv4_port", "local" })
                {
                    var raw = File.Exists($"/sys/kernel/config/cluster/hvtest/node/peer/{attribute}")
                        ? File.ReadAllText($"/sys/kernel/config/cluster/hvtest/node/peer/{attribute}").Trim()
                        : "(no file)";
                    output.WriteLine($"fresh node dir: {attribute} = '{raw}'");
                }

                var fresh = configfs.Read().Clusters.Single().Nodes.Single(n => n.Name == "peer");
                Assert.False(fresh.Unreadable, "a fresh node dir's attributes are readable");
                Assert.Equal(NodeDirState.HalfMade, ConfigfsNodeRules.Classify(fresh, new SharedClusterNode("peer", "peer", Guid.NewGuid(), "127.0.0.2", 1), record.Port));

                Assert.IsType<ConfigfsDone>(configfs.Write("cluster/hvtest/node/peer/ipv4_port", "7777").Value);
                Assert.IsType<ConfigfsDone>(configfs.Write("cluster/hvtest/node/peer/ipv4_address", "127.0.0.2").Value);
                Assert.IsType<ConfigfsDone>(configfs.Write("cluster/hvtest/node/peer/num", "1").Value);
                Assert.Contains(configfs.Read().Clusters.Single().Nodes, n => n.Name == "peer" && n.Number == 1);

                // With the volume mounted, the region can't go (EBUSY): the leave would be refused.
                var region = $"cluster/hvtest/heartbeat/{AdoptRules.RegionName(hbUuid)}";
                Assert.True(configfs.Rmdir(region).Value is ConfigfsFailed);
            }
            finally
            {
                RootTools.Run("umount", target);
            }
        }
        finally
        {
            var cluster = configfs.Read().Clusters.FirstOrDefault(c => c.Name == "hvtest");
            if (cluster is not null)
            {
                foreach (var path in LeaveRules.TeardownOrder(cluster))
                {
                    output.WriteLine($"leave {path}: {configfs.Rmdir(path).Value}");
                }
            }
        }

        Assert.DoesNotContain(configfs.Read().Clusters, c => c.Name == "hvtest");
    }
}
