using System.Reflection;

namespace HyperVolume.Agent.Hosting;

public static class AgentInfo
{
    public const string ServiceName = "HyperVolumeAgent";
    public const string DisplayName = "HyperVolume Agent";
    public const string EventLogSource = "HyperVolume Agent";

    /// <summary>Product version from Directory.Build.props, without build metadata.</summary>
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var informational = typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return informational?.Split('+')[0] ?? typeof(AgentInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    }
}
