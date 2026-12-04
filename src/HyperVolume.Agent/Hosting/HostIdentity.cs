using System.Net.NetworkInformation;

namespace HyperVolume.Agent.Hosting;

/// <summary>Names of the Hyper-V host, resolved once at startup.</summary>
public sealed class HostIdentity
{
    public HostIdentity()
    {
        HostName = Environment.MachineName;
        HostFqdn = ResolveFqdn(HostName);
    }

    /// <summary>Given names (tests).</summary>
    internal HostIdentity(string hostName, string hostFqdn)
    {
        HostName = hostName;
        HostFqdn = hostFqdn;
    }

    public string HostName { get; }

    public string HostFqdn { get; }

    private static string ResolveFqdn(string fallback)
    {
        try
        {
            var properties = IPGlobalProperties.GetIPGlobalProperties();
            return string.IsNullOrEmpty(properties.DomainName)
                ? properties.HostName
                : $"{properties.HostName}.{properties.DomainName}";
        }
        catch (NetworkInformationException)
        {
            return fallback;
        }
    }
}
