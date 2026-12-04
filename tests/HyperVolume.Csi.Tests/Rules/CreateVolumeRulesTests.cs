extern alias driver;

using driver::HyperVolume.Csi.Rules;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §5, CreateVolume: accessibility requirement and capacity range.</summary>
public sealed class CreateVolumeRulesTests
{
    private const string Here = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";
    private const string Elsewhere = "9a8b7c6d-0000-4000-8000-000000000001";
    private const string Key = CreateVolumeRules.TopologyKey;
    private const long MiB = Sizes.MiB;
    private const long GiB = Sizes.GiB;
    private const long TiB = Sizes.TiB;

    public static TheoryData<string?, string?, bool, string> TopologyCases => new()
    {
        // requisite segments, preferred segments ("key=value;key=value|next segment"; null = no requirement), local?, why
        { null, null, true, "no requirement → create locally" },
        { "", "", true, "requirement with no segments → as absent" },
        { $"{Key}={Here}", "", true, "requisite names this storage" },
        { "", $"{Key}={Here}", true, "only preferred, names this storage" },
        { $"{Key}={Elsewhere}|{Key}={Here}", $"{Key}={Elsewhere}", true, "one of several requisite segments" },
        { $"{Key}={Here.ToUpperInvariant()}", "", true, "storage ID compared case-insensitively" },
        { $"{Key}={Elsewhere}", $"{Key}={Elsewhere}", false, "only another storage → ResourceExhausted (reschedule)" },
        { "", $"{Key}={Elsewhere}", false, "only preferred, another storage" },
        { "topology.kubernetes.io/zone=a", "", false, "a segment without our key can't be satisfied" },
        { $"topology.kubernetes.io/zone=a;{Key}={Here}", "", true, "our key matches; another key alongside" },
    };

    [Theory]
    [MemberData(nameof(TopologyCases))]
    public void CheckTopology_FollowsTheTable(string? requisite, string? preferred, bool local, string why)
    {
        V1.TopologyRequirement? requirement = null;
        if (requisite is not null || preferred is not null)
        {
            requirement = new V1.TopologyRequirement();
            requirement.Requisite.AddRange(Segments(requisite));
            requirement.Preferred.AddRange(Segments(preferred));
        }

        var result = CreateVolumeRules.CheckTopology(requirement, Here).Value;

        Assert.True(local ? result is CreateLocally : result is TopologyRefused, why);
        if (result is TopologyRefused refused)
        {
            Assert.Equal(Grpc.Core.StatusCode.ResourceExhausted, refused.ToStatus().Code);
        }
    }

    public static TheoryData<long, long, string, long?, string> SizeCases => new()
    {
        // required_bytes, limit_bytes, fs, size (null = OutOfRange), why
        { 0, 0, "xfs", GiB, "plugin's choice: the 1 GiB default" },
        { 0, 500 * MiB, "xfs", 500 * MiB, "plugin's choice under a limit: the limit" },
        { 0, 100 * MiB, "xfs", null, "limit under the xfs minimum" },
        { 0, 4 * GiB, "xfs", GiB, "plugin's choice, generous limit: the default" },
        { 1, 0, "xfs", 300 * MiB, "tiny request raised to the xfs minimum" },
        { 100 * MiB, 400 * MiB, "xfs", 300 * MiB, "raised to the minimum within the limit" },
        { 100 * MiB, 299 * MiB, "xfs", null, "minimum doesn't fit the limit" },
        { 300 * MiB, 300 * MiB, "xfs", 300 * MiB, "exactly the minimum" },
        { 300 * MiB + 1, 0, "xfs", 301 * MiB, "rounded up to a whole MiB" },
        { 300 * MiB + 1, 300 * MiB + 2, "xfs", null, "rounding would pass the limit" },
        { GiB, GiB, "xfs", GiB, "required = limit" },
        { 2 * GiB, GiB, "xfs", null, "required > limit" },
        { 64 * TiB, 0, "xfs", 64 * TiB, "the largest volume" },
        { 64 * TiB + 1, 0, "xfs", null, "over 64 TiB" },
        { 0, 128 * TiB, "xfs", GiB, "huge limit, no requirement" },
        { -1, 0, "xfs", null, "negative required" },
        { 0, -1, "xfs", null, "negative limit" },
        { 1, 0, "ext4", 32 * MiB, "ext4 (M2): raised to its 32 MiB minimum" },
        { 0, 0, "ext4", GiB, "ext4 default" },
        { 1, 0, "btrfs", 3 * MiB, "any other fs: the agent's 3 MiB minimum" },
        { long.MaxValue, 0, "xfs", null, "no overflow on a huge request" },
    };

    [Theory]
    [MemberData(nameof(SizeCases))]
    public void ChooseSize_FollowsTheTable(long required, long limit, string fsType, long? expected, string why)
    {
        var result = CreateVolumeRules.ChooseSize(required, limit, fsType).Value;

        if (expected is null)
        {
            var refused = Assert.IsType<SizeOutOfRange>(result);
            Assert.Equal(Grpc.Core.StatusCode.OutOfRange, refused.ToStatus().Code);
        }
        else
        {
            var size = Assert.IsType<ChosenSize>(result).Bytes;
            Assert.True(expected == size, $"{why}: got {size}");
            Assert.Equal(0, size % MiB);
            Assert.True(size >= required);
            Assert.True(limit == 0 || size <= limit);
        }
    }

    private static IEnumerable<V1.Topology> Segments(string? spec)
    {
        if (string.IsNullOrEmpty(spec))
        {
            yield break;
        }

        foreach (var segment in spec.Split('|'))
        {
            var topology = new V1.Topology();
            foreach (var pair in segment.Split(';'))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                topology.Segments[pair[..eq]] = pair[(eq + 1)..];
            }

            yield return topology;
        }
    }
}
