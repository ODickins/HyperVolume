using HyperVolume.Agent.HyperV;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

/// <summary>Uses the IDs from a real host: VM K3S, pvc-test-1.vhdx on SCSI 0:2, guest VMBus device 39163581-....</summary>
public sealed class ScsiControllerResolverTests
{
    private const string VmId = "9FB76E3E-96B6-475B-B29F-FC92DB5D87A1";
    private const string ControllerId = $@"Microsoft:{VmId}\160A801E-3AAD-4A5A-91A2-854B1EDE8044\0";
    private const string DriveId = $@"Microsoft:{VmId}\160A801E-3AAD-4A5A-91A2-854B1EDE8044\0\2\D";
    private const string VmbusIdAsReported = "{39163581-238B-4DDC-BFF0-8769639443FE}";
    private static readonly Guid VmbusId = Guid.Parse("39163581-238b-4ddc-bff0-8769639443fe");

    private readonly ListLogger<ScsiControllerResolver> _log = new();

    private ScsiControllerIndex Index(params ScsiControllerSetting[] controllers) => new ScsiControllerResolver(_log).Index(controllers);

    private static ScsiControllerSetting Real(string[]? identifiers = null) =>
        new(ControllerId, "0", identifiers ?? [VmbusIdAsReported]);

    [Fact]
    public void Resolve_ViaParent()
    {
        var controller = Index(Real()).Resolve("drive-id-without-the-usual-shape", ControllerId);

        Assert.NotNull(controller);
        Assert.Equal(ControllerId, controller.InstanceId);
        Assert.Equal(Guid.Parse(VmId), controller.VmId);
        Assert.Equal(0, controller.Number);
        Assert.Equal(VmbusId, controller.VmbusId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"Microsoft:00000000-0000-0000-0000-000000000001\not-a-controller")]
    public void Resolve_ViaInstanceIdPrefix_WhenParentIsMissingOrUnknown(string? parent)
    {
        var controller = Index(Real()).Resolve(DriveId, parent);

        Assert.Equal(ControllerId, controller?.InstanceId);
        Assert.Equal(VmbusId, controller?.VmbusId);
    }

    [Fact]
    public void Resolve_ParentWinsOverPrefix()
    {
        const string other = $@"Microsoft:{VmId}\AAAAAAAA-0000-0000-0000-000000000000\0";
        var index = Index(Real(), new ScsiControllerSetting(other, "1", ["{11111111-2222-3333-4444-555555555555}"]));

        Assert.Equal(other, index.Resolve(DriveId, other)?.InstanceId);
    }

    [Fact]
    public void Number_FollowsEnumerationOrder_WhenAddressIsEmpty_NotInstanceId()
    {
        // Real host (2026-12-03): both synthetic SCSI controllers have an empty Address; WMI lists 8EE92B72… first and
        // Get-VMScsiController calls it controller 0. Its InstanceID sorts after 55CEC170…, so an InstanceID tiebreak
        // reversed the numbering.
        const string vm = "94DAA7F0-9FFC-462B-8ED2-856E49445B2E";
        const string first = $@"Microsoft:{vm}\8EE92B72-9698-4FA3-B508-E672CC92264E\0";
        const string second = $@"Microsoft:{vm}\55CEC170-AFD5-455B-AACE-FEB0F6608882\0";
        var index = Index(
            new ScsiControllerSetting(first, null, ["{D7650D5F-49D9-467A-B82D-D7F95BF46B19}"]),
            new ScsiControllerSetting(second, "", ["{0BFCBC7E-0D74-4B13-9E52-5DC2CEE613DE}"]));

        var controllers = index.ForVm(Guid.Parse(vm));

        Assert.Equal([first, second], controllers.Select(c => c.InstanceId));
        Assert.Equal([0, 1], controllers.Select(c => c.Number));
        Assert.Equal(Guid.Parse("d7650d5f-49d9-467a-b82d-d7f95bf46b19"), controllers[0].VmbusId);
    }

    [Fact]
    public void Number_NumericAddressWins_OverEnumerationOrder()
    {
        const string a = $@"Microsoft:{VmId}\AAAAAAAA-0000-0000-0000-000000000000\0";
        const string b = $@"Microsoft:{VmId}\BBBBBBBB-0000-0000-0000-000000000000\0";
        var index = Index(
            new ScsiControllerSetting(a, "1", ["{11111111-2222-3333-4444-555555555555}"]),
            new ScsiControllerSetting(b, "0", ["{66666666-7777-8888-9999-000000000000}"]));

        Assert.Equal([b, a], index.ForVm(Guid.Parse(VmId)).Select(c => c.InstanceId));
    }

    [Fact]
    public void Resolve_DriveNotOnAScsiController_IsNull()
    {
        const string ideDrive = $@"Microsoft:{VmId}\83F8638B-8DCA-4152-9EDA-2CA8B33039B4\0\0\D";

        Assert.Null(Index(Real()).Resolve(ideDrive, $@"Microsoft:{VmId}\83F8638B-8DCA-4152-9EDA-2CA8B33039B4\0"));
    }

    [Theory]
    [InlineData(DriveId, ControllerId)]
    [InlineData(@"a\b\c\d", @"a\b")]
    [InlineData(@"Microsoft:x\2\D", null)] // nothing left but the VM part
    [InlineData(@"no-separators", null)]
    public void ControllerInstanceIdFromDrive_DropsLocationAndDriveSegments(string drive, string? expected) =>
        Assert.Equal(expected, ScsiControllerResolver.ControllerInstanceIdFromDrive(drive));

    [Fact]
    public void NormaliseVmbusId_StripsBraces_AndSerialisesLowercase()
    {
        var id = ScsiControllerResolver.NormaliseVmbusId([VmbusIdAsReported]);

        Assert.Equal(VmbusId, id);
        Assert.Equal("39163581-238b-4ddc-bff0-8769639443fe", id!.Value.ToString());
    }

    [Theory]
    [InlineData("39163581-238B-4DDC-BFF0-8769639443FE")]
    [InlineData(" {39163581-238b-4ddc-bff0-8769639443fe} ")]
    public void NormaliseVmbusId_AcceptsWithoutBracesAndPadded(string value) =>
        Assert.Equal(VmbusId, ScsiControllerResolver.NormaliseVmbusId([value]));

    [Fact]
    public void NormaliseVmbusId_TakesTheFirstEntry() =>
        Assert.Equal(VmbusId, ScsiControllerResolver.NormaliseVmbusId([VmbusIdAsReported, "{11111111-2222-3333-4444-555555555555}"]));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-guid")]
    [InlineData("{39163581-238B-4DDC-BFF0}")]
    [InlineData("{00000000-0000-0000-0000-000000000000}")]
    [InlineData("39163581238B4DDCBFF08769639443FE")] // not the D format
    public void NormaliseVmbusId_Malformed_IsNull(string value) =>
        Assert.Null(ScsiControllerResolver.NormaliseVmbusId([value]));

    [Fact]
    public void NormaliseVmbusId_MissingOrEmpty_IsNull()
    {
        Assert.Null(ScsiControllerResolver.NormaliseVmbusId(null));
        Assert.Null(ScsiControllerResolver.NormaliseVmbusId([]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("garbage")]
    public void Index_UnusableIdentifiers_GiveNullId_AndOneWarning(string? value)
    {
        string[] identifiers = value is null ? [] : [value];
        var resolver = new ScsiControllerResolver(_log);

        var first = resolver.Index([Real(identifiers)]).Resolve(DriveId, ControllerId);
        resolver.Index([Real(identifiers)]); // next reconcile cycle: no repeat

        Assert.NotNull(first);
        Assert.Equal(0, first.Number); // still a known SCSI controller, so its disks are still reported
        Assert.Null(first.VmbusId);
        var warning = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(ControllerId, warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Index_WarnsAgain_AfterTheIdWasFixedAndBrokeAgain()
    {
        var resolver = new ScsiControllerResolver(_log);

        resolver.Index([Real([])]);
        resolver.Index([Real()]);
        resolver.Index([Real([])]);

        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Warning));
    }

    [Fact]
    public void Index_NumbersControllersPerVm_ByAddressThenEnumerationOrder_AndDropsCheckpoints()
    {
        var otherVm = Guid.NewGuid();
        var index = Index(
            new ScsiControllerSetting($@"Microsoft:{VmId}\B\0", "1", [VmbusIdAsReported]),
            new ScsiControllerSetting($@"Microsoft:{VmId}\A\0", "1", [VmbusIdAsReported]),
            new ScsiControllerSetting($@"Microsoft:{VmId}\C\0", "0", [VmbusIdAsReported]),
            new ScsiControllerSetting($@"Microsoft:{otherVm}\Z\0", "5", [VmbusIdAsReported]),
            new ScsiControllerSetting(@"Microsoft:Definition\Default", "0", [VmbusIdAsReported]));

        // Equal Address: B before A, as listed (enumeration order), never re-sorted by InstanceID.
        Assert.Equal([@"\C\0", @"\B\0", @"\A\0"], index.ForVm(Guid.Parse(VmId)).Select(c => c.InstanceId[^4..]));
        Assert.Equal([0, 1, 2], index.ForVm(Guid.Parse(VmId)).Select(c => c.Number));
        Assert.Equal(0, Assert.Single(index.ForVm(otherVm)).Number);
    }
}
