using System.Diagnostics;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>Fixes from the second review round.</summary>
public sealed class ReviewRound2Tests
{
    private const long GiB = 1L << 30;

    // 1. A failed getSharedVolumeSize after mount is treated like a short device: unmount + Aborted.
    [LinuxFact]
    public async Task PostMountSizeCheck_AFailedRead_UnmountsAndAborts()
    {
        var model = TestIds.Model();
        using var node = new NodeHarness(model, TestIds.Vm1);
        model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;

        var status = await node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, status.Code);
        Assert.Contains("recorded size can't be read", status.Message, StringComparison.Ordinal);
        Assert.Contains(node.Staging("pvc-1"), node.Mounter.Unmounted);
    }

    // 3. A failed record re-read after start-heartbeat is not ready, not skipped.
    [LinuxFact]
    public async Task StepTwelve_AFailedRecordReRead_IsNotReady()
    {
        var model = TestIds.Model();
        var node = new ManagerNode(model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1");
        var started = false;
        node.Host.OnStart += _ => started = true;
        node.Agent.Override = request => started && request.Value is GetSharedClusterRecordRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;

        var reason = await node.BringUpAsync();

        Assert.Contains("can't be read again after starting the heartbeat", reason, StringComparison.Ordinal);
        Assert.False(node.State.IsReady);
    }

    // 2. The unit is installed for the record's cluster, and removed without running its ExecStop.
    [LinuxFact]
    public async Task ShutdownUnit_IsForTheRecordsCluster_AndRemovedWithoutStoppingIt()
    {
        var root = Directory.CreateTempSubdirectory("hvo-hostroot").FullName;
        try
        {
            var exec = new RecordingExec();
            var host = new LinuxNodeHost(exec, new Ocfs2Options { Mode = Ocfs2Mode.Node, HostRoot = root }, Log.For<LinuxNodeHost>());

            Assert.IsType<HostStepDone>((await host.InstallShutdownUnitAsync("prodocfs", default)).Value);
            var script = File.ReadAllText(Path.Combine(root, "opt", "hypervolume", "ocfs2-leave.sh"));
            Assert.Contains("/sys/kernel/config/cluster/prodocfs/heartbeat/*/", script, StringComparison.Ordinal);
            Assert.Contains(exec.Calls, c => c.EndsWith("systemctl enable --now hypervolume-ocfs2-leave.service", StringComparison.Ordinal));

            exec.Calls.Clear();
            Assert.IsType<HostStepDone>((await host.RemoveShutdownUnitAsync(default)).Value);
            Assert.Equal(["nsenter -t 1 -m -- systemctl disable hypervolume-ocfs2-leave.service", "nsenter -t 1 -m -- systemctl daemon-reload"], exec.Calls);
            Assert.DoesNotContain(exec.Calls, c => c.Contains("--now", StringComparison.Ordinal) || c.Contains(" stop ", StringComparison.Ordinal));
            Assert.False(File.Exists(Path.Combine(root, "opt", "hypervolume", "ocfs2-leave.sh")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [LinuxFact]
    public async Task BringUp_InstallsTheUnitForTheRecordsClusterName()
    {
        var model = TestIds.Model();
        model.ClusterRecords[TestIds.Pool] = HyperVolume.Csi.Ocfs2.Rules.ClusterRecordRules.NewRecord(O2cbSeed.Default with { ClusterName = "prodocfs" });
        var node = new ManagerNode(model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1");
        Assert.Null(await node.BringUpAsync());
        Assert.Equal("prodocfs", node.Host.UnitCluster);
    }

    // 4. The heartbeat stop is decided from the final mount table: a mount still there → exit 1, regions untouched.
    [LinuxFact]
    public void Script_AMountThatStays_KeepsTheHeartbeat()
    {
        var dir = Directory.CreateTempSubdirectory("ocfs2-leave-stays").FullName;
        try
        {
            var region = Path.Combine(dir, "cfg", "hvocfs2", "heartbeat", "R");
            Directory.CreateDirectory(region);
            File.WriteAllText(Path.Combine(dir, "findmnt"), $"#!/bin/sh\ncase \"$*\" in *-N*) exit 1 ;; esac\nprintf '%s\\n' '{dir}/never-goes'\n");
            File.WriteAllText(Path.Combine(dir, "umount"), "#!/bin/sh\nexit 0\n"); // "succeeds" but the mount stays
            File.WriteAllText(Path.Combine(dir, "sleep"), "#!/bin/sh\nexit 0\n");
            File.WriteAllText(Path.Combine(dir, "kill"), "#!/bin/sh\nexit 0\n");
            foreach (var tool in new[] { "findmnt", "umount", "sleep", "kill" })
            {
                File.SetUnixFileMode(Path.Combine(dir, tool), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var script = LeaveScript.Script("hvocfs2").Replace("PATH=/usr/sbin:/usr/bin:/sbin:/bin", $"PATH={dir}:/usr/sbin:/usr/bin:/sbin:/bin", StringComparison.Ordinal)
                .Replace("kill \"-$1\"", $"{dir}/kill \"-$1\"", StringComparison.Ordinal)
                .Replace("/sys/kernel/config/cluster/", $"{dir}/cfg/", StringComparison.Ordinal);
            var path = Path.Combine(dir, "leave.sh");
            File.WriteAllText(path, script);
            using var sh = Process.Start(new ProcessStartInfo("/bin/sh", [path]) { RedirectStandardError = true, RedirectStandardOutput = true })!;
            Assert.True(sh.WaitForExit(90_000));
            Assert.Equal(1, sh.ExitCode);
            Assert.True(Directory.Exists(region));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // 7. A Lease speaks for a node only under that node's own Lease name, and carries its VM ID for the rules to check.
    [LinuxFact]
    public void ToPeer_ReadsTheVmId_AndIgnoresALeaseNotNamedForItsNode()
    {
        static LeaseObject Lease(string name, string? vmId) => new(
            new LeaseMeta(name, "ns", null, new Dictionary<string, string>
            {
                [HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.NodeName] = "node-b",
                [HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.AppliedGeneration] = "7",
                [HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.Ready] = "true",
                [HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.VmId] = vmId ?? "not-a-guid",
            }, null),
            new LeaseSpec("node-b", 40, null));

        var peer = KubernetesNodeLeases.ToPeer(Lease(HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.For("node-b"), TestIds.Vm2.ToString("D")));
        Assert.Equal(TestIds.Vm2, peer!.VmId);
        Assert.Null(KubernetesNodeLeases.ToPeer(Lease(HyperVolume.Csi.Ocfs2.Rules.NodeLeaseNames.For("node-b"), null))!.VmId);
        Assert.Null(KubernetesNodeLeases.ToPeer(Lease("hypervolume-ocfs2-forged", TestIds.Vm2.ToString("D"))));
    }

    private sealed class RecordingExec : IExec
    {
        public List<string> Calls { get; } = [];

        public Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add($"{tool} {string.Join(' ', arguments)}");
            return Task.FromResult<ExecResult>(new ExecCompleted(0, "", ""));
        }
    }
}
