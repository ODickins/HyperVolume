using HyperVolume.Agent.Cli;
using System.Text.Json;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// <c>volume show</c>'s whole output, plain (a bare <see cref="StringWriter"/>) and coloured (stripped of its SGR
/// codes): the integration guide quotes it, so it must not change by accident.
/// </summary>
public sealed class VolumeCommandGoldenTests : IDisposable
{
    private const string ThisHost = "hv01";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = new("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a");

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _clock = new(Now);
    private readonly FakeHyperVHost _hyperV = new();

    public VolumeCommandGoldenTests()
    {
        Directory.CreateDirectory(Path.Combine(Root, PoolNames.DefaultFolder));
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        Directory.CreateDirectory(Path.Combine(Root, VolumeFiles.ConfigFolder));
        File.WriteAllText(Path.Combine(Root, VolumeFiles.ConfigFolder, "cluster.json"), ClusterSettingsLoader.DefaultDocument());
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string NewVolume(string name = "pvc-a")
    {
        var path = VolumeFiles.DiskPath(Root, new VolumeKey(PoolNames.DefaultFolder, name));
        File.WriteAllBytes(path, new byte[4096]);
        _hyperV.VirtualSizes[path] = 1L << 30;
        return path;
    }

    private void WriteLease(string name, Guid owner, string vmName, string host, DateTimeOffset expires) =>
        File.WriteAllText(VolumeFiles.LeasePath(Root, new VolumeKey(PoolNames.DefaultFolder, name)), JsonSerializer.Serialize(new
        {
            pool = PoolNames.DefaultFolder,
            volumeId = name,
            ownerVmId = owner,
            ownerVmName = vmName,
            hostName = host,
            acquiredUtc = expires.AddMinutes(-10),
            renewedUtc = expires.AddSeconds(-120),
            expiresUtc = expires,
            generation = 3,
            agentVersion = "0.1.0",
        }));

    internal async Task<CliRun> Volume(CliMode colour, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var capture = new CliCapture(colour);
        var code = await VolumeCommand.RunAsync(args, new VolumeCommandContext(settingsPath, ThisHost, _clock, () => true, _hyperV, capture.Output, capture.Error));
        return capture.Result(code, _temp.Path);
    }

    private void WriteLeaseIn(string pool, string name, Guid owner, string vmName, string host, DateTimeOffset expires)
    {
        Directory.CreateDirectory(Path.Combine(Root, pool));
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
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task List(CliMode colour)
    {
        // _default: one attached to a running VM here with a live lease, one free. k3s: one leased on another host whose
        // lease has expired, and a lease file left with no .vhdx beside it.
        var attached = NewVolume("pvc-a");
        NewVolume("pvc-b");
        _hyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(attached, 0, 1));
        WriteLease("pvc-a", Owner, "node-1", ThisHost, Now.AddSeconds(90));
        Directory.CreateDirectory(Path.Combine(Root, "k3s"));
        var other = VolumeFiles.DiskPath(Root, new VolumeKey("k3s", "data-0"));
        File.WriteAllBytes(other, new byte[8192]);
        _hyperV.VirtualSizes[other] = 5L << 30;
        WriteLeaseIn("k3s", "data-0", Guid.NewGuid(), "k3s-w2", "hv02", Now.AddMinutes(-5));
        WriteLeaseIn("k3s", "data-1", Guid.NewGuid(), "k3s-w1", "hv02", Now.AddSeconds(30));

        Golden.Equal(await Volume(colour, "list"), VolumeCommand.ExitSuccess, """
            _default (default pool)  2 volume(s), 2.00 GiB of virtual size
              NAME   SIZE      FILE      HELD BY  HOST  LEASE  ON HV01
              pvc-a  1.00 GiB  0.00 GiB  node-1   hv01  live   node-1 (Running)
              pvc-b  1.00 GiB  0.00 GiB  -        -     none   -

            k3s  1 volume(s), 5.00 GiB of virtual size
              NAME    SIZE      FILE      HELD BY  HOST  LEASE    ON HV01
              data-0  5.00 GiB  0.00 GiB  k3s-w2   hv02  expired  -
              data-1  no .vhdx  -         k3s-w1   hv02  live     -

            SIZE is the virtual (maximum) size, FILE what the .vhdx takes on disk. One volume's details: HyperVolume.Agent.exe volume show [--pool <pool>] --name <volume>
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Free(CliMode colour)
    {
        NewVolume();

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         none
            On hv01:  not attached to any VM on this host
            Checkpoints:   not in a checkpoint chain
            Verdict:       free

            Suggested fix:
              Nothing holds the volume: no live lease, and no VM on this host has it attached.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task LiveLeaseFromAnotherHost(CliMode colour)
    {
        NewVolume();
        WriteLease("pvc-a", Owner, "k8s-node-7", "hv02", Now.AddSeconds(90));

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         VM k8s-node-7 (0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a) on host hv02, live, expires 2026-12-02 12:01:30Z unless renewed (renewed 2026-12-02 11:59:30Z, generation 3)
            On hv01:  not attached to any VM on this host
            Checkpoints:   not in a checkpoint chain
            Verdict:       in use on hv02 (lease until 2026-12-02 12:01:30Z)

            Suggested fix:
              Power off VM k8s-node-7 on host hv02, or detach on host hv02 with Remove-VMHardDiskDrive; the lease is released within 10 s.
              If host hv02 or its agent is down, the lease expires at 2026-12-02 12:01:30Z; wait.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task ExpiredLease(CliMode colour)
    {
        NewVolume();
        WriteLease("pvc-a", Owner, "k8s-node-7", "hv02", Now.AddSeconds(-1));

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         VM k8s-node-7 (0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a) on host hv02, EXPIRED at 2026-12-02 11:59:59Z (no longer holds the volume) (renewed 2026-12-02 11:57:59Z, generation 3)
            On hv01:  not attached to any VM on this host
            Checkpoints:   not in a checkpoint chain
            Verdict:       free

            Suggested fix:
              Nothing holds the volume: no live lease, and no VM on this host has it attached.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task AttachedHere(CliMode colour)
    {
        var path = NewVolume();
        var running = _hyperV.AddVm("k8s-node-1", VmState.Running, FakeHyperVHost.Disk(path, controller: 0, location: 3));
        var off = _hyperV.AddVm("k8s-node-2", VmState.Off, FakeHyperVHost.Disk(path, controller: 1, location: 2));
        WriteLease("pvc-a", running.Id, "k8s-node-1", ThisHost, Now.AddSeconds(100));

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         VM k8s-node-1 (<vm1>) on host hv01, live, expires 2026-12-02 12:01:40Z unless renewed (renewed 2026-12-02 11:59:40Z, generation 3)
            On hv01:  attached to VM k8s-node-1 (<vm1>, Running) at SCSI 0:3
            On hv01:  attached to VM k8s-node-2 (<vm2>, Off) at SCSI 1:2
            Checkpoints:   not in a checkpoint chain
            Verdict:       in use here by k8s-node-1 (Running)

            Suggested fix:
              Power off VM k8s-node-1 on host hv01, or detach on host hv01 with Remove-VMHardDiskDrive -VMName 'k8s-node-1' -ControllerType SCSI -ControllerNumber 0 -ControllerLocation 3; the lease is released within 10 s.
              VM k8s-node-2 on host hv01 is off: the agent detaches the disk within 10 s.
            """, "",
            (running.Id.ToString(), "<vm1>"), (off.Id.ToString(), "<vm2>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task CheckpointChain(CliMode colour)
    {
        var path = NewVolume();
        var avhdx = Path.Combine(Root, PoolNames.DefaultFolder, "pvc-a_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx");
        File.WriteAllBytes(avhdx, new byte[1]);
        _hyperV.Parents[avhdx] = path;
        var vm = _hyperV.AddVm("k8s-node-1", VmState.Running, FakeHyperVHost.Disk(avhdx));

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         none
            On hv01:  attached to VM k8s-node-1 (<vm>, Running) at SCSI 0:1 through a checkpoint chain: <temp>/root/_default/pvc-a_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx -> <temp>/root/_default/pvc-a.vhdx
            Checkpoints:   IN A CHECKPOINT CHAIN (1 checkpoint file(s) beside it: pvc-a_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx)
            Verdict:       in a checkpoint chain: merge or delete the checkpoints

            Suggested fix:
              VM k8s-node-1 on host hv01 has the volume through a checkpoint chain: merge or delete its checkpoints (Get-VMSnapshot -VMName 'k8s-node-1'; Remove-VMSnapshot -VMName 'k8s-node-1' -Name <name>). Never remove or delete the .avhdx by hand: that loses data.
            """, "", (vm.Id.ToString(), "<vm>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task CorruptLease_AndUnusableClusterJson(CliMode colour)
    {
        NewVolume();
        var leasePath = VolumeFiles.LeasePath(Root, new VolumeKey(PoolNames.DefaultFolder, "pvc-a"));
        File.WriteAllText(leasePath, "{ not json");
        File.SetLastWriteTimeUtc(leasePath, Now.UtcDateTime);
        File.WriteAllText(Path.Combine(Root, VolumeFiles.ConfigFolder, "cluster.json"), """{ "schemaVersion": 0 }""");

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitSuccess, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         UNREADABLE (lease file is not valid JSON: 'n' is an invalid start of a property name. Expected a '"'. Path: $ | LineNumber: 0 | BytePositionInLine: 2.); counts as held until 2026-12-02 12:02:00Z
            On hv01:  not attached to any VM on this host
            Checkpoints:   not in a checkpoint chain
            Settings:      '<temp>/root/_config/cluster.json' couldn't be used (schemaVersion must be a whole number of at least 1 (got 0).); timings below assume the defaults.
            Verdict:       lease unreadable, held until 2026-12-02 12:02:00Z

            Suggested fix:
              The lease file is unreadable and counts as held until 2026-12-02 12:02:00Z; wait (an agent then replaces it). Don't delete it by hand while a VM may have the disk.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task HyperVUnavailable(CliMode colour)
    {
        NewVolume();
        _hyperV.QueryError = "WMI down (test)";

        Golden.Equal(await Volume(colour, "show", "--name", "pvc-a"), VolumeCommand.ExitFailure, """
            Volume:        _default/pvc-a
            Path:          <temp>/root/_default/pvc-a.vhdx
            Virtual size:  1073741824 bytes (1.00 GiB)
            File size:     4096 bytes (0.00 GiB)
            Lease:         none
            On hv01:  can't list the VMs on this host: WMI down (test)
            Checkpoints:   not in a checkpoint chain
            Verdict:       can't tell (no live lease; this host's VMs couldn't be listed)

            Suggested fix:
              No live lease. The VMs on this host couldn't be listed, so check them by hand (Get-VMHardDiskDrive).
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Failures(CliMode colour)
    {
        Golden.Equal(await Volume(colour, "show", "--name", "pvc-missing"), VolumeCommand.ExitFailure, "", """
            Volume _default/pvc-missing doesn't exist ('<temp>/root/_default/pvc-missing.vhdx' not found).
            """);
        Golden.Equal(await Volume(colour, "show", "--name", "PVC"), VolumeCommand.ExitUsage, "", """
            'PVC' is not a valid volume name: it contains the uppercase letter 'P'; volume names are lowercase.
            """);
        Golden.Equal(await Volume(colour, "show", "--pool", "_default", "--name", "pvc-a"), VolumeCommand.ExitUsage, "", """
            Refused: '_default' would address the ordinary pool 'default', not the default pool.
            The default pool (_default) is selected by omitting --pool. Pool names can't start with '_' or be 'default'.
            """);
        Golden.Equal(await Volume(colour, "--help"), VolumeCommand.ExitSuccess, """
            Usage:
              HyperVolume.Agent.exe volume list [--pool <pool>]
                  Read-only: every volume in the pool (every pool when omitted), with its size, lease and the VM on this host that has it.
              HyperVolume.Agent.exe volume show [--pool <pool>] --name <volume>
                  Read-only: the volume's size, lease, attachment to VMs on this host, checkpoint chain and what to do to free it.
              HyperVolume.Agent.exe volume release-lease [--pool <pool>] --name <volume> --confirm [--force]
                  Deletes the volume's lease file: the human confirmation that frees a volume whose VM or host is gone
                  (a pinned lease is never freed otherwise). Refused while a VM on this host that isn't off has the disk;
                  --force overrides the other refusals (this host's VMs can't be listed, the lease's host is live, the
                  failover cluster knows the VM or can't be asked, or the lease host's status file can't be read). Audited.
                  Omit --pool for the default pool.
            """, "");
    }


    // ---- Coloured output (asserted on spans) ----

    [Fact]
    public async Task Coloured_AttachedHere_SuggestedFixAndCommands()
    {
        var path = NewVolume();
        _hyperV.AddVm("k8s-node-1", VmState.Running, FakeHyperVHost.Disk(path, controller: 0, location: 3));

        var run = await Volume(CliMode.Colour, "show", "--name", "pvc-a");

        Assert.Contains(Golden.Styled(CliStyle.Heading, "Suggested fix:"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Command, "Remove-VMHardDiskDrive -VMName 'k8s-node-1' -ControllerType SCSI -ControllerNumber 0 -ControllerLocation 3"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Label, "Volume:") + "        " + Golden.Styled(CliStyle.Value, "_default/pvc-a"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.WarningText, "attached to VM ") + Golden.Styled(CliStyle.WarningText, "k8s-node-1"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Label, "Lease:") + "         " + Golden.Styled(CliStyle.Setting, "none"), run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coloured_Leases_LiveIsAValue_ExpiredIsDim_CorruptIsAWarning()
    {
        NewVolume("pvc-a");
        NewVolume("pvc-b");
        NewVolume("pvc-c");
        WriteLease("pvc-a", Owner, "k8s-node-7", "hv02", Now.AddSeconds(90));
        WriteLease("pvc-b", Owner, "k8s-node-7", "hv02", Now.AddSeconds(-1));
        File.WriteAllText(VolumeFiles.LeasePath(Root, new VolumeKey(PoolNames.DefaultFolder, "pvc-c")), "{ not json");

        var live = await Volume(CliMode.Colour, "show", "--name", "pvc-a");
        var expired = await Volume(CliMode.Colour, "show", "--name", "pvc-b");
        var corrupt = await Volume(CliMode.Colour, "show", "--name", "pvc-c");

        Assert.Contains(Golden.Styled(CliStyle.Value, "live, expires 2026-12-02 12:01:30Z unless renewed"), live.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Dim, "EXPIRED at 2026-12-02 11:59:59Z (no longer holds the volume)"), expired.Output, StringComparison.Ordinal);
        Assert.Contains(CliWriter.Start(CliStyle.WarningText) + "UNREADABLE (", corrupt.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coloured_VmNamesFromHyperV_CantDriveTheConsole()
    {
        var path = NewVolume();
        _hyperV.AddVm("evil\u001b[2J\nfake line", VmState.Running, FakeHyperVHost.Disk(path));

        var run = await Volume(CliMode.Colour, "show", "--name", "pvc-a");

        Assert.DoesNotContain("\u001b[2J", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\nfake line", run.Output, StringComparison.Ordinal);
        Assert.Contains(@"evil\u001B[2J\u000Afake line", run.Output, StringComparison.Ordinal);
    }
}
