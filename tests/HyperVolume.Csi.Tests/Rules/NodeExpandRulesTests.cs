extern alias driver;

using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §5, NodeExpandVolume (M2): the target size, the placement check and the mount the filesystem grows through.</summary>
public sealed class NodeExpandRulesTests
{
    private const long MiB = Sizes.MiB;
    private const long GiB = Sizes.GiB;
    private const long TiB = Sizes.TiB;

    public static TheoryData<long, long, string, string> SizeCases => new()
    {
        // required, limit, result ("device" = grow to the device, "<bytes>" = agent target, or a status code), why
        { 0, 0, "device", "no capacity_range: grow the filesystem to the device as it is" },
        { 2 * GiB, 0, $"{2 * GiB}", "required only" },
        { 2 * GiB, 4 * GiB, $"{2 * GiB}", "required within the limit" },
        { 0, 3 * GiB, $"{3 * GiB}", "limit only: grow to the limit" },
        { GiB + 1, 0, $"{GiB + MiB}", "rounded up to a whole MiB, as the agent does" },
        { GiB + 1, GiB + 2, "OutOfRange", "rounding would pass the limit" },
        { 2 * GiB, GiB, "OutOfRange", "required > limit" },
        { 64 * TiB, 0, $"{64 * TiB}", "the largest volume" },
        { 64 * TiB + 1, 0, "OutOfRange", "over 64 TiB" },
        { -1, 0, "InvalidArgument", "negative required" },
        { 0, -1, "InvalidArgument", "negative limit" },
        { long.MaxValue, 0, "OutOfRange", "no overflow" },
    };

    [Theory]
    [MemberData(nameof(SizeCases))]
    public void ChooseSize_FollowsTheTable(long required, long limit, string expected, string why)
    {
        var actual = NodeExpandRules.ChooseSize(required, limit).Value switch
        {
            ExpandToDevice => "device",
            ExpandTo to => to.Bytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CsiStatus status => status.Code.ToString(),
            _ => "?",
        };
        Assert.True(expected == actual, $"{why}: expected {expected}, got {actual}");
    }

    private static readonly Guid Vmbus = Guid.Parse("f8b3781b-1e82-4818-a1c3-63d806ec15bb");

    private static VolumeInfoResponse Info(bool toCaller = true, bool chain = false, bool throughChain = false, Guid? vmbus = null, int? lun = 3) => new()
    {
        Pool = "p",
        Name = "pvc-a",
        Path = "x",
        VirtualSizeBytes = GiB,
        FileSizeBytes = 1,
        LeaseOwnerVmId = null,
        LeaseOwnerVmName = null,
        LeaseOwnerHostName = null,
        LeaseExpiresUtc = null,
        Attached = toCaller,
        InCheckpointChain = chain,
        CheckpointChildCount = 0,
        AttachedToCaller = toCaller,
        AttachedThroughChain = throughChain,
        ControllerNumber = 0,
        ControllerLocation = lun,
        ControllerVmbusId = vmbus,
        AttachedPath = null,
    };

    public static TheoryData<string, VolumeInfoResponse, StatusCode?> PlacementCases => new()
    {
        // why, getVolume, expected (null = placement accepted)
        { "attached here directly, placed", Info(vmbus: Vmbus), null },
        { "in a checkpoint chain", Info(vmbus: Vmbus, chain: true), StatusCode.FailedPrecondition },
        { "attached here through a chain", Info(vmbus: Vmbus, throughChain: true), StatusCode.FailedPrecondition },
        { "not attached to this VM", Info(toCaller: false), StatusCode.FailedPrecondition },
        { "attached here, no VMBus ID", Info(vmbus: null), StatusCode.Aborted },
        { "attached here, no LUN", Info(vmbus: Vmbus, lun: null), StatusCode.Aborted },
    };

    [Theory]
    [MemberData(nameof(PlacementCases))]
    public void CheckPlacement_FollowsTheTable(string why, VolumeInfoResponse info, StatusCode? expected)
    {
        switch (NodeExpandRules.CheckPlacement(info).Value)
        {
            case ExpandPlacement placement:
                Assert.True(expected is null, why);
                Assert.Equal((Vmbus, 3), (placement.VmbusId, placement.Lun));
                break;
            case CsiStatus status:
                Assert.True(expected == status.Code, $"{why}: got {status.Code}");
                break;
        }
    }

    [Fact]
    public void CheckPlacement_Chain_NamesTheAgentCode()
    {
        var status = Assert.IsType<CsiStatus>(NodeExpandRules.CheckPlacement(Info(vmbus: Vmbus, chain: true)).Value);
        Assert.StartsWith("agent: inCheckpointChain:", status.Message, StringComparison.Ordinal);
    }

    public static TheoryData<string, string[], string[], string> MountCases => new()
    {
        // why, the device's mounts ("target options"), preferred targets, expected target or status code
        { "staging preferred", ["/s rw,relatime", "/t rw,relatime"], ["/s", "/t"], "/s" },
        { "volume path when no staging", ["/s rw,relatime", "/t rw,relatime"], ["/t"], "/t" },
        { "read-only publish: staging instead", ["/s rw,relatime", "/t ro,relatime"], ["/t"], "/s" },
        { "preferred missing: any read-write one", ["/x rw"], ["/s"], "/x" },
        { "only read-only mounts (remounted after errors)", ["/s ro,relatime", "/t ro"], ["/s"], "FailedPrecondition" },
        { "not mounted at all", [], ["/s"], "NotFound" },
        { "stacked: the topmost of a target", ["/s ro", "/s rw"], ["/s"], "/s" },
    };

    [Theory]
    [MemberData(nameof(MountCases))]
    public void ChooseMount_FollowsTheTable(string why, string[] mounts, string[] preferred, string expected)
    {
        var entries = mounts.Select(m => m.Split(' ')).Select(p => new DeviceMount(p[0], p[1])).ToList();
        var actual = NodeExpandRules.ChooseMount(entries, preferred).Value switch
        {
            GrowThrough through => through.Mount.Target,
            CsiStatus status => status.Code.ToString(),
            _ => "?",
        };
        Assert.True(expected == actual, $"{why}: expected {expected}, got {actual}");
    }

    [Fact]
    public void QuotaHint_SaysWhatHappensAndWhatToDo()
    {
        var message = NodeExpandRules.QuotaHint("agent: quotaExceeded: over", 2 * GiB);
        Assert.StartsWith("agent: quotaExceeded: over", message, StringComparison.Ordinal);
        Assert.Contains("FileSystemResizePending", message, StringComparison.Ordinal);
        Assert.Contains(Convert.ToString(2 * GiB, System.Globalization.CultureInfo.InvariantCulture), message, StringComparison.Ordinal);
    }
}
