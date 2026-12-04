using System.Reflection;

namespace HyperVolume.Csi.Services;

public static class PluginInfo
{
    /// <summary>The CSI driver name (CSIDriver object, registration path, topology key prefix).</summary>
    public const string Name = "csi.hypervolume.io";

    /// <summary>The product <c>Version</c> from Directory.Build.props, without the SDK's <c>+&lt;commit&gt;</c> suffix.</summary>
    public static string VendorVersion { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var informational = typeof(PluginInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrEmpty(informational))
        {
            return typeof(PluginInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}
