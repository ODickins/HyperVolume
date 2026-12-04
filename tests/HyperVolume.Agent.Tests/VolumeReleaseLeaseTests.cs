using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Serilog.Events;

namespace HyperVolume.Agent.Tests;

/// <summary>Plan 06 D / amendment S7: <c>volume release-lease</c>, and what <c>volume show</c> says about pinned leases.</summary>
public sealed class VolumeReleaseLeaseTests : IDisposable
{
    private const string ThisHost = "hv01";
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _clock = new(Now);
    private readonly FakeHyperVHost _hyperV = new();
    private readonly ListLogSink _audit = new();
    private readonly FakeClusterVms _cluster = new();

    public VolumeReleaseLeaseTests()
    {
        Directory.CreateDirectory(Path.Combine(Root, PoolNames.DefaultFolder));
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        File.WriteAllBytes(VolumeFiles.DiskPath(Root, Key), new byte[4096]);
    }

    public void Dispose() => _temp.Dispose();

    private sealed class FakeClusterVms : IClusterVmLookup
    {
        public ClusterVmLookupResult Result { get; set; } = new NotAClusterNode();

        public ClusterVmLookupResult Find(Guid vmId) => Result;
    }

    private string Root => _temp.Combine("root");

    private static VolumeKey Key => new(PoolNames.DefaultFolder, "pvc-a");

    private string LeasePath => VolumeFiles.LeasePath(Root, Key);

    private void WriteLease(Guid owner, string vmName, string host, bool pinned, long generation = 3)
    {
        File.WriteAllText(LeasePath, JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["pool"] = Key.Pool,
            ["volumeId"] = Key.Name,
            ["ownerVmId"] = owner,
            ["ownerVmName"] = vmName,
            ["hostName"] = host,
            ["acquiredUtc"] = Now.AddDays(-1),
            ["renewedUtc"] = Now.AddSeconds(-20),
            ["expiresUtc"] = pinned ? Lease.PinnedExpiry : Now.AddSeconds(100),
            ["generation"] = generation,
            ["agentVersion"] = "0.1.0",
            ["pinnedUtc"] = pinned ? Now.AddHours(-5) : null,
            ["pinnedReason"] = pinned ? PinReasons.VmSaved : null,
        }));
    }

    private void WriteHostStatus(string host, TimeSpan heartbeatAge, DateTimeOffset? hyperVUnavailableSince = null)
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(Root));
        var status = new HostStatus(host, "0.1.0", "abc", Now, Now - heartbeatAge, null, hyperVUnavailableSince);
        File.WriteAllText(HostStatusService.FileFor(Root, host), JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    private sealed record Run(int ExitCode, string Output, string Error);

    private async Task<Run> Volume(IHyperVHost? hyperV, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(_audit).CreateLogger();
        var code = await VolumeCommand.RunAsync(args, new VolumeCommandContext(settingsPath, ThisHost, _clock, () => true, hyperV ?? _hyperV, output, error, log, @"HV01\admin", _cluster));
        return new Run(code, output.ToString(), error.ToString());
    }

    private Task<Run> Release(params string[] extra) => Volume(null, ["release-lease", "--name", "pvc-a", "--confirm", .. extra]);

    private AttachedVirtualDisk Disk => FakeHyperVHost.Disk(VolumeFiles.DiskPath(Root, Key));

    [Fact]
    public async Task WithoutConfirm_IsAUsageError_AndTouchesNothing()
    {
        WriteLease(Guid.NewGuid(), "node-1", ThisHost, pinned: true);

        var run = await Volume(null, "release-lease", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitUsage, run.ExitCode);
        Assert.True(File.Exists(LeasePath));
    }

    [Fact]
    public async Task PinnedLease_OfAVmThatIsGone_IsReleased_AndAuditedInFull()
    {
        var owner = Guid.NewGuid();
        WriteLease(owner, "node-1", ThisHost, pinned: true);

        var run = await Release();

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.False(File.Exists(LeasePath));
        Assert.Contains($"Released the lease on {Key}: VM node-1 ({owner}) via host hv01, generation 3, pinned (vmSaved).", run.Output, StringComparison.Ordinal);
        var audit = Assert.Single(_audit.Events, e => e.Level == LogEventLevel.Warning);
        var text = audit.RenderMessage();
        Assert.Contains("release-lease", text, StringComparison.Ordinal);
        Assert.Contains(@"HV01\admin", text, StringComparison.Ordinal);
        Assert.Contains("\\\"pinnedReason\\\": \\\"vmSaved\\\"", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(VmState.Running)]
    [InlineData(VmState.Saved)]
    [InlineData(VmState.Paused)]
    public async Task OwnerVmHereWithTheDisk_NotOff_IsRefused_EvenWithForce(VmState state)
    {
        var vm = _hyperV.AddVm("node-1", VmState.Running, Disk);
        _hyperV.SetState(vm.Id, state);
        WriteLease(vm.Id, "node-1", ThisHost, pinned: state == VmState.Saved);

        var run = await Release("--force");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("Turn it off or detach the disk first", run.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(LeasePath));
        Assert.Single(_audit.Events, e => e.Level == LogEventLevel.Information && e.RenderMessage().Contains("refused", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OwnerVmHereThroughACheckpointChain_IsRefused()
    {
        var avhdx = Path.Combine(Root, PoolNames.DefaultFolder, "pvc-a_0F1E2D3C-4B5A-4978-8695-A4B3C2D1E0F9.avhdx");
        File.WriteAllBytes(avhdx, new byte[16]);
        _hyperV.Parents[avhdx] = VolumeFiles.DiskPath(Root, Key);
        var vm = _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(avhdx));
        WriteLease(vm.Id, "node-1", ThisHost, pinned: false);

        var run = await Release("--force");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.True(File.Exists(LeasePath));
    }

    [Fact]
    public async Task OwnerVmHere_SavedWithoutTheDisk_OrOff_IsReleased()
    {
        var vm = _hyperV.AddVm("node-1", VmState.Running);
        _hyperV.SetState(vm.Id, VmState.Saved);
        WriteLease(vm.Id, "node-1", ThisHost, pinned: true);

        Assert.Equal(VolumeCommand.ExitSuccess, (await Release()).ExitCode);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task HyperVCantBeListed_IsRefused_UnlessForce()
    {
        WriteLease(Guid.NewGuid(), "node-1", ThisHost, pinned: true);
        _hyperV.QueryError = "VMMS not answering";

        var refused = await Release();
        Assert.Equal(VolumeCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("can't confirm", refused.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(LeasePath));

        var forced = await Release("--force");
        Assert.Equal(VolumeCommand.ExitSuccess, forced.ExitCode);
        Assert.Contains("Releasing anyway", forced.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(LeasePath));
        Assert.Contains(_audit.Events, e => e.Level == LogEventLevel.Warning && e.RenderMessage().Contains("--force", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherLiveHostsLease_IsRefused_UnlessForce()
    {
        WriteLease(Guid.NewGuid(), "node-2", "hv02", pinned: true);
        WriteHostStatus("hv02", TimeSpan.FromMinutes(2));

        var refused = await Release();
        Assert.Equal(VolumeCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("Release it on hv02", refused.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(LeasePath));

        Assert.Equal(VolumeCommand.ExitSuccess, (await Release("--force")).ExitCode);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task AnotherHostsLease_WhenThatHostIsStaleOrGone_IsReleased()
    {
        WriteLease(Guid.NewGuid(), "node-2", "hv02", pinned: true);
        WriteHostStatus("hv02", TimeSpan.FromMinutes(20));

        Assert.Equal(VolumeCommand.ExitSuccess, (await Release()).ExitCode);
        Assert.False(File.Exists(LeasePath));
    }

    [Fact]
    public async Task FailoverClusterKnowsTheVm_IsRefused_UnlessForce()
    {
        WriteLease(Guid.NewGuid(), "node-1", ThisHost, pinned: true);
        _cluster.Result = new ClusterVmFound("Virtual Machine node-1", "Offline");

        var refused = await Release();
        Assert.Equal(VolumeCommand.ExitFailure, refused.ExitCode);
        Assert.Contains("'Virtual Machine node-1' (Offline)", refused.Error, StringComparison.Ordinal);

        Assert.Equal(VolumeCommand.ExitSuccess, (await Release("--force")).ExitCode);
    }

    [Fact]
    public async Task LeaseChangedBetweenTheChecksAndTheDelete_IsRefused()
    {
        var owner = Guid.NewGuid();
        WriteLease(owner, "node-1", ThisHost, pinned: true);
        var renewing = new RenewingHyperVHost(_hyperV, () => WriteLease(owner, "node-1", ThisHost, pinned: false));

        var run = await Volume(renewing, "release-lease", "--name", "pvc-a", "--confirm");

        Assert.Equal(VolumeCommand.ExitFailure, run.ExitCode);
        Assert.Contains("The lease changed", run.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(LeasePath));
    }

    [Fact]
    public async Task NoLease_IsNothingToRelease_AndCorruptIsNeverReleasedByHand()
    {
        Assert.Equal(VolumeCommand.ExitSuccess, (await Release()).ExitCode);

        File.WriteAllText(LeasePath, "{ broken");
        var corrupt = await Release("--force");
        Assert.Equal(VolumeCommand.ExitFailure, corrupt.ExitCode);
        Assert.True(File.Exists(LeasePath));
    }

    // ---- volume show ----

    [Fact]
    public async Task Show_PinnedLeaseOfASavedVmHere_SaysHeldWhileSaved_AndHowToFreeIt()
    {
        var vm = _hyperV.AddVm("node-1", VmState.Running, Disk);
        _hyperV.SetState(vm.Id, VmState.Saved);
        _hyperV.SetStopAction(vm.Id, VmAutomaticStopAction.Save);
        WriteLease(vm.Id, "node-1", ThisHost, pinned: true);

        var run = await Volume(null, "show", "--name", "pvc-a");

        Assert.Equal(VolumeCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("held while the VM is saved: expires never (pinned at 2026-12-04 07:00:00Z, vmSaved)", run.Output, StringComparison.Ordinal);
        Assert.Contains("Verdict:       held while node-1 is saved (pinned at 2026-12-04 07:00:00Z, no expiry)", run.Output, StringComparison.Ordinal);
        Assert.Contains("Remove-VMSavedState -VMName 'node-1'", run.Output, StringComparison.Ordinal);
        Assert.Contains("Set-VM -Name 'node-1' -AutomaticStopAction ShutDown", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("9999", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_PinnedLeaseOfAVmNoLongerHere_SuggestsReleaseLease()
    {
        WriteLease(Guid.NewGuid(), "node-1", ThisHost, pinned: true);

        var run = await Volume(null, "show", "--name", "pvc-a");

        Assert.Contains("that VM is no longer here", run.Output, StringComparison.Ordinal);
        Assert.Contains("HyperVolume.Agent.exe volume release-lease --name pvc-a --confirm", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_PinnedLeaseOfAnotherHost_SuggestsReleaseLeaseOnlyWhenThatHostIsGone()
    {
        WriteLease(Guid.NewGuid(), "node-2", "hv02", pinned: true);
        WriteHostStatus("hv02", TimeSpan.FromMinutes(1));

        var live = await Volume(null, "show", "--name", "pvc-a");
        Assert.Contains("on host hv02 is saved", live.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("release-lease", live.Output, StringComparison.Ordinal);

        WriteHostStatus("hv02", TimeSpan.FromMinutes(30));
        var gone = await Volume(null, "show", "--name", "pvc-a");
        Assert.Contains("has no live status (last heartbeat 2026-12-04 11:30:00Z", gone.Output, StringComparison.Ordinal);
        Assert.Contains("volume release-lease --name pvc-a --confirm", gone.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_LeaseHostWhoseHyperVIsntAnswering_SaysItHoldsTheLease()
    {
        WriteLease(Guid.NewGuid(), "node-2", "hv02", pinned: false);
        WriteHostStatus("hv02", TimeSpan.FromMinutes(1), Now.AddMinutes(-7));

        var run = await Volume(null, "show", "--name", "pvc-a");

        Assert.Contains("hv02's agent can't list its VMs since 2026-12-04 11:53:00Z", run.Output, StringComparison.Ordinal);
        Assert.Contains("Restart-Service vmms", run.Output, StringComparison.Ordinal);
    }

    /// <summary>A listing that, as it is taken, lets an agent renew the lease (so the compare-and-delete sees a change).</summary>
    private sealed class RenewingHyperVHost(FakeHyperVHost inner, Action renew) : IHyperVHost
    {
        public async Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
        {
            var result = await inner.GetVirtualMachinesAsync(cancellationToken);
            renew();
            return result;
        }

        public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) => inner.RemoveDiskAsync(vmId, disk, cancellationToken);

        public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskSizeAsync(path, cancellationToken);

        public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskInfoAsync(path, cancellationToken);

        public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.CreateVirtualDiskAsync(path, sizeBytes, cancellationToken);

        public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => inner.AttachDiskAsync(vmId, path, cancellationToken);

        public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.ResizeVirtualDiskAsync(path, sizeBytes, cancellationToken);
    }
}
