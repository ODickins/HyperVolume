extern alias driver;

using driver::HyperVolume.Csi.Rules;
using AccessMode = driver::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §1/§4: filesystem volumes, single-node access modes, xfs and ext4 (M2).</summary>
public sealed class CapabilityRulesTests
{
    public enum Access
    {
        Mount,
        Block,
        None,
    }

    public static TheoryData<Access, AccessMode?, string, string?, string> Cases => new()
    {
        // access type, mode, fs_type, result (fs type, or null = refused), why
        { Access.Mount, AccessMode.SingleNodeWriter, "", "xfs", "empty fs_type → default xfs" },
        { Access.Mount, AccessMode.SingleNodeWriter, "xfs", "xfs", "RWO" },
        { Access.Mount, AccessMode.SingleNodeReaderOnly, "xfs", "xfs", "read-only single node" },
        { Access.Mount, AccessMode.SingleNodeSingleWriter, "xfs", "xfs", "RWOP" },
        { Access.Mount, AccessMode.SingleNodeMultiWriter, "xfs", "xfs", "single node, several writers" },
        { Access.Mount, AccessMode.SingleNodeWriter, "XFS", "xfs", "fs_type lowercased" },
        { Access.Mount, AccessMode.MultiNodeReaderOnly, "xfs", null, "ROX refused" },
        { Access.Mount, AccessMode.MultiNodeSingleWriter, "xfs", null, "multi node refused" },
        { Access.Mount, AccessMode.MultiNodeMultiWriter, "xfs", null, "RWX refused" },
        { Access.Mount, AccessMode.Unknown, "xfs", null, "UNKNOWN refused" },
        { Access.Mount, null, "xfs", null, "no access mode" },
        { Access.Mount, AccessMode.SingleNodeWriter, "ext4", "ext4", "ext4 (M2)" },
        { Access.Mount, AccessMode.SingleNodeReaderOnly, "EXT4", "ext4", "ext4 lowercased, read-only mode" },
        { Access.Mount, AccessMode.SingleNodeWriter, "btrfs", null, "unknown filesystem" },
        { Access.Block, AccessMode.SingleNodeWriter, "", null, "block volumes refused" },
        { Access.None, AccessMode.SingleNodeWriter, "", null, "no access type" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Check_FollowsTheTable(Access access, AccessMode? mode, string fsType, string? expectedFs, string why)
    {
        var result = CapabilityRules.Check(Capability(access, mode, fsType)).Value;

        if (expectedFs is null)
        {
            Assert.True(result is UnsupportedCapability, why);
            Assert.Equal(Grpc.Core.StatusCode.InvalidArgument, ((UnsupportedCapability)result!).ToStatus().Code);
        }
        else
        {
            var supported = Assert.IsType<SupportedCapability>(result);
            Assert.True(expectedFs == supported.FsType, why);
            Assert.Equal(mode, supported.Mode);
        }
    }

    [Fact]
    public void TheSwitch_EnablesEveryRecognisedFilesystem_AndEachHasFormatAndMountOptions()
    {
        Assert.Equal(FileSystems.Recognised.Order(), FileSystems.Enabled.Order());
        foreach (var fsType in FileSystems.Enabled)
        {
            Assert.NotNull(driver::HyperVolume.Csi.Devices.MkfsOptions.For(fsType, "/dev/sdx"));
            Assert.NotNull(driver::HyperVolume.Csi.Devices.MountOptions.For(fsType));
        }
    }

    [Fact]
    public void Check_NullCapability_IsRefused()
    {
        Assert.IsType<UnsupportedCapability>(CapabilityRules.Check(null).Value);
    }

    [Fact]
    public void CheckAll_NeedsAtLeastOne_AllSupported_AndOneFilesystem()
    {
        Assert.IsType<UnsupportedCapability>(CapabilityRules.CheckAll([]).Value);
        Assert.IsType<UnsupportedCapability>(CapabilityRules.CheckAll(null).Value);

        var ok = Assert.IsType<SupportedCapabilities>(CapabilityRules.CheckAll([
            Capability(Access.Mount, AccessMode.SingleNodeWriter, ""),
            Capability(Access.Mount, AccessMode.SingleNodeReaderOnly, "xfs"),
        ]).Value);
        Assert.Equal("xfs", ok.FsType);
        Assert.Equal(2, ok.Capabilities.Count);
        Assert.True(ok.Capabilities[1].IsReadOnlyMode);

        Assert.IsType<UnsupportedCapability>(CapabilityRules.CheckAll([
            Capability(Access.Mount, AccessMode.SingleNodeWriter, "xfs"),
            Capability(Access.Mount, AccessMode.MultiNodeMultiWriter, "xfs"),
        ]).Value);
    }

    internal static V1.VolumeCapability Capability(Access access, AccessMode? mode, string fsType)
    {
        var capability = new V1.VolumeCapability();
        switch (access)
        {
            case Access.Mount:
                capability.Mount = new V1.VolumeCapability.Types.MountVolume { FsType = fsType };
                break;
            case Access.Block:
                capability.Block = new V1.VolumeCapability.Types.BlockVolume();
                break;
        }

        if (mode is { } m)
        {
            capability.AccessMode = new V1.VolumeCapability.Types.AccessMode { Mode = m };
        }

        return capability;
    }
}
