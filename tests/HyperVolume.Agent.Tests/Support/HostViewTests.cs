using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>
/// The host view (owner request 2026-12-04): a fixture root with every kind of row, each row's columns and verdict
/// asserted exactly, and the verdict equal to what <c>volume show</c> prints for the same volume.
/// </summary>
public sealed partial class HostViewTests : IDisposable
{
    private const string Pool = PoolNames.DefaultFolder;
    private static readonly DateTimeOffset Now = SupportFixture.Now;

    private readonly SupportFixture _f = new();
    private readonly Dictionary<string, Guid> _vms = [];

    public void Dispose() => _f.Dispose();

    private string Root => _f.Root;

    private string Disk(string name, int bytes = 4096)
    {
        var path = VolumeFiles.DiskPath(Root, new VolumeKey(Pool, name));
        File.WriteAllBytes(path, new byte[bytes]);
        _f.HyperV.VirtualSizes[path] = 20L << 30;
        return path;
    }

    private void Lease(string name, Guid owner, string vm, string host, DateTimeOffset renewed, DateTimeOffset expires, long generation = 3)
    {
        var path = VolumeFiles.LeasePath(Root, new VolumeKey(Pool, name));
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            pool = Pool,
            volumeId = name,
            ownerVmId = owner,
            ownerVmName = vm,
            hostName = host,
            acquiredUtc = renewed.AddMinutes(-30),
            renewedUtc = renewed,
            expiresUtc = expires,
            generation,
            agentVersion = "0.1.0",
        }));
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddMinutes(-1));
    }

    private VirtualMachine Vm(string name, VmState state, params AttachedVirtualDisk[] disks)
    {
        var vm = _f.HyperV.AddVm(name, state, disks);
        _vms[name] = vm.Id;
        return vm;
    }

    private async Task<HostViewResult> Build(IReadOnlyList<VolumeKey>? extra = null)
    {
        var listing = ((VirtualMachineList)(await _f.HyperV.GetVirtualMachinesAsync(CancellationToken.None)).Value!).Machines;
        var scope = new VmScope(listing, listing, 0, Now, null);
        var input = new HostViewInput(Root, SupportFixture.Host, Now, scope, new ReadOnlyHyperVHost(_f.HyperV), _f.Stat,
            new LeasesOptions(), new ReconcilerOptions(), PoolCatalog.For(new PoolsOptions(), new ReconcilerOptions()), extra ?? [], "Running");
        return await HostView.BuildAsync(input, null, CancellationToken.None);
    }

    /// <summary>The fixture of the plan's test list.</summary>
    private async Task<HostViewResult> Fixture()
    {
        var live = Disk("pvc-live");
        Vm("node-1", VmState.Running, FakeHyperVHost.Disk(live, 0, 2));
        Lease("pvc-live", _vms["node-1"], "node-1", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));

        var off = Disk("pvc-off");
        Vm("node-2", VmState.Off, FakeHyperVHost.Disk(off, 0, 3));
        Lease("pvc-off", _vms["node-2"], "node-2", "hv01", Now.AddMinutes(-5), Now.AddMinutes(-3));

        Lease("pvc-orphan", Guid.NewGuid(), "node-3", "hv02", Now.AddSeconds(-20), Now.AddSeconds(100));
        Disk("pvc-nolease");

        Disk("pvc-corrupt");
        var corrupt = VolumeFiles.LeasePath(Root, new VolumeKey(Pool, "pvc-corrupt"));
        File.WriteAllText(corrupt, "{ not json");
        File.SetLastWriteTimeUtc(corrupt, Now.UtcDateTime);

        var chain = Disk("pvc-chain");
        var child = Path.Combine(Root, Pool, "pvc-chain_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx");
        File.WriteAllBytes(child, new byte[1]);
        _f.HyperV.Parents[child] = chain;
        _f.HyperV.SetDisks(_vms["node-1"], FakeHyperVHost.Disk(live, 0, 2), FakeHyperVHost.Disk(child, 0, 4));

        // A lease whose disk can't be stat'ed (the CSV timing out).
        Lease("pvc-stat", Guid.NewGuid(), "node-4", "hv02", Now.AddSeconds(-5), Now.AddSeconds(115));
        var statFails = VolumeFiles.DiskPath(Root, new VolumeKey(Pool, "pvc-stat"));
        _f.Stat = path => path == statFails ? new VolumeFileStatFailed("The semaphore timeout period has expired.", 121) : VolumeFiles.Stat(path);
        return await Build();
    }

    private static IReadOnlyList<string> Cells(string line) => [.. Columns().Split(line.TrimEnd())];

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Columns();

    [Fact]
    public async Task VolumesTxt_EveryRowKind_ColumnsAndVerdictsExactly()
    {
        var view = await Fixture();
        var text = HostViewText.Volumes(view.Volumes);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith('#')).ToList();
        Assert.Equal(HostViewText.VolumeHeaders, Cells(lines[0]));
        var rows = lines.Skip(1).Select(Cells).ToDictionary(c => c[1]);
        Assert.Equal(["_default", "pvc-chain", "yes", "20 GiB", "4 KiB", "-", "node-1 (Running) 0:4 via chain", "yes (1)", "in a checkpoint chain: merge or delete the checkpoints"], rows["pvc-chain"]);
        Assert.Equal(["_default", "pvc-corrupt", "yes", "20 GiB", "4 KiB", "corrupt (held until 10:43:02Z)", "-", "no", "lease unreadable, held until 2026-12-04 10:43:02Z"], rows["pvc-corrupt"]);
        Assert.Equal(["_default", "pvc-live", "yes", "20 GiB", "4 KiB", "live node-1@hv01 until 10:42:52Z", "node-1 (Running) 0:2", "no", "in use here by node-1 (Running)"], rows["pvc-live"]);
        Assert.Equal(["_default", "pvc-nolease", "yes", "20 GiB", "4 KiB", "-", "-", "no", "free"], rows["pvc-nolease"]);
        Assert.Equal(["_default", "pvc-off", "yes", "20 GiB", "4 KiB", "expired node-2@hv01 10:38:02Z", "node-2 (Off) 0:3", "no", "agent will detach (VM off)"], rows["pvc-off"]);
        Assert.Equal(["_default", "pvc-orphan", "NO", "-", "-", "live node-3@hv02 until 10:42:42Z", "-", "-", "orphan lease (no .vhdx)"], rows["pvc-orphan"]);
        Assert.Equal(["_default", "pvc-stat", "?", "-", "-", "live node-4@hv02 until 10:42:57Z", "-", "?", "can't tell (stat: error 121)"], rows["pvc-stat"]);
        Assert.Equal(7, rows.Count);

        // Fixed columns: every column starts at the same offset on every line (names are never truncated).
        var starts = HostViewText.VolumeHeaders.Select(h => lines[0].IndexOf(h, StringComparison.Ordinal)).ToList();
        foreach (var line in lines.Skip(1))
        {
            foreach (var start in starts.Skip(1))
            {
                Assert.Equal(' ', line[start - 1]);
                Assert.NotEqual(' ', line[start]);
            }
        }

        Assert.Contains("pvc-chain_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx", view.Volumes.Volumes.Single(v => v.Name == "pvc-chain").Chain.Children);
        Assert.Equal(121, view.Volumes.Volumes.Single(v => v.Name == "pvc-stat").Vhdx.Win32Error);
    }

    [Fact]
    public async Task Verdicts_AreWhatVolumeShowPrints_ForTheSameFixture()
    {
        var view = await Fixture();
        foreach (var row in view.Volumes.Volumes.Where(v => v.Vhdx.Stat == ViewStat.Yes))
        {
            var output = new StringWriter();
            var error = new StringWriter();
            await VolumeCommand.RunAsync(["show", "--name", row.Name], new VolumeCommandContext(_f.SettingsPath, SupportFixture.Host, _f.Time, () => true, _f.HyperV, output, error));
            var shown = output.ToString().Split('\n').Single(l => l.StartsWith("Verdict:", StringComparison.Ordinal));
            Assert.Equal("Verdict:       " + row.VerdictText, shown.TrimEnd('\r'));
        }
    }

    [Fact]
    public async Task Problems_NameEachFinding()
    {
        var view = await Fixture();
        var problems = string.Join("\n", view.Problems);
        Assert.Contains("_default/pvc-orphan: orphan lease (no .vhdx)", problems, StringComparison.Ordinal);
        Assert.Contains("_default/pvc-stat: can't tell", problems, StringComparison.Ordinal);
        Assert.Contains("error 121", problems, StringComparison.Ordinal);
        Assert.Contains("_default/pvc-chain: in a checkpoint chain", problems, StringComparison.Ordinal);
        Assert.Contains("VM node-2 is off but still has the disk", problems, StringComparison.Ordinal);
        Assert.Contains("_default/pvc-corrupt: lease unreadable", problems, StringComparison.Ordinal);
        Assert.DoesNotContain("node-2 expired", problems, StringComparison.Ordinal); // an Off VM's lease isn't renewed, by design
    }

    [Fact]
    public async Task FilesDirectlyInTheRoot_InvalidNames_AndOtherFolders_AreProblems()
    {
        File.WriteAllText(Path.Combine(Root, "pvc-x.vhdx"), "");
        File.WriteAllText(Path.Combine(Root, Pool, "PVC-UPPER.vhdx"), "");
        Directory.CreateDirectory(Path.Combine(Root, "Not A Pool"));
        Directory.CreateDirectory(Path.Combine(Root, VolumeFiles.SupportFolder, "HV01_20261204T104102345Z"));
        var problems = string.Join("\n", (await Build()).Problems);
        Assert.Contains("pvc-x.vhdx is directly in the VHDX root", problems, StringComparison.Ordinal);
        Assert.Contains("PVC-UPPER.vhdx has an invalid volume name", problems, StringComparison.Ordinal);
        Assert.Contains("folder Not A Pool in the VHDX root is not a pool folder", problems, StringComparison.Ordinal);
        Assert.DoesNotContain("_support", problems, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVolumeNamedElsewhere_IsStatted_AndMissingIsMissing()
    {
        var view = await Build([new VolumeKey(Pool, "pvc-asked")]);
        var row = Assert.Single(view.Volumes.Volumes);
        Assert.Equal(ViewStat.No, row.Vhdx.Stat);
        Assert.Equal("missing", row.Verdict);
    }

    [Fact]
    public async Task ALeaseWrittenInTheFuture_IsFlaggedAsClockSkew()
    {
        Disk("pvc-a");
        Lease("pvc-a", Guid.NewGuid(), "node-9", "hv02", Now.AddMinutes(2), Now.AddMinutes(4));
        var problems = string.Join("\n", (await Build()).Problems);
        Assert.Contains("in the future (by hv02): a host's clock is off", problems, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeldByThisHost_StatusPerRule_AndTotals()
    {
        var fresh = Disk("pvc-fresh");
        var overdue = Disk("pvc-overdue");
        var expired = Disk("pvc-expired");
        var detached = Disk("pvc-detached");
        var chain = Disk("pvc-chained");
        var child = Path.Combine(Root, Pool, "pvc-chained_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx");
        File.WriteAllBytes(child, new byte[1]);
        _f.HyperV.Parents[child] = chain;
        var moving = Disk("pvc-moving");
        Vm("node-1", VmState.Running, FakeHyperVHost.Disk(fresh, 0, 1), FakeHyperVHost.Disk(overdue, 0, 2), FakeHyperVHost.Disk(expired, 0, 3), FakeHyperVHost.Disk(child, 0, 4));
        Vm("node-t", VmState.Transitioning, FakeHyperVHost.Disk(moving, 0, 1));
        var id = _vms["node-1"];

        // RenewInterval 30 s + 2 x IntervalSeconds 10 s = 50 s before "overdue" (amendment 10).
        Lease("pvc-fresh", id, "node-1", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));
        Lease("pvc-overdue", id, "node-1", "hv01", Now.AddSeconds(-55), Now.AddSeconds(65));
        Lease("pvc-expired", id, "node-1", "hv01", Now.AddSeconds(-200), Now.AddSeconds(-80));
        Lease("pvc-detached", id, "node-1", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));
        Lease("pvc-chained", id, "node-1", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));
        Lease("pvc-gone", Guid.NewGuid(), "node-9", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));
        Lease("pvc-moving", _vms["node-t"], "node-t", "hv01", Now.AddSeconds(-100), Now.AddSeconds(20));
        Lease("pvc-other-host", Guid.NewGuid(), "node-x", "hv02", Now.AddSeconds(-10), Now.AddSeconds(110));

        var held = (await Build()).HeldBy;
        var status = held.Leases.ToDictionary(l => l.Name, l => l.Status);
        Assert.Equal("ok", status["pvc-fresh"]);
        Assert.Equal("renewal overdue", status["pvc-overdue"]);
        Assert.Equal("EXPIRED", status["pvc-expired"]);
        Assert.Equal("disk not attached", status["pvc-detached"]);
        Assert.Equal("ok", status["pvc-chained"]);
        Assert.Equal("VM not on host", status["pvc-gone"]);
        Assert.Equal("not renewed by design (VM Transitioning)", status["pvc-moving"]);
        Assert.DoesNotContain("pvc-other-host", status.Keys);
        Assert.Equal(55, held.Leases.Single(l => l.Name == "pvc-overdue").AgeSeconds);
        Assert.True(held.Leases.Single(l => l.Name == "pvc-chained").ThroughChain);
        Assert.Equal(4, held.LeaseProblems);

        var disks = held.Disks.ToDictionary(d => d.Name, d => d.Lease);
        Assert.Equal("ours, live", disks["pvc-fresh"]);
        Assert.Equal("ours, EXPIRED", disks["pvc-expired"]);
        Assert.Equal("ours, live (through a checkpoint chain)", disks["pvc-chained"]);

        var text = HostViewText.HeldBy(held);
        Assert.StartsWith($"HELD BY hv01 at 2026-12-04T10:41:02Z: {held.Leases.Count} lease(s) maintained (4 problem(s))", text, StringComparison.Ordinal);
        var overdueLine = text.Split('\n').Single(l => l.StartsWith("_default  pvc-overdue", StringComparison.Ordinal));
        Assert.Equal(["_default", "pvc-overdue", "node-1 (Running)", "10:40:07Z", "55s", "10:42:07Z", "renewal overdue", "yes 0:2", "<- the reconciler is behind or stuck"], Cells(overdueLine));
    }

    [Fact]
    public async Task AHealthyHost_ReadsAsOneLine()
    {
        var disk = Disk("pvc-a");
        Vm("node-1", VmState.Running, FakeHyperVHost.Disk(disk, 0, 1));
        Lease("pvc-a", _vms["node-1"], "node-1", "hv01", Now.AddSeconds(-10), Now.AddSeconds(110));
        var text = HostViewText.HeldBy((await Build()).HeldBy);
        Assert.StartsWith("HELD BY hv01 at 2026-12-04T10:41:02Z: 1 lease(s) maintained, 1 disk(s) held, no problems.\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoppedService_IsSaidAtTheTop()
    {
        var held = (await Build()).HeldBy with { ServiceState = "Stopped" };
        Assert.Contains("The HyperVolumeAgent service is Stopped: nothing renews these leases", HostViewText.HeldBy(held), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attachments_ShowFileNamesOnly_AndFlagCrossPool_AndOutsideTheRoot()
    {
        Directory.CreateDirectory(Path.Combine(Root, "prod"));
        var other = Path.Combine(Root, "prod", "pvc-p.vhdx");
        File.WriteAllBytes(other, new byte[1]);
        var outside = _f.Combine("elsewhere", "os.vhdx");
        Vm("node-1", VmState.Running, FakeHyperVHost.Disk(other, 0, 1), FakeHyperVHost.Disk(outside, 0, 0));
        var view = await Build();
        var vm = Assert.Single(view.Attachments.Vms);
        Assert.Equal("_default", vm.Pool);
        var managed = vm.Disks.Single(d => d.Volume == "pvc-p");
        Assert.True(managed.OtherPool);
        var foreign = vm.Disks.Single(d => d.FileName == "os.vhdx");
        Assert.False(foreign.UnderVhdRoot);
        Assert.Null(foreign.Volume);
        Assert.DoesNotContain(_f.Combine("elsewhere"), SupportJson.Serialize(view.Attachments), StringComparison.Ordinal);
        Assert.Contains(view.Problems, p => p.Contains("cross-pool attachment", StringComparison.Ordinal));
    }

    [Fact]
    public void Tree_ListsTwoLevels_CountsDeeper_KeysByNameOnly_SupportFolderNamesOnly_AndCaps()
    {
        _f.WriteKey(Pool, "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a");
        for (var i = 0; i < 30; i++)
        {
            File.WriteAllText(Path.Combine(Root, Pool, $"pvc-{i:00}.vhdx"), "");
        }

        var snapshot = Path.Combine(Root, VolumeFiles.SupportFolder, "HV01_20261204T104102345Z");
        Directory.CreateDirectory(Path.Combine(snapshot, "view"));
        File.WriteAllText(Path.Combine(Root, VolumeFiles.SupportFolder, "stray.txt"), "");
        Directory.CreateDirectory(Path.Combine(Root, Pool, "sub", "deeper"));

        var tree = HostTree.Render(Root, "hv01", Now);
        Assert.Contains("_keys\\", tree, StringComparison.Ordinal);
        Assert.Contains("_default.json", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("0f3c2a9e", tree, StringComparison.Ordinal);
        Assert.Contains("HV01_20261204T104102345Z\\", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("stray.txt", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("view\\", tree, StringComparison.Ordinal);
        Assert.Contains("sub\\  (1 entries, not listed)", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("deeper\\", tree, StringComparison.Ordinal);

        var capped = HostTree.Render(Root, "hv01", Now, cap: 10);
        Assert.Contains("# Entries listed: 10 (cap 10);", capped, StringComparison.Ordinal);
        Assert.Contains("more not listed: the cap was reached.", capped, StringComparison.Ordinal);
        Assert.Equal(10, capped.Split('\n').Count(l => l.StartsWith("  ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Tree_NeverFollowsAReparsePoint()
    {
        var target = _f.Combine("secret-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "inside.txt"), "x");
        Directory.CreateSymbolicLink(Path.Combine(Root, "linked"), target);
        Directory.CreateSymbolicLink(Path.Combine(Root, Pool, "linked-sub"), target);
        var tree = HostTree.Render(Root, "hv01", Now);
        Assert.Contains("linked\\  [reparse point: not followed]", tree, StringComparison.Ordinal);
        Assert.DoesNotContain("inside.txt", tree, StringComparison.Ordinal);
    }
}

/// <summary>Plan 06 in the support snapshot's host view: pinned leases, the hold-only state and Save stop actions.</summary>
public sealed partial class HostViewTests
{
    private void PinnedLease(string name, Guid owner, string vm, string host)
    {
        Lease(name, owner, vm, host, Now.AddSeconds(-10), Leases.Lease.PinnedExpiry);
        var path = VolumeFiles.LeasePath(Root, new VolumeKey(Pool, name));
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"agentVersion\"", "\"pinnedUtc\":\"2026-12-04T09:00:00+00:00\",\"pinnedReason\":\"vmSaved\",\"agentVersion\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PinnedLeases_HoldOnlyState_AndSaveStopActions_AreRecorded()
    {
        var saved = Disk("pvc-saved");
        var vm = Vm("node-1", VmState.Running, FakeHyperVHost.Disk(saved, 0, 2));
        _f.HyperV.SetState(vm.Id, VmState.Saved);
        _f.HyperV.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        PinnedLease("pvc-saved", vm.Id, "node-1", SupportFixture.Host);
        Disk("pvc-gone");
        PinnedLease("pvc-gone", Guid.NewGuid(), "node-9", SupportFixture.Host);

        var listing = ((VirtualMachineList)(await _f.HyperV.GetVirtualMachinesAsync(CancellationToken.None)).Value!).Machines;
        var input = new HostViewInput(Root, SupportFixture.Host, Now, new VmScope(listing, listing, 0, Now, null), new ReadOnlyHyperVHost(_f.HyperV), _f.Stat,
            new LeasesOptions(), new ReconcilerOptions(), PoolCatalog.For(new PoolsOptions(), new ReconcilerOptions()), [], "Running", Now.AddMinutes(-7));
        var view = await HostView.BuildAsync(input, null, CancellationToken.None);

        var row = view.Volumes.Volumes.Single(v => v.Name == "pvc-saved");
        Assert.True(row.Lease.Pinned);
        Assert.Equal("vmSaved", row.Lease.PinnedReason);
        Assert.Equal("pinned", row.Verdict);
        Assert.Contains("pinned node-1@" + SupportFixture.Host + " (expires never)", HostViewText.Volumes(view.Volumes), StringComparison.Ordinal);

        var held = view.HeldBy.Leases.Single(l => l.Name == "pvc-saved");
        Assert.StartsWith("pinned (VM Saved", held.Status, StringComparison.Ordinal);
        Assert.Equal("pinned, VM not on host", view.HeldBy.Leases.Single(l => l.Name == "pvc-gone").Status);
        Assert.Equal(Now.AddMinutes(-7), view.HeldBy.HyperVUnavailableSinceUtc);
        var heldText = HostViewText.HeldBy(view.HeldBy);
        Assert.Contains("never (pinned)", heldText, StringComparison.Ordinal);
        Assert.Contains("hold-only", heldText, StringComparison.Ordinal);

        Assert.Contains(view.Problems, p => p.Contains("pvc-saved: lease pinned for VM node-1", StringComparison.Ordinal));
        Assert.Contains(view.Problems, p => p.Contains("pvc-gone: lease pinned by this host for VM node-9, which isn't on this host", StringComparison.Ordinal));
        Assert.Contains(view.Problems, p => p.Contains("can't list its VMs since", StringComparison.Ordinal));
        Assert.Contains(view.Problems, p => p.Contains("VM node-1 has HyperVolume disks and its automatic stop action is Save", StringComparison.Ordinal));
        Assert.Equal("Save", view.Attachments.Vms.Single(v => v.Name == "node-1").AutomaticStopAction);
    }

    [Fact]
    public async Task PinnedLease_OfAHostWithNoLiveStatus_IsAProblem()
    {
        Disk("pvc-far");
        PinnedLease("pvc-far", Guid.NewGuid(), "node-9", "hv09");
        Disk("pvc-near");
        PinnedLease("pvc-near", Guid.NewGuid(), "node-8", "hv08");
        var listing = ((VirtualMachineList)(await _f.HyperV.GetVirtualMachinesAsync(CancellationToken.None)).Value!).Machines;
        var hosts = new List<Agent.Support.Collectors.OtherHost>
        {
            new("hv09", false, "x", true, null, true, Now.AddHours(-3)),
            new("hv08", true, "x", true, null, true, Now.AddMinutes(-1)),
        };
        var input = new HostViewInput(Root, SupportFixture.Host, Now, new VmScope(listing, listing, 0, Now, null), new ReadOnlyHyperVHost(_f.HyperV), _f.Stat,
            new LeasesOptions(), new ReconcilerOptions(), PoolCatalog.For(new PoolsOptions(), new ReconcilerOptions()), [], "Running", null, hosts);

        var view = await HostView.BuildAsync(input, null, CancellationToken.None);

        Assert.Contains(view.Problems, p => p.Contains("pvc-far: lease pinned for VM node-9 by host hv09, which has no live status", StringComparison.Ordinal) && p.Contains("volume release-lease", StringComparison.Ordinal));
        Assert.DoesNotContain(view.Problems, p => p.Contains("by host hv08, which has no live status", StringComparison.Ordinal));
    }
}
