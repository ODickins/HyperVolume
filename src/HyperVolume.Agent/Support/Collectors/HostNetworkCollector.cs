using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>host.network</c> → <c>host\network.json</c>: adapters (<c>MSFT_NetAdapter</c>, named properties only: no MAC address) and their IP
/// addresses. Guests don't use the network for HyperVolume; this helps recreate a cluster's setup.
/// </summary>
public sealed class HostNetworkCollector : ISupportCollector
{
    private const string Namespace = @"root\StandardCimv2";

    public string Name => "host.network";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        // SELECT * and pick (C4): LinkSpeed and DriverVersion are PowerShell script properties, not CIM ones, and naming a
        // property the class doesn't have fails the whole query. Absent properties are simply not written.
        if (Collect.Query(context, Namespace, "SELECT * FROM MSFT_NetAdapter", out var problem) is not { } adapters)
        {
            throw new InvalidOperationException($"MSFT_NetAdapter: {problem}");
        }

        var addresses = Collect.Query(context, Namespace, "SELECT * FROM MSFT_NetIPAddress", out var addressProblem) ?? [];
        var json = new JsonObject
        {
            ["adapters"] = new JsonArray([.. adapters.Select(a =>
            {
                var adapter = Collect.Pick(a, "Name", "InterfaceDescription", "InterfaceIndex", "Speed", "ReceiveLinkSpeed", "TransmitLinkSpeed",
                    "DriverVersionString", "DriverDescription", "MediaConnectState", "InterfaceOperationalStatus", "Virtual", "MtuSize");
                var index = Collect.Number(a, "InterfaceIndex");
                adapter["ipAddresses"] = new JsonArray([.. addresses
                    .Where(ip => Collect.Number(ip, "InterfaceIndex") == index)
                    .Select(ip => (JsonNode)Collect.Pick(ip, "IPAddress", "IPv4Address", "IPv6Address", "PrefixLength", "AddressFamily"))]);
                return (JsonNode)adapter;
            })]),
        };
        if (addressProblem is not null)
        {
            json["ipAddressError"] = addressProblem;
        }

        output.Json("host/network.json", json);
        return Task.CompletedTask;
    }
}
