using System.Text.Json;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

public sealed class VolumeCommandTests : IDisposable
{
    private const string ThisHost = "hv01";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _clock = new(Now);
    private readonly FakeHyperVHost _hyperV = new();

    public VolumeCommandTests()
    {
        Directory.CreateDirectory(PoolPath(PoolNames.DefaultFolder));
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string PoolPath(string folder) => Path.Combine(Root, folder);

    private string DiskPath(string name, string pool = PoolNames.DefaultFolder) => VolumeFiles.DiskPath(Root, new VolumeKey(pool, name));

    private string NewVolume(string name = "pvc-a", string pool = PoolNames.DefaultFolder)
    {
        Directory.CreateDirectory(PoolPath(pool));
        File.WriteAllBytes(DiskPath(name, pool), new byte[4096]);
        return DiskPath(name, pool);
    }

    private void WriteLease(string name, Guid owner, string vmName, string host, DateTimeOffset expires, string pool = PoolNames.DefaultFolder) =>
        File.WriteAllText(VolumeFiles.LeasePath(Root, new VolumeKey(pool, name)), JsonSerializer.Serialize(new
        {
            pool,
            volumeId = name,
            ownerVmId = owner,
            ownerVmName = vmName,
            hostName = host,
            acquiredUtc = expires.AddMinutes(-10),
            renewedUtc = expires.AddSeconds(-120),
            expiresUtc = expires,
            generation = 1,
            agentVersion = "0.1.0",
        }));

    private sealed record CommandRun(int ExitCode, string Output, string Error);

    private async Task<CommandRun> Volume(bool elevated, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await VolumeCommand.RunAsync(args, new VolumeCommandContext(settingsPath, ThisHost, _clock, () => elevated, _hyperV, output, error));
        return new CommandRun(code, output.ToString(), error.ToString());
    }

    private Task<CommandRun> Volume(params string[] args) => Volume(true, args);

    [Theory]
    [InlineData]
    [InlineData("list", "--name", "pvc-a")]
    [InlineData("list", "--pool")]
    [InlineData("show")]
    [InlineData("show", "--pool", "a")]
    [InlineData("show", "--name")]
    [InlineData("show", "--name", "pvc-a", "--name", "pvc-b")]
    [InlineData("show", "--name", "pvc-a", "--force")]
    public async Task BadArguments_AreUsageErrors(params string[] args)
    {
        var run = await Volume(args);

        Assert.Equal(VolumeCommand.ExitUsage, run.ExitCode);
        Assert.Contains("Usage:", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_WithPool_ShowsOnlyThatPool_AndAPinnedLeaseAsSuch()
    {
        NewVolume("pvc-a");
        NewVolume("data-0", "k3s");
        var lease = VolumeFiles.LeasePath(Root, new VolumeKey("k3s", "data-0"));
        File.WriteAllText(lease, JsonSerializer.Serialize(new
        {
            pool = "k3s",
            volumeId = "data-0",
            ownerVmId = Guid.NewGuid(),
            ownerVmName = "k3s-w2",
            hostName = "hv02",
            acquiredUtc = Now.AddMinutes(-10),
            renewedUtc = Now.AddMinutes(-1),
            expiresUtc = Lease.PinnedExpiry,
            pinnedUtc = Now.AddMinutes(-1),
            pinnedReason = PinReasons.VmSaved,
            generation = 1,
            agentVersion = "0.1.0",
        }));

        var run = await Volume("list", "--pool", "k3s");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.DoesNotContain("pvc-a", run.Output, StringComparison.Ordinal);
        Assert.Matches(@"data-0 .* k3s-w2\s+hv02\s+pinned \(VM saved\)\s+-", run.Output);
    }

    [Fact]
    public async Task List_AnUnreadableLease_HasNoHolderOrHost()
    {
        NewVolume("pvc-a");
        File.WriteAllText(VolumeFiles.LeasePath(Root, new VolumeKey("_default", "pvc-a")), "not json");

        var run = await Volume("list");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Matches(@"HELD BY\s+HOST\s+LEASE\s+ON ", run.Output);
        Assert.Matches(@"pvc-a .* -\s+-\s+unreadable\s+-", run.Output);
    }

    [Fact]
    public async Task List_APoolWithNoFolder_SaysSo()
    {
        var run = await Volume("list", "--pool", "web");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("web  no folder yet (no volumes)", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_WhenHyperVCantListTheVms_ShowsQuestionMarks_AndFails()
    {
        NewVolume("pvc-a");
        _hyperV.QueryError = "WMI not answering (test)";

        var run = await Volume("list");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("Can't list the VMs on this host (WMI not answering (test))", run.Output, StringComparison.Ordinal);
        Assert.Contains("pvc-a", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task List_NotElevated_Fails() =>
        Assert.Equal(VolumeCommand.ExitFailure, (await Volume(false, "list")).ExitCode);

    [Theory]
    [InlineData("_default")]
    [InlineData("default")]
    public async Task List_DefaultPoolSpellings_AreRefused(string pool) =>
        Assert.Equal(VolumeCommand.ExitUsage, (await Volume("list", "--pool", pool)).ExitCode);

    [Theory]
    [InlineData("PVC-A")]
    [InlineData("_pool")]
    [InlineData("con")]
    public async Task InvalidVolumeName_IsAUsageError(string name) =>
        Assert.Equal(VolumeCommand.ExitUsage, (await Volume("show", "--name", name)).ExitCode);

    [Theory]
    [InlineData("_default")]
    [InlineData("default")]
    [InlineData("DEFAULT")]
    [InlineData("bad_name")]
    public async Task DefaultPoolSpellings_AndInvalidPools_AreRefused_LikeAuth(string pool)
    {
        NewVolume();

        var run = await Volume("show", "--pool", pool, "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitUsage, run.ExitCode);
        Assert.Empty(run.Output);
    }

    [Fact]
    public async Task NotElevated_Fails()
    {
        NewVolume();

        var run = await Volume(false, "show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("elevated", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RootUnavailable_Fails()
    {
        File.Delete(VhdRootMarker.PathFor(Root));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("unavailable", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingVolume_Fails()
    {
        var run = await Volume("show", "--name", "pvc-missing");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("doesn't exist", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FreeVolume_ShowsSizes_AndSaysNothingHoldsIt()
    {
        var path = NewVolume();
        _hyperV.VirtualSizes[path] = 1L << 30;

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains($"Volume:        {PoolNames.DefaultFolder}/pvc-a", run.Output, StringComparison.Ordinal);
        Assert.Contains($"Path:          {path}", run.Output, StringComparison.Ordinal);
        Assert.Contains("Virtual size:  1073741824 bytes (1.00 GiB)", run.Output, StringComparison.Ordinal);
        Assert.Contains("File size:     4096 bytes", run.Output, StringComparison.Ordinal);
        Assert.Contains("Lease:         none", run.Output, StringComparison.Ordinal);
        Assert.Contains("not attached to any VM on this host", run.Output, StringComparison.Ordinal);
        Assert.Contains("not in a checkpoint chain", run.Output, StringComparison.Ordinal);
        Assert.Contains("Nothing holds the volume", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NamedPool_IsNormalised_AndUsed()
    {
        NewVolume(pool: "prod-k3s");

        var run = await Volume("show", "--pool", "Prod-K3s", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("Volume:        prod-k3s/pvc-a", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveLeaseFromAnotherHost_SuggestsPowerOffOrDetachThere_OrWaitingForExpiry()
    {
        NewVolume();
        var owner = Guid.NewGuid();
        WriteLease("pvc-a", owner, "k8s-node-7", "hv02", Now.AddSeconds(90));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains($"VM k8s-node-7 ({owner}) on host hv02, live, expires 2026-12-02 12:01:30Z", run.Output, StringComparison.Ordinal);
        Assert.Contains("Power off VM k8s-node-7 on host hv02, or detach on host hv02 with Remove-VMHardDiskDrive; the lease is released within 10 s.", run.Output, StringComparison.Ordinal);
        Assert.Contains("the lease expires at 2026-12-02 12:01:30Z; wait.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconcileInterval_ComesFromClusterJson()
    {
        NewVolume();
        WriteLease("pvc-a", Guid.NewGuid(), "k8s-node-7", "hv02", Now.AddSeconds(90));
        Directory.CreateDirectory(Path.Combine(Root, VolumeFiles.ConfigFolder));
        File.WriteAllText(Path.Combine(Root, VolumeFiles.ConfigFolder, "cluster.json"),
            """{ "schemaVersion": 1, "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 30 }, "Reconciler": { "IntervalSeconds": 7 } }""");

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains("released within 7 s", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Settings:", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExpiredLease_IsShownAsExpired_AndHoldsNothing()
    {
        NewVolume();
        WriteLease("pvc-a", Guid.NewGuid(), "k8s-node-7", "hv02", Now.AddSeconds(-1));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains("EXPIRED at 2026-12-02 11:59:59Z", run.Output, StringComparison.Ordinal);
        Assert.Contains("Nothing holds the volume", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LeaseFromThisHost_WithoutTheDisk_SaysTheAgentReleasesIt()
    {
        NewVolume();
        WriteLease("pvc-a", Guid.NewGuid(), "k8s-node-1", ThisHost.ToUpperInvariant(), Now.AddSeconds(60));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains("VM k8s-node-1 on this host no longer has the disk: the agent releases the lease within 10 s (it expires at 2026-12-02 12:01:00Z at the latest); wait.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachedToARunningVmHere_SuggestsPowerOffOrRemoveVMHardDiskDrive()
    {
        var path = NewVolume();
        var vm = _hyperV.AddVm("k8s-node-1", VmState.Running, FakeHyperVHost.Disk(path, controller: 0, location: 3));
        WriteLease("pvc-a", vm.Id, "k8s-node-1", ThisHost, Now.AddSeconds(100));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains($"On {ThisHost}:  attached to VM k8s-node-1 ({vm.Id}, Running) at SCSI 0:3", run.Output, StringComparison.Ordinal);
        Assert.Contains(
            $"Power off VM k8s-node-1 on host {ThisHost}, or detach on host {ThisHost} with Remove-VMHardDiskDrive -VMName 'k8s-node-1' -ControllerType SCSI -ControllerNumber 0 -ControllerLocation 3; the lease is released within 10 s.",
            run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachedToAnOffVmHere_SaysTheAgentDetachesIt()
    {
        var path = NewVolume();
        _hyperV.AddVm("k8s-node-1", VmState.Off, FakeHyperVHost.Disk(path));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains($"VM k8s-node-1 on host {ThisHost} is off: the agent detaches the disk within 10 s.", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AttachedThroughACheckpointChain_SaysToMergeTheCheckpoints_NeverToDetach()
    {
        var path = NewVolume();
        var avhdx = Path.Combine(PoolPath(PoolNames.DefaultFolder), $"pvc-a_{Guid.NewGuid().ToString().ToUpperInvariant()}.avhdx");
        File.WriteAllBytes(avhdx, new byte[1]);
        _hyperV.Parents[avhdx] = path;
        _hyperV.AddVm("k8s-node-1", VmState.Running, FakeHyperVHost.Disk(avhdx));

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains("through a checkpoint chain", run.Output, StringComparison.Ordinal);
        Assert.Contains("IN A CHECKPOINT CHAIN (1 checkpoint file(s)", run.Output, StringComparison.Ordinal);
        Assert.Contains("Remove-VMSnapshot -VMName 'k8s-node-1'", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Remove-VMHardDiskDrive", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CorruptLease_CountsAsHeldUntilLastWritePlusTtl()
    {
        NewVolume();
        var leasePath = VolumeFiles.LeasePath(Root, new VolumeKey(PoolNames.DefaultFolder, "pvc-a"));
        File.WriteAllText(leasePath, "{ not json");
        File.SetLastWriteTimeUtc(leasePath, Now.UtcDateTime);

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Contains("UNREADABLE", run.Output, StringComparison.Ordinal);
        Assert.Contains("counts as held until 2026-12-02 12:02:00Z; wait", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HyperVListingFails_StillShowsTheRest_AndExitsWithFailure()
    {
        NewVolume();
        _hyperV.QueryError = "WMI down (test)";

        var run = await Volume("show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("can't list the VMs on this host: WMI down (test)", run.Output, StringComparison.Ordinal);
        Assert.Contains("Lease:         none", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_ChangesNothing()
    {
        var path = NewVolume();
        var vm = _hyperV.AddVm("k8s-node-1", VmState.Off, FakeHyperVHost.Disk(path));
        WriteLease("pvc-a", vm.Id, "k8s-node-1", ThisHost, Now.AddSeconds(-5));
        var leasePath = VolumeFiles.LeasePath(Root, new VolumeKey(PoolNames.DefaultFolder, "pvc-a"));
        var leaseBefore = File.ReadAllText(leasePath);
        var filesBefore = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order().ToList();

        await Volume("show", "--name", "pvc-a");

        Assert.Equal(leaseBefore, File.ReadAllText(leasePath));
        Assert.Equal(filesBefore, Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Order().ToList());
        Assert.Empty(_hyperV.Removed);
        Assert.Empty(_hyperV.Attached);
    }

    [Fact]
    public void Inspect_ReadsWhileAnotherReaderSharesTheFile_AndTellsMissingFromCorrupt()
    {
        var key = new VolumeKey(PoolNames.DefaultFolder, "pvc-a");
        var leasePath = VolumeFiles.LeasePath(Root, key);
        Assert.IsType<NoLease>(LeaseStore.Inspect(leasePath, key, TimeSpan.FromMinutes(2)).Value);

        var owner = Guid.NewGuid();
        WriteLease("pvc-a", owner, "k8s-node-1", "hv02", Now.AddSeconds(30));
        using (new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal(owner, Assert.IsType<LeaseFound>(LeaseStore.Inspect(leasePath, key, TimeSpan.FromMinutes(2)).Value).Lease.OwnerVmId);
        }

        File.WriteAllText(leasePath, File.ReadAllText(leasePath).Replace("\"pool\":\"_default\"", "\"pool\":\"other\"", StringComparison.Ordinal));
        Assert.IsType<LeaseCorrupt>(LeaseStore.Inspect(leasePath, key, TimeSpan.FromMinutes(2)).Value);
    }
}
