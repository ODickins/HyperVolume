using System.Diagnostics;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.O2cb;

/// <summary>Fixes from the third review round.</summary>
public sealed class ReviewRound3Tests : IDisposable
{
    private const long GiB = 1L << 30;
    private readonly FakeAgentModel _model = TestIds.Model();
    private readonly string _pluginDir = Directory.CreateTempSubdirectory("hvo-plugin").FullName;

    public void Dispose() => Directory.Delete(_pluginDir, recursive: true);

    private async Task<(ManagerNode Node, ModelSharedAgent Agent)> NodeWithAForeignClusterAsync()
    {
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1", pluginDir: _pluginDir);
        node.Configfs.AddCluster("legacy", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R1", active: true);

        // This VM holds the heartbeat volume (from an earlier run), so a wrong leave would detach it.
        var agent = new ModelSharedAgent(_model, TestIds.Vm1);
        await agent.CreateAsync(SharedVolumeRef.Heartbeat, GiB, 1, TestIds.StorageId, default);
        await agent.AttachAsync(SharedVolumeRef.Heartbeat, TestIds.StorageId, default);
        Assert.True(await node.Manager.TakeNodeLockAsync(default));
        return (node, agent);
    }

    private static Task SigtermAsync(ManagerNode node) =>
        new LeaveOnShutdown(node.Manager, node.State, new ClusterLeaver(new FakeScanner(), node.Configfs, node.Host, node.Agent, null, Log.For<ClusterLeaver>()),
            new DetachedOperations(), Log.For<LeaveOnShutdown>()).StoppedAsync(default);

    // 1. Bring-up never read the record (agent down), the kernel runs a foreign cluster: SIGTERM tears nothing down.
    [LinuxFact]
    public async Task Sigterm_AfterABringUpThatNeverReadTheRecord_LeavesAForeignClusterAlone()
    {
        var (node, _) = await NodeWithAForeignClusterAsync();
        node.Agent.Override = request => request.Value is GetSharedClusterRecordRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;
        Assert.NotNull(await node.BringUpAsync());
        Assert.Null(node.State.KnownClusterName);

        await SigtermAsync(node);

        Assert.Empty(node.Configfs.Removed);
        Assert.Contains("cluster/legacy", node.Configfs.Dirs);
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo);
    }

    // 1. Bring-up read the record but didn't get ready (the foreign cluster can't be adopted): only the record's name counts.
    [LinuxFact]
    public async Task Sigterm_AfterABringUpThatReadTheRecordButFailed_LeavesOnlyTheRecordsCluster()
    {
        var (node, _) = await NodeWithAForeignClusterAsync();
        Assert.NotNull(await node.BringUpAsync());
        Assert.False(node.State.IsReady);
        Assert.Equal("hvocfs2", node.State.KnownClusterName);

        await SigtermAsync(node);

        Assert.Empty(node.Configfs.Removed);                                                   // hvocfs2 isn't there; legacy is foreign
        Assert.NotEmpty(_model.SharedVolume(TestIds.Pool, FakeAgentModel.HeartbeatName)!.AttachedTo); // a region is active
    }

    [LinuxFact]
    public async Task Leave_WithoutAName_RefusesUnlessTheSingleClusterFallbackIsAsked()
    {
        var configfs = new FakeConfigfs();
        configfs.AddCluster("prodocfs", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true)], "R", active: true);
        var leaver = new ClusterLeaver(new FakeScanner(), configfs, new FakeNodeHost("vm-0"), new ModelSharedAgent(_model, TestIds.Vm1), null, Log.For<ClusterLeaver>());

        Assert.IsType<LeaveRefused>((await leaver.LeaveAsync(null, TestIds.StorageId, default, singleClusterFallback: false)).Value);
        Assert.Empty(configfs.Removed);
        Assert.IsType<LeftCluster>((await leaver.LeaveAsync(null, TestIds.StorageId, default, singleClusterFallback: true)).Value); // --mode leave
    }

    // 2. Post-mount size check failing and the unmount failing too → Internal; the fast path checks the size again.
    [LinuxFact]
    public async Task PostMountSizeCheck_WithAFailedUnmount_IsInternal_AndTheFastPathChecksAgain()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        node.Mounter.UnmountFails = true;
        var sizeFails = true;
        node.Agent.Override = request => sizeFails && request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;

        var first = await node.StageAsync("pvc-1");
        Assert.Equal(StatusCode.Internal, first.Code);
        Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));

        // The fast path (staging already mounted from the device) repeats the check: a failed read there is retryable
        // and never unmounts (round 4).
        var fast = await node.StageAsync("pvc-1");
        Assert.Contains(fast.Code, new[] { StatusCode.Unavailable, StatusCode.Aborted });
        Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));

        // Once the recorded size can be read and fits, the fast path answers OK.
        sizeFails = false;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
    }

    [LinuxFact]
    public async Task FastPath_ADeviceSmallerThanTheRecordedSize_Unmounts_AndAborts()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        var volume = _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB);
        volume.Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);

        // A resize recorded elsewhere; this node's device didn't grow (no rescan effect).
        node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new SharedVolumeSizeResponse { SizeBytes = 8 * GiB } : null;
        var again = await node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, again.Code);
        Assert.Contains(node.Staging("pvc-1"), node.Mounter.Unmounted);
    }

    // 3. KILL goes only to processes found again after the TERM grace: a process that exits on TERM is never killed.
    [LinuxFact]
    public void Script_KillsOnlyTheProcessesStillUsingAMount_AfterTheGrace()
    {
        var dir = Directory.CreateTempSubdirectory("ocfs2-leave-recompute").FullName;
        var mount = Path.Combine(dir, "mnt");
        Directory.CreateDirectory(mount);
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep", ["60"]) { WorkingDirectory = mount })!;
        try
        {
            File.WriteAllText(Path.Combine(dir, "findmnt"), $"#!/bin/sh\n[ -f '{dir}/umounted' ] && exit 1\nprintf '%s\\n' '{mount}'\n");
            // Records, and really delivers TERM to our own child (it exits), never KILL.
            File.WriteAllText(Path.Combine(dir, "kill"),
                $"#!/bin/sh\necho \"$@\" >> '{dir}/killed'\n[ \"$1\" = -TERM ] && [ \"$2\" = {child.Id} ] && /bin/kill -TERM {child.Id}\nexit 0\n");
            File.WriteAllText(Path.Combine(dir, "umount"), $"#!/bin/sh\necho \"$@\" >> '{dir}/umounted'\n");
            File.WriteAllText(Path.Combine(dir, "sleep"), "#!/bin/sh\n/bin/sleep 0.5\n");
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
            Assert.DoesNotContain($"-KILL {child.Id}", killed);
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill();
            }

            child.WaitForExit();
            Directory.Delete(dir, recursive: true);
        }
    }

    // 3. The second pass: container processes only, a namespace counted as read only after a read worked, maps bounded.
    [LinuxFact]
    public void Script_SecondPass_IsForContainerProcesses_AndCountsANamespaceOnlyOnceRead()
    {
        var script = LeaveScript.Script("hvocfs2");
        Assert.Contains("in_container \"$p\" || continue", script, StringComparison.Ordinal);
        Assert.Contains("*kubepods*|*containerd*|*crio*|*docker*|*libpod*", script, StringComparison.Ordinal);
        Assert.Contains("readheld) seen=\"$seen $ns \"; held=\"$held $ns \"", script, StringComparison.Ordinal);
        Assert.Contains("read) seen=\"$seen $ns \"", script, StringComparison.Ordinal);
        Assert.DoesNotContain("seen=\"$seen $ns \"\n                if [ -r", script, StringComparison.Ordinal); // not before the read
        Assert.Contains("timeout 15 sh -c \"$maps_scan\"", script, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Script_InContainer_ReadsTheCgroup()
    {
        // Run only in_container from the script against fake /proc/<pid>/cgroup files.
        var dir = Directory.CreateTempSubdirectory("ocfs2-incontainer").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "11"));
            File.WriteAllText(Path.Combine(dir, "11", "cgroup"), "0::/kubepods.slice/kubepods-besteffort.slice/cri-containerd-abc.scope\n");
            Directory.CreateDirectory(Path.Combine(dir, "12"));
            File.WriteAllText(Path.Combine(dir, "12", "cgroup"), "0::/system.slice/sshd.service\n");
            var script = LeaveScript.Script("hvocfs2");
            var function = script[script.IndexOf("in_container() {", StringComparison.Ordinal)..];
            function = function[..(function.IndexOf("\n}\n", StringComparison.Ordinal) + 3)].Replace("/proc/", dir + "/", StringComparison.Ordinal);
            var path = Path.Combine(dir, "t.sh");
            File.WriteAllText(path, function + "in_container 11 && echo 11\nin_container 12 && echo 12\nin_container 13 && echo 13\nexit 0\n");
            using var sh = Process.Start(new ProcessStartInfo("/bin/sh", [path]) { RedirectStandardOutput = true })!;
            var output = sh.StandardOutput.ReadToEnd();
            sh.WaitForExit();
            Assert.Equal("11\n", output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // 7. A complete node dir (num set) that disagrees with the record is never remade online: not ready, with an event.
    [LinuxFact]
    public void ApplyAdditions_ACompleteNodeDirThatDisagrees_IsNotReady_AndUntouched()
    {
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1");
        node.Configfs.AddCluster("hvocfs2", [new ConfigfsNode("vm-0", 0, "10.0.0.1", 7777, true), new ConfigfsNode("vm-1", 5, "10.0.0.9", 7777, false)], "R", active: true);
        var added = new SharedClusterNode("vm-1", "node-1", TestIds.Vm2, "10.0.0.2", 1);
        var record = ClusterRecordRules.NewRecord(Configuration.O2cbSeed.Default) with { Generation = 4, Nodes = [added], NextNodeNumber = 2 };

        var problem = node.Manager.ApplyAdditions(record, [added]);

        Assert.Contains("never changed online", problem, StringComparison.Ordinal);
        Assert.Empty(node.Configfs.Removed);
        Assert.Equal("5", node.Configfs.Values["cluster/hvocfs2/node/vm-1/num"]);
        Assert.True(node.Events.Has(Ocfs2.Kubernetes.Ocfs2EventReasons.NotReady));
    }

    // 8. Grow's own size entry goes when the disk leaves this node's status, or when the volume is unstaged.
    [LinuxFact]
    public async Task SizeOverride_IsDropped_WhenTheDiskIsNoLongerAttached_OrForgotten()
    {
        var leases = new FakeLeases();
        var node = new ManagerNode(_model, TestIds.Vm1, "vm-0", "node-0", "10.0.0.1", leases);
        Assert.Null(await node.BringUpAsync());
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 2 * GiB).Formatted = true;
        await node.Agent.AttachAsync(SharedVolumeRef.Data("pvc-1"), TestIds.StorageId, default);

        await node.Manager.ReportSizeAsync("pvc-1", 7 * GiB, default);
        await node.Manager.ReportSizeAsync("pvc-gone", 9 * GiB, default);   // not attached here
        var sizes = await node.Manager.SizesAsync(default);
        Assert.Equal(7 * GiB, sizes["pvc-1"]);
        Assert.False(sizes.ContainsKey("pvc-gone"));

        node.Manager.ForgetSize("pvc-1");
        Assert.NotEqual(7 * GiB, (await node.Manager.SizesAsync(default)).GetValueOrDefault("pvc-1"));
    }

    [LinuxFact]
    public async Task Unstage_ForgetsGrowsSizeForTheVolume()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
        var reporter = new RecordingSizes();
        var unstager = new HyperVolume.Csi.Ocfs2.Staging.Ocfs2Unstager(node.Agent, node.Locator, node.Inspector, node.Mounter, node.VolumeOperations, reporter, node.Time, Log.For<HyperVolume.Csi.Ocfs2.Staging.Ocfs2Unstager>());

        Assert.True((await unstager.UnstageAsync(NodeHarness.IdOf("pvc-1"), node.Staging("pvc-1"), default)).IsOk);
        Assert.Equal(["pvc-1"], reporter.Forgotten);
    }

    private sealed class RecordingSizes : INodeSizeReporter
    {
        public List<string> Forgotten { get; } = [];

        public void InvalidateNodeStatus()
        {
        }

        public Task ReportSizeAsync(string volume, long bytes, CancellationToken ct) => Task.CompletedTask;

        public void ForgetSize(string volume) => Forgotten.Add(volume);
    }

    // The agent's record name rule, checked by the driver before registering: refused with an event naming the value.
    [LinuxTheory]
    [InlineData("vm 0", "node-0", "the hostname 'vm 0'")]
    [InlineData("vm-0", "node:0", "the Kubernetes node name 'node:0'")]
    public async Task BringUp_ANameOutsideTheAgentsRule_IsRefusedBeforeRegistering(string hostname, string nodeName, string named)
    {
        var node = new ManagerNode(_model, TestIds.Vm1, hostname, nodeName, "10.0.0.1");

        var reason = await node.BringUpAsync();

        Assert.Contains(named, reason, StringComparison.Ordinal);
        Assert.Contains("[A-Za-z0-9._-]", reason, StringComparison.Ordinal);
        Assert.True(node.Events.Has(Ocfs2.Kubernetes.Ocfs2EventReasons.Registration));
        Assert.False(_model.ClusterRecords.ContainsKey(TestIds.Pool)); // nothing put
    }

    [LinuxTheory]
    [InlineData("worker-1.example.internal", "worker-1.example.internal", true)]
    [InlineData("Worker_1", "worker_1", true)]
    [InlineData("worker 1", "w", false)]
    [InlineData("w", "worker/1", false)]
    [InlineData("w", "", false)]
    [InlineData(".", "w", false)]
    [InlineData("..", "w", false)]
    [InlineData(".hidden", "w", false)]
    [InlineData("w", "...", false)]
    [InlineData("w.", "w..x", true)]       // dots after the first character are fine
    public void NameProblem_MirrorsTheAgentsRule(string hostname, string nodeName, bool ok) =>
        Assert.Equal(ok, ClusterRecordRules.NameProblem(new NodeIdentity(hostname, nodeName, TestIds.Vm1, "10.0.0.1")) is null);

    // Round 4, item 2: on the fast path a definitely short device is unmounted only when no pod uses it.
    [LinuxFact]
    public async Task FastPath_ShortDevice_PublishedToAPod_IsAborted_WithoutUnmounting()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);
        await node.Mounter.BindMountAsync(node.Staging("pvc-1"), node.PodTarget("pvc-1"), false, default);

        node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new SharedVolumeSizeResponse { SizeBytes = 8 * GiB } : null;
        var again = await node.StageAsync("pvc-1");

        Assert.Equal(StatusCode.Aborted, again.Code);
        Assert.Contains("published to", again.Message, StringComparison.Ordinal);
        Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));
        Assert.DoesNotContain(node.Staging("pvc-1"), node.Mounter.Unmounted);
    }

    [LinuxFact]
    public async Task FastPath_AFailedSizeRead_NeverUnmounts()
    {
        using var node = new NodeHarness(_model, TestIds.Vm1);
        _model.AddSharedVolume(TestIds.Pool, "pvc-1", 4 * GiB).Formatted = true;
        node.Operations.FsSize = 4 * GiB;
        Assert.True((await node.StageAsync("pvc-1")).IsOk);

        node.Agent.Override = request => request.Value is GetSharedVolumeSizeRequest ? (AgentResponse?)new ErrorResponse { Code = ErrorCode.NotReady, Message = "busy" } : null;
        var again = await node.StageAsync("pvc-1");

        Assert.Contains(again.Code, new[] { StatusCode.Unavailable, StatusCode.Aborted });
        Assert.True(node.Mounter.IsMounted(node.Staging("pvc-1")));
        Assert.Empty(node.Mounter.Unmounted);
    }
}
