using System.Reflection;

namespace HyperVolume.Csi.Ocfs2;

/// <summary>The OCFS2 driver's fixed names (plan 07 D10, D11). Nothing here is shared with <c>csi.hypervolume.io</c>.</summary>
public static class Ocfs2Driver
{
    /// <summary>The CSI driver name (CSIDriver, StorageClass provisioner, GetPluginInfo).</summary>
    public const string Name = "ocfs2.hypervolume.io";

    /// <summary>Topology key carrying the node's storage ID (the VHDX root's).</summary>
    public const string StorageTopologyKey = "ocfs2.hypervolume.io/storage";

    /// <summary>Topology key the StorageClass's allowedTopologies selects on; always <c>"true"</c>.</summary>
    public const string EnabledTopologyKey = "ocfs2.hypervolume.io/enabled";

    /// <summary>The node label an admin sets to opt a node in (the DaemonSet's nodeSelector).</summary>
    public const string NodeOptInLabel = "hypervolume.io/ocfs2";

    /// <summary>The StorageClass parameter for the number of OCFS2 node slots a volume is formatted for.</summary>
    public const string SlotsParameter = "ocfs2.hypervolume.io/slots";

    /// <summary>The only filesystem this driver serves.</summary>
    public const string FsType = "ocfs2";

    /// <summary>The ID's middle segment: <c>&lt;storageId&gt;/ocfs2/&lt;name&gt;</c>.</summary>
    public const string IdSegment = "ocfs2";

    /// <summary>Event source / reporting component.</summary>
    public const string Component = "hypervolume-ocfs2";

    public static string VendorVersion { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var informational = typeof(Ocfs2Driver).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return typeof(Ocfs2Driver).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}
