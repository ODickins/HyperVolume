using System.Collections.Frozen;
using Csi.V1;
using Grpc.Core;
using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Rules;

/// <summary>The filesystems the driver knows, and the single switch that enables each (design §1: xfs since M1, ext4 since M2).</summary>
public static class FileSystems
{
    public const string Xfs = "xfs";

    public const string Ext4 = "ext4";

    /// <summary>An empty <c>fs_type</c> means this.</summary>
    public const string Default = Xfs;

    /// <summary>Recognised by name (a clear "not yet" message instead of "unknown").</summary>
    public static FrozenSet<string> Recognised { get; } = FrozenSet.Create(StringComparer.Ordinal, Xfs, Ext4);

    /// <summary>The switch: every filesystem the driver makes, mounts and grows (ext4 joined in M2, Stage 10).</summary>
    public static FrozenSet<string> Enabled { get; } = FrozenSet.Create(StringComparer.Ordinal, Xfs, Ext4);

    /// <summary>
    /// The smallest volume CreateVolume will make for <paramref name="fsType"/>: xfs 300 MiB (mkfs.xfs refuses smaller
    /// filesystems), ext4 32 MiB (room for its 4 MiB journal with 4 KiB blocks), otherwise the agent's own minimum (3 MiB).
    /// </summary>
    public static long MinimumSizeBytes(string fsType) => fsType switch
    {
        Xfs => 300 * Sizes.MiB,
        Ext4 => 32 * Sizes.MiB,
        _ => Sizes.AgentMinimumBytes,
    };
}

/// <summary>Byte sizes the rules use.</summary>
public static class Sizes
{
    public const long MiB = 1024L * 1024L;

    public const long GiB = 1024L * MiB;

    public const long TiB = 1024L * GiB;

    /// <summary>The agent's largest volume (CLAUDE.md "Volume requests": create, 1 byte..64 TiB).</summary>
    public const long AgentMaximumBytes = 64 * TiB;

    /// <summary>The agent rounds every size up to a whole MiB, at least this.</summary>
    public const long AgentMinimumBytes = 3 * MiB;
}

/// <summary>One volume capability the driver supports.</summary>
/// <param name="FsType">Lowercase; the default (<see cref="FileSystems.Default"/>) when the request left it empty.</param>
public sealed record SupportedCapability(string FsType, AccessMode Mode)
{
    public bool IsReadOnlyMode => Mode == AccessMode.SingleNodeReaderOnly;
}

/// <summary>Every capability in a request is supported, and they agree on one filesystem.</summary>
public sealed record SupportedCapabilities(string FsType, IReadOnlyList<SupportedCapability> Capabilities);

/// <summary>A capability the driver doesn't support (or a missing one). Create/Stage answer <c>InvalidArgument</c>.</summary>
public sealed record UnsupportedCapability(string Reason)
{
    public CsiStatus ToStatus() => new(StatusCode.InvalidArgument, Reason);
}

public union CapabilityCheck(SupportedCapability, UnsupportedCapability);

public union CapabilitiesCheck(SupportedCapabilities, UnsupportedCapability);

/// <summary>
/// Design §1 and §4: filesystem volumes only (no block); access modes <c>SINGLE_NODE_WRITER</c>,
/// <c>SINGLE_NODE_READER_ONLY</c>, <c>SINGLE_NODE_SINGLE_WRITER</c>, <c>SINGLE_NODE_MULTI_WRITER</c>; every
/// <c>MULTI_NODE_*</c> mode (and <c>UNKNOWN</c>) refused; filesystems per <see cref="FileSystems.Enabled"/>.
/// </summary>
public static class CapabilityRules
{
    public static FrozenSet<AccessMode> AllowedModes { get; } = FrozenSet.Create(
        AccessMode.SingleNodeWriter,
        AccessMode.SingleNodeReaderOnly,
        AccessMode.SingleNodeSingleWriter,
        AccessMode.SingleNodeMultiWriter);

    public static CapabilityCheck Check(VolumeCapability? capability)
    {
        if (capability is null)
        {
            return new UnsupportedCapability("a volume capability is missing");
        }

        switch (capability.AccessTypeCase)
        {
            case VolumeCapability.AccessTypeOneofCase.Block:
                return new UnsupportedCapability("block volumes aren't supported (filesystem volumes only)");
            case VolumeCapability.AccessTypeOneofCase.None:
                return new UnsupportedCapability("the volume capability has no access type (mount or block)");
        }

        if (capability.AccessMode is null)
        {
            return new UnsupportedCapability("the volume capability has no access mode");
        }

        var mode = capability.AccessMode.Mode;
        if (!AllowedModes.Contains(mode))
        {
            return new UnsupportedCapability($"access mode {mode} isn't supported (single-node modes only)");
        }

        var fsType = string.IsNullOrEmpty(capability.Mount.FsType) ? FileSystems.Default : capability.Mount.FsType.ToLowerInvariant();
        if (!FileSystems.Enabled.Contains(fsType))
        {
            return FileSystems.Recognised.Contains(fsType)
                ? new UnsupportedCapability($"filesystem type '{fsType}' isn't supported yet")
                : new UnsupportedCapability($"filesystem type '{fsType}' isn't supported");
        }

        return new SupportedCapability(fsType, mode);
    }

    /// <summary>A request's capability list (CreateVolume, ValidateVolumeCapabilities): at least one, all supported, one filesystem.</summary>
    public static CapabilitiesCheck CheckAll(IReadOnlyCollection<VolumeCapability>? capabilities)
    {
        if (capabilities is null || capabilities.Count == 0)
        {
            return new UnsupportedCapability("volume capabilities are missing");
        }

        var supported = new List<SupportedCapability>(capabilities.Count);
        foreach (var capability in capabilities)
        {
            switch (Check(capability))
            {
                case SupportedCapability ok:
                    supported.Add(ok);
                    break;
                case UnsupportedCapability refused:
                    return refused;
            }
        }

        var fsTypes = supported.Select(c => c.FsType).Distinct(StringComparer.Ordinal).ToList();
        if (fsTypes.Count > 1)
        {
            return new UnsupportedCapability($"the capabilities ask for different filesystem types ({string.Join(", ", fsTypes)})");
        }

        return new SupportedCapabilities(fsTypes[0], supported);
    }
}
