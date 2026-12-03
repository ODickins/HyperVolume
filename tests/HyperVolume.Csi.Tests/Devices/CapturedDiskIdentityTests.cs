extern alias driver;

using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>
/// The disk identity check against the real capture (<c>Fixtures/sysfs-captured/</c>, Ubuntu 26.04, kernel 7.0, Hyper-V
/// VM config version 12.0) and the host's <c>Get-VHD … DiskIdentifier</c> for each attached disk, recorded at capture
/// time. Hyper-V exposes the VHDX's disk identifier in VPD page 0x83 as a T10 vendor ID designator (binary code set):
/// <c>"MSFT    "</c> followed by the GUID's 16 bytes in Windows (mixed-endian) order. The NAA designator, <c>wwid</c>,
/// serial and by-id names carry only 12 of those bytes (bytes 0–5 and 10–15 after the NAA 6 + Microsoft OUI prefix),
/// so they can't confirm an ID on their own.
/// </summary>
public sealed class CapturedDiskIdentityTests
{
    private static readonly Guid Controller0 = Guid.Parse("d7650d5f-49d9-467a-b82d-d7f95bf46b19");
    private static readonly Guid Controller1 = Guid.Parse("0bfcbc7e-0d74-4b13-9e52-5dc2cee613de");

    /// <summary>Host side: <c>Get-VMHardDiskDrive</c> (controller, location) and <c>Get-VHD</c> <c>DiskIdentifier</c>.</summary>
    public static TheoryData<string, int, string> HostDisks => new()
    {
        { "0", 0, "488D43F5-3C14-4062-ACAF-92A24CF81DA2" },
        { "0", 2, "D65845CA-1E0C-48AA-8DF5-18E224E10419" },
        { "0", 3, "D3B27CE4-8E37-455B-BFE4-97D179907603" },
        { "1", 0, "772A78AE-8EDD-49B1-8889-8B524285FDA1" },
    };

    [CapturedSysfsTheory]
    [MemberData(nameof(HostDisks))]
    public void EveryDisk_MatchesItsHostDiskIdentifier_InTheT10Designator_MixedEndian(string controller, int lun, string diskIdentifier)
    {
        using var sys = SysfsFixture.Captured(SysfsFixture.CapturedTarball()!);
        using var dev = new TempFolder();
        var device = Locate(sys, controller, lun);

        var comparison = DiskIdentityRules.Compare(diskIdentifier, new SysfsDiskIdentityProbe(sys.Root, dev.Path).Read(device));

        var matched = Assert.IsType<IdentityMatched>(comparison.Value);
        Assert.Equal("vpd_pg83 t10", matched.Source);
        Assert.Equal("mixed-endian (binary)", matched.Encoding);
    }

    [CapturedSysfsTheory]
    [MemberData(nameof(HostDisks))]
    public void EveryDisk_NeverMatchesAnotherDisksIdentifier(string controller, int lun, string diskIdentifier)
    {
        using var sys = SysfsFixture.Captured(SysfsFixture.CapturedTarball()!);
        using var dev = new TempFolder();
        var sources = new SysfsDiskIdentityProbe(sys.Root, dev.Path).Read(Locate(sys, controller, lun));

        foreach (var other in HostDisks.Select(row => (string)row[2]).Where(id => id != diskIdentifier))
        {
            // Binary designators never give a mismatch (by design), so another disk's ID is "not found", never "matched".
            Assert.IsType<IdentityNotFound>(DiskIdentityRules.Compare(other, sources).Value);
        }
    }

    private static BlockDevice Locate(SysfsFixture sys, string controller, int lun) =>
        Assert.IsType<BlockDevice>(new SysfsBlockDeviceLocator(sys.Root).Locate(controller == "0" ? Controller0 : Controller1, lun).Value);
}
