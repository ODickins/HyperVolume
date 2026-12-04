extern alias driver;

using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §5/§12: volume health (the M2 "VolumeCondition", served by NodeGetVolumeHealth in CSI v1.14).</summary>
public sealed class VolumeHealthRulesTests
{
    private const string Mine = "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11";
    private const string Other = "0a4bd1f2-7e9c-4c39-8a55-1f2e3d4c5b6a";

    public static TheoryData<bool?, bool, bool?, bool, string?, string, string> Cases => new()
    {
        // device exists, EIO, all mounts ro, chain, node storage, expected "Status Reason, …" ("" = healthy), why
        { true, false, false, false, Mine, "", "healthy" },
        { null, false, null, false, null, "", "nothing known here: never adverse" },
        { true, false, null, false, Mine, "", "device known, no mounts: not read-only" },
        { false, false, false, false, Mine, "Inaccessible DeviceMissing", "device gone underneath the mount" },
        { true, true, true, false, Mine, "Inaccessible FilesystemIoError", "xfs shut down (EIO wins over read-only)" },
        { true, false, true, false, Mine, "Degraded FilesystemReadOnly", "remounted read-only after errors" },
        { true, false, false, false, Other, "Degraded StorageIdChanged", "the node's storage ID is no longer the volume's" },
        { true, false, false, false, Mine.ToUpperInvariant(), "", "storage IDs compare case-insensitively" },
        { true, false, false, true, Mine, "Degraded InCheckpointChain", "chained by a checkpoint (cached handshake)" },
        { false, true, null, true, Other, "Inaccessible DeviceMissing, Inaccessible FilesystemIoError, Degraded StorageIdChanged, Degraded InCheckpointChain", "every problem, once each" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Evaluate_FollowsTheTable(bool? exists, bool ioError, bool? readOnly, bool chain, string? nodeStorage, string expected, string why)
    {
        var entries = VolumeHealthRules.Evaluate(new VolumeHealthFacts(exists, ioError, readOnly, chain, Mine, nodeStorage));

        Assert.True(expected == string.Join(", ", entries.Select(e => $"{e.Status} {e.Reason}")), why);
        Assert.All(entries, e => Assert.False(string.IsNullOrWhiteSpace(e.Message)));
        Assert.Equal(entries.Count, entries.Select(e => (e.Status, e.Reason)).Distinct().Count());
    }
}
