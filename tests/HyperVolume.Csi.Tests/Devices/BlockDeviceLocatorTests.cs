extern alias driver;

using System.Text.Json;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using HyperVolume.Csi.FakeAgent;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>CLAUDE.md "Guest disk lookup" steps 2–5 against the synthetic sysfs fixture (and the real capture, once there).</summary>
public sealed class BlockDeviceLocatorTests : IDisposable
{
    // CLAUDE.md "Host → guest disk mapping (verified)": this controller, disk at 0:0:0:2.
    private static readonly Guid ControllerA = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe");
    private static readonly Guid ControllerB = Guid.Parse("f8b3781b-1e82-4818-a1c3-63d806ec15bb");
    private static readonly Guid NetworkAdapter = Guid.Parse("2dd1ce17-079e-403c-b352-a1921ee207ee");
    private static readonly Guid Unprobed = Guid.Parse("7a9d8b2e-0c41-4f11-9e57-5f0d3c1b2a10");

    private const string ADevices = "devices/LNXSYSTM:00/LNXSYBUS:00/ACPI0004:00/VMBUS:00/39163581-238b-4ddc-bff0-8769639443fe";
    private const string BDevices = "devices/LNXSYSTM:00/LNXSYBUS:00/ACPI0004:00/VMBUS:00/f8b3781b-1e82-4818-a1c3-63d806ec15bb";

    private readonly SysfsFixture _sys = SysfsFixture.Synthetic();
    private readonly SysfsBlockDeviceLocator _locator;

    public BlockDeviceLocatorTests() => _locator = new SysfsBlockDeviceLocator(_sys.Root);

    public void Dispose() => _sys.Dispose();

    [LinuxFact]
    public void VerifiedController_Lun2_IsSdbOnHost0()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        Assert.Equal(new BlockDevice("sdb", "/dev/sdb", new DeviceNumber(8, 16), 0, 2), device);
        Assert.Equal("0:0:0:2", device.ScsiAddress);
        Assert.Equal(new DeviceFound(new DeviceNumber(8, 16)), device.ToRuleLocation().Value);
    }

    [LinuxFact]
    public void SameLunOnAnotherController_IsThatControllersDisk()
    {
        // Distractor: B also has a LUN 2. The controller decides, never the LUN alone or an sdX name.
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerB, 2).Value);
        Assert.Equal(("sdd", new DeviceNumber(8, 48), 1), (device.Name, device.Number, device.ScsiHost));
    }

    [LinuxFact]
    public void ClassId_IsComparedCaseInsensitivelyWithoutBraces()
    {
        // Controller B's class_id is upper case in the fixture.
        Assert.Contains("BA6163D9", _sys.ReadFile($"{BDevices}/class_id"), StringComparison.Ordinal);
        Assert.IsType<BlockDevice>(_locator.Locate(ControllerB, 0).Value);

        _sys.WriteFile($"{ADevices}/class_id", "ba6163d9-04a1-4d29-b605-72e2ffb1dc7f\n");
        Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
    }

    [LinuxFact]
    public void MissingController_IsNotLocated_AndMayAppear()
    {
        var failure = NotLocated(Guid.Parse("00000000-1111-2222-3333-444444444444"), 2);
        Assert.Equal(LocateFailureKind.ControllerMissing, failure.Kind);
        Assert.True(failure.MayAppear);
        Assert.False(failure.IsAmbiguous);
        Assert.Null(failure.ScsiHost);
    }

    [LinuxFact]
    public void NonScsiVmbusDevice_IsRefused()
    {
        var failure = NotLocated(NetworkAdapter, 0);
        Assert.Equal(LocateFailureKind.NotScsiController, failure.Kind);
        Assert.False(failure.MayAppear);
    }

    [LinuxFact]
    public void UnreadableClassId_IsNotAScsiController()
    {
        _sys.Delete($"{ADevices}/class_id");
        Assert.Equal(LocateFailureKind.NotScsiController, NotLocated(ControllerA, 2).Kind);
    }

    [LinuxFact]
    public void ControllerWithoutHost_IsNoScsiHost()
    {
        var failure = NotLocated(Unprobed, 0);
        Assert.Equal(LocateFailureKind.NoScsiHost, failure.Kind);
        Assert.True(failure.MayAppear);
    }

    [LinuxFact]
    public void TwoHostDirectories_AreAmbiguous()
    {
        _sys.CreateDirectory($"{ADevices}/host7");
        var failure = NotLocated(ControllerA, 2);
        Assert.Equal(LocateFailureKind.MultipleScsiHosts, failure.Kind);
        Assert.True(failure.IsAmbiguous);
        Assert.False(failure.MayAppear);
    }

    [LinuxFact]
    public void DirectoriesThatOnlyLookLikeHosts_AreIgnored()
    {
        _sys.CreateDirectory($"{ADevices}/hostx");
        _sys.CreateDirectory($"{ADevices}/host");
        _sys.WriteFile($"{ADevices}/host9", "a file, not a dir\n");
        Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
    }

    [LinuxFact]
    public void AbsentLun_IsLunAbsent_WithTheHostForTheRescan()
    {
        var failure = NotLocated(ControllerA, 3);
        Assert.Equal(LocateFailureKind.LunAbsent, failure.Kind);
        Assert.Equal(0, failure.ScsiHost);
        Assert.True(failure.MayAppear);
        Assert.Equal(new DeviceNotFound(), failure.ToRuleLocation().Value);
    }

    [LinuxFact]
    public void ScsiDeviceWithoutBlockDevice_IsNoBlockDevice()
    {
        _sys.Delete($"{ADevices}/host0/target0:0:0/0:0:0:2/block");
        Assert.Equal(LocateFailureKind.NoBlockDevice, NotLocated(ControllerA, 2).Kind);
    }

    [LinuxFact]
    public void TwoBlockDevices_AreAmbiguous()
    {
        _sys.WriteFile($"{ADevices}/host0/target0:0:0/0:0:0:2/block/sdz/dev", "8:208\n");
        var failure = NotLocated(ControllerA, 2);
        Assert.Equal(LocateFailureKind.MultipleBlockDevices, failure.Kind);
        Assert.True(failure.IsAmbiguous);
    }

    [LinuxFact]
    public void MalformedDevFile_IsUnreadable()
    {
        _sys.WriteFile($"{ADevices}/host0/target0:0:0/0:0:0:2/block/sdb/dev", "eight:sixteen\n");
        Assert.Equal(LocateFailureKind.Unreadable, NotLocated(ControllerA, 2).Kind);
    }

    [LinuxFact]
    public void ScsiDeviceUnderAnotherControllersHost_IsRefused()
    {
        // A forged class/scsi_device/0:0:0:3 that resolves into host1's tree: /sys/devices disagrees with the address.
        _sys.Link("class/scsi_device/0:0:0:3", $"../../{BDevices}/host1/target1:0:0/1:0:0:2/scsi_device/1:0:0:2");
        Assert.Equal(LocateFailureKind.WrongController, NotLocated(ControllerA, 3).Kind);
    }

    [LinuxFact]
    public void Rescan_WritesTheTargetedScanToTheControllersHostOnly()
    {
        var rescanned = Assert.IsType<Rescanned>(_locator.Rescan(ControllerA, 2).Value);
        Assert.Equal(0, rescanned.ScsiHost);
        Assert.Equal("0 0 2", _sys.ReadFile("class/scsi_host/host0/scan"));
        Assert.Equal("", _sys.ReadFile("class/scsi_host/host1/scan"));
    }

    [LinuxFact]
    public void Rescan_WithoutAScsiController_Fails()
    {
        Assert.IsType<RescanFailed>(_locator.Rescan(NetworkAdapter, 2).Value);
        Assert.IsType<RescanFailed>(_locator.Rescan(Unprobed, 2).Value);
    }

    [LinuxFact]
    public void Delete_RechecksMajorMinor_ThenWritesDelete()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        Assert.IsType<DeviceDeleted>(_locator.Delete(device).Value);
        Assert.Equal("1", _sys.ReadFile($"{ADevices}/host0/target0:0:0/0:0:0:2/delete"));
    }

    [LinuxFact]
    public void Delete_WhenTheAddressNowHoldsAnotherDevice_WritesNothing()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        _sys.WriteFile($"{ADevices}/host0/target0:0:0/0:0:0:2/block/sdb/dev", "8:64\n");
        var refused = Assert.IsType<DeviceDeleteRefused>(_locator.Delete(device).Value);
        Assert.Contains("8:64", refused.Reason, StringComparison.Ordinal);
        Assert.Equal("", _sys.ReadFile($"{ADevices}/host0/target0:0:0/0:0:0:2/delete"));
    }

    [LinuxFact]
    public void ReadSize_IsSysfsSectorsTimes512()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        Assert.Equal(new DeviceSize(2097152L * 512), _locator.ReadSize(device).Value);

        _sys.WriteFile($"{ADevices}/host0/target0:0:0/0:0:0:2/block/sdb/size", "junk\n");
        Assert.IsType<DeviceUnreadable>(_locator.ReadSize(device).Value);
    }

    [LinuxFact]
    public void RescanDevice_WritesOneToTheDevicesRescan()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        Assert.IsType<Rescanned>(_locator.RescanDevice(device).Value);
        Assert.Equal("1", _sys.ReadFile($"{ADevices}/host0/target0:0:0/0:0:0:2/rescan"));

        var sdd = Assert.IsType<BlockDevice>(_locator.Locate(ControllerB, 2).Value);
        Assert.IsType<RescanFailed>(_locator.RescanDevice(sdd).Value); // no rescan attribute in the fixture
    }

    [LinuxFact]
    public void Delete_WhenTheDeviceIsGone_WritesNothing()
    {
        var device = Assert.IsType<BlockDevice>(_locator.Locate(ControllerA, 2).Value);
        _sys.Delete($"{ADevices}/host0/target0:0:0/0:0:0:2/block");
        Assert.IsType<DeviceDeleteRefused>(_locator.Delete(device).Value);
        Assert.Equal("", _sys.ReadFile($"{ADevices}/host0/target0:0:0/0:0:0:2/delete"));
    }

    [LinuxTheory]
    [InlineData("8:16\n", 8u, 16u)]
    [InlineData("259:0", 259u, 0u)]
    [InlineData("", null, null)]
    [InlineData("8", null, null)]
    [InlineData("8:16:1", null, null)]
    [InlineData("-8:16", null, null)]
    public void ParseDeviceNumber(string text, uint? major, uint? minor)
    {
        var expected = major is null ? (DeviceNumber?)null : new DeviceNumber(major.Value, minor!.Value);
        Assert.Equal(expected, SysfsBlockDeviceLocator.ParseDeviceNumber(text));
    }

    [LinuxFact]
    public async Task Wait_PollsThenScansOnce_AndFindsTheDevice()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var locator = new AppearsAfterRescan(_locator, _sys);
        var options = new DeviceWaitOptions(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));

        var wait = locator.WaitForDeviceAsync(ControllerA, 2, options, clock, CancellationToken.None);
        await Drive(clock, wait, options.PollInterval);

        Assert.IsType<BlockDevice>((await wait).Value);
        Assert.Equal(1, locator.Rescans);
        Assert.InRange(clock.GetUtcNow() - ManualTimeProvider.AtDefaultStart().GetUtcNow(), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(32));
    }

    [LinuxFact]
    public async Task Wait_GivesUpAtTheBudget_AfterOneScan()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var locator = new CountingLocator(_locator);
        var options = new DeviceWaitOptions(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));

        var wait = locator.WaitForDeviceAsync(ControllerA, 3, options, clock, CancellationToken.None);
        await Drive(clock, wait, options.PollInterval);

        Assert.Equal(LocateFailureKind.LunAbsent, Assert.IsType<DeviceNotLocated>((await wait).Value).Kind);
        Assert.Equal(1, locator.Rescans);
        Assert.Equal("0 0 3", _sys.ReadFile("class/scsi_host/host0/scan"));
    }

    // A stall (paused VM, starved thread pool) carries one poll from before ScanAfter to past the budget: the planned
    // rescan must still happen, once, followed by a last look (CI run 47088720904: four looks, no rescan, Aborted).
    [LinuxFact]
    public async Task Wait_AStallPastTheBudget_BeforeTheScan_StillScansOnce_ThenGivesUp()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var options = new DeviceWaitOptions(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
        var locator = new StallingLocator(_locator, clock, stallOnLocate: 3, TimeSpan.FromSeconds(90));

        var wait = locator.WaitForDeviceAsync(ControllerA, 3, options, clock, CancellationToken.None);
        await Drive(clock, wait, options.PollInterval);

        Assert.Equal(LocateFailureKind.LunAbsent, Assert.IsType<DeviceNotLocated>((await wait).Value).Kind);
        Assert.Equal((4, 1), (locator.Locates, locator.Rescans));
        Assert.Equal("0 0 3", _sys.ReadFile("class/scsi_host/host0/scan"));
    }

    [LinuxFact]
    public async Task Wait_AStallPastTheBudget_BeforeTheScan_FindsTheDeviceTheScanBrings()
    {
        var clock = ManualTimeProvider.AtDefaultStart();
        var options = new DeviceWaitOptions(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500));
        var appears = new AppearsAfterRescan(_locator, _sys);
        var locator = new StallingLocator(appears, clock, stallOnLocate: 2, TimeSpan.FromSeconds(90));

        var wait = locator.WaitForDeviceAsync(ControllerA, 2, options, clock, CancellationToken.None);
        await Drive(clock, wait, options.PollInterval);

        Assert.IsType<BlockDevice>((await wait).Value);
        Assert.Equal((3, 1), (locator.Locates, appears.Rescans));
    }

    [LinuxFact]
    public async Task Wait_ScanAfterAtTheBudget_NeverScans_EvenAfterAStall()
    {
        // NodeUnstage's wait after its own rescan plans no second one.
        var clock = ManualTimeProvider.AtDefaultStart();
        var options = new DeviceWaitOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(250));
        var locator = new StallingLocator(_locator, clock, stallOnLocate: 2, TimeSpan.FromSeconds(10));

        var wait = locator.WaitForDeviceAsync(ControllerA, 3, options, clock, CancellationToken.None);
        await Drive(clock, wait, options.PollInterval);

        Assert.IsType<DeviceNotLocated>((await wait).Value);
        Assert.Equal((2, 0), (locator.Locates, locator.Rescans));
    }

    [LinuxFact]
    public async Task Wait_ReturnsAtOnce_OnAFailureThatCantFixItself()
    {
        var locator = new CountingLocator(_locator);
        var result = await locator.WaitForDeviceAsync(NetworkAdapter, 2, DeviceWaitOptions.Default, ManualTimeProvider.AtDefaultStart(), CancellationToken.None);
        Assert.Equal(LocateFailureKind.NotScsiController, Assert.IsType<DeviceNotLocated>(result.Value).Kind);
        Assert.Equal((1, 0), (locator.Locates, locator.Rescans));
    }

    [CapturedSysfsFact]
    public void CapturedSysfs_EveryScsiDiskIsFoundByItsControllerAndLun()
    {
        // Oracle: lsblk's HCTL and MAJ:MIN from the same guest. The controller is the VMBus device holding hostH.
        using var sys = SysfsFixture.Captured(SysfsFixture.CapturedTarball()!);
        var locator = new SysfsBlockDeviceLocator(sys.Root);
        using var lsblk = JsonDocument.Parse(File.ReadAllText(Path.Combine(sys.Extracted, "lsblk.json")));
        var checkedDisks = 0;
        foreach (var disk in lsblk.RootElement.GetProperty("blockdevices").EnumerateArray())
        {
            var hctl = disk.GetProperty("hctl").GetString()!.Split(':').Select(int.Parse).ToArray();
            var controller = Directory.GetDirectories(Path.Combine(sys.Root, "bus", "vmbus", "devices"))
                .SingleOrDefault(d => Directory.Exists(Path.Combine(d, $"host{hctl[0]}")));
            if (controller is null)
            {
                continue;
            }

            var device = Assert.IsType<BlockDevice>(locator.Locate(Guid.Parse(Path.GetFileName(controller)), hctl[3]).Value);
            Assert.Equal(disk.GetProperty("name").GetString(), device.Name);
            Assert.Equal(disk.GetProperty("maj:min").GetString(), device.Number.ToString());
            checkedDisks++;
        }

        Assert.True(checkedDisks >= 2, "the capture should include at least the OS disk and one data disk");
    }

    private DeviceNotLocated NotLocated(Guid controller, int lun) => Assert.IsType<DeviceNotLocated>(_locator.Locate(controller, lun).Value);

    /// <summary>Advances the clock one poll at a time (once the waiter is waiting) until it returns.</summary>
    private static async Task Drive(ManualTimeProvider clock, Task wait, TimeSpan step)
    {
        for (var i = 0; i < 1000 && !wait.IsCompleted; i++)
        {
            await AgentHarness.Eventually(() => wait.IsCompleted || clock.PendingTimers > 0, "the waiter to poll or finish");
            if (!wait.IsCompleted)
            {
                clock.Advance(step);
            }
        }
    }

    private class CountingLocator(IBlockDeviceLocator inner) : IBlockDeviceLocator
    {
        public int Locates { get; private set; }

        public int Rescans { get; private set; }

        public virtual LocateResult Locate(Guid vmbusId, int lun)
        {
            Locates++;
            return inner.Locate(vmbusId, lun);
        }

        public virtual RescanResult Rescan(Guid vmbusId, int lun)
        {
            Rescans++;
            return inner.Rescan(vmbusId, lun);
        }

        public DeviceDeleteResult Delete(BlockDevice device) => inner.Delete(device);

        public DeviceSizeResult ReadSize(BlockDevice device) => inner.ReadSize(device);

        public RescanResult RescanDevice(BlockDevice device) => inner.RescanDevice(device);
    }

    /// <summary>LUN 2's SCSI device is hidden until the rescan, then appears on the next poll.</summary>
    /// <summary>The clock jumps by <paramref name="stall"/> during the given lookup, as if the guest stalled there.</summary>
    private sealed class StallingLocator(IBlockDeviceLocator inner, ManualTimeProvider clock, int stallOnLocate, TimeSpan stall)
        : CountingLocator(inner)
    {
        public override LocateResult Locate(Guid vmbusId, int lun)
        {
            var result = base.Locate(vmbusId, lun);
            if (Locates == stallOnLocate)
            {
                clock.Advance(stall);
            }

            return result;
        }
    }

    private sealed class AppearsAfterRescan : CountingLocator
    {
        private const string Link = "class/scsi_device/0:0:0:2";
        private readonly SysfsFixture _sys;
        private readonly string _target;
        private bool _hidden;

        public AppearsAfterRescan(IBlockDeviceLocator inner, SysfsFixture sys)
            : base(inner)
        {
            _sys = sys;
            _target = new FileInfo(_sys.PathOf(Link)).LinkTarget!;
            _sys.Delete(Link);
            _hidden = true;
        }

        public override RescanResult Rescan(Guid vmbusId, int lun)
        {
            var result = base.Rescan(vmbusId, lun);
            if (_hidden)
            {
                _sys.Link(Link, _target);
                _hidden = false;
            }

            return result;
        }
    }
}
