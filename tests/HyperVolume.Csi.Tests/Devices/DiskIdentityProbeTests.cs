extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>The identity probe against the synthetic sysfs fixture (sdb: binary VPD + NAA wwid; sdd: text GUID wwid; sdc: nothing).</summary>
public sealed class DiskIdentityProbeTests : IDisposable
{
    private static readonly Guid ControllerA = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe");
    private static readonly Guid ControllerB = Guid.Parse("f8b3781b-1e82-4818-a1c3-63d806ec15bb");
    private const string SdbDisk = "{6B0C1F4E-2D7A-4C1B-9E3F-5A8D2C7B4E10}";
    private const string SddDisk = "{0F1E2D3C-4B5A-4978-8695-A4B3C2D1E0F9}";

    private readonly SysfsFixture _sys = SysfsFixture.Synthetic();
    private readonly TempFolder _dev = new();
    private readonly SysfsBlockDeviceLocator _locator;
    private readonly SysfsDiskIdentityProbe _probe;

    public DiskIdentityProbeTests()
    {
        _locator = new SysfsBlockDeviceLocator(_sys.Root);
        _probe = new SysfsDiskIdentityProbe(_sys.Root, _dev.Path);
    }

    public void Dispose()
    {
        _sys.Dispose();
        _dev.Dispose();
    }

    [LinuxFact]
    public void Sdb_ReadsEveryVpdDesignatorAndTheWwid()
    {
        var sources = _probe.Read(Device(ControllerA, 2));

        Assert.Equal(["vpd_pg83 naa", "vpd_pg83 vendor", "wwid"], sources.Select(s => s.Source));
        Assert.Equal("naa.600224801a2b3c4d5e6f708192a3b4c5", sources[2].Text);
    }

    [LinuxTheory]
    [InlineData(2, SdbDisk, "match", "sdb's own ID, in a binary VPD designator")]
    [InlineData(2, SddDisk, "notfound", "sdb shows only binary IDs: never a mismatch")]
    [InlineData(0, SdbDisk, "notfound", "no identity files at all")]
    public void OnControllerA_Compare(int lun, string expected, string outcome, string why) =>
        Assert.True(outcome == Outcome(Device(ControllerA, lun), expected), why);

    [LinuxTheory]
    [InlineData(2, SddDisk, "match", "sdd's text GUID")]
    [InlineData(2, SdbDisk, "mismatch", "sdd shows another disk's GUID as text")]
    [InlineData(0, SddDisk, "notfound", "sdc: no identity files")]
    public void OnControllerB_Compare(int lun, string expected, string outcome, string why) =>
        Assert.True(outcome == Outcome(Device(ControllerB, lun), expected), why);

    [LinuxFact]
    public void ByIdLinks_ToTheDevice_AreSources_PartitionsAndOtherDisksAreNot()
    {
        var byId = Directory.CreateDirectory(Path.Combine(_dev.Path, "disk", "by-id")).FullName;
        File.CreateSymbolicLink(Path.Combine(byId, "scsi-36b0c1f4e2d7a4c1b9e3f5a8d2c7b4e10"), "../../sdc");
        File.CreateSymbolicLink(Path.Combine(byId, "scsi-36b0c1f4e2d7a4c1b9e3f5a8d2c7b4e10-part1"), "../../sdc1");
        File.CreateSymbolicLink(Path.Combine(byId, "wwn-0x60022480aaaaaaaaaaaaaaaaaaaaaaaa"), "../../sdb");

        var sources = _probe.Read(Device(ControllerB, 0));

        Assert.Equal("by-id/scsi-36b0c1f4e2d7a4c1b9e3f5a8d2c7b4e10", Assert.Single(sources).Source);
        Assert.Equal("match", Outcome(Device(ControllerB, 0), SdbDisk));
    }

    [LinuxFact]
    public void MissingSysfsDevice_IsNoSources() =>
        Assert.Empty(_probe.Read(new BlockDevice("sdz", "/dev/sdz", new DeviceNumber(8, 240), 9, 9)));

    private BlockDevice Device(Guid controller, int lun) => Assert.IsType<BlockDevice>(_locator.Locate(controller, lun).Value);

    private string Outcome(BlockDevice device, string expected) => DiskIdentityRules.Compare(expected, _probe.Read(device)).Value switch
    {
        IdentityMatched => "match",
        IdentityMismatch => "mismatch",
        IdentityNotFound => "notfound",
        _ => "?",
    };
}
