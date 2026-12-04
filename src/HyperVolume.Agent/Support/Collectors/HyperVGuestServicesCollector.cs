using System.Globalization;
using System.Text.Json.Nodes;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hyperv.guestservices</c> → <c>hyperv\guest-services.json</c>: whether the agent port's service GUID is registered
/// under <c>GuestCommunicationServices</c> (and its <c>ElementName</c>); every other entry's GUID only.
/// </summary>
public sealed class HyperVGuestServicesCollector : ISupportCollector
{
    public const string Key = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Virtualization\GuestCommunicationServices";

    public string Name => "hyperv.guestservices";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.System.Registry.GetSubKeyNames(Key) is not { } entries)
        {
            output.Skip("GuestCommunicationServices doesn't exist (no Hyper-V role)");
            return Task.CompletedTask;
        }

        var port = context.AgentSettings.Agent.Port;
        var ours = HyperVServiceId.FromPort((uint)port).ToString("D");
        var registered = entries.FirstOrDefault(e => string.Equals(e, ours, StringComparison.OrdinalIgnoreCase));
        output.Json("hyperv/guest-services.json", new JsonObject
        {
            ["agentPort"] = port,
            ["agentServiceId"] = ours,
            ["registered"] = registered is not null,
            ["elementName"] = registered is null ? null : Collect.Registry(context, $@"{Key}\{registered}", "ElementName"),
            ["otherServiceIds"] = new JsonArray([.. entries
                .Where(e => !string.Equals(e, ours, StringComparison.OrdinalIgnoreCase))
                .Select(e => Guid.TryParse(e, out var g) ? g.ToString("D") : $"(not a GUID: {e.Length.ToString(CultureInfo.InvariantCulture)} characters)")
                .Select(e => (JsonNode)e)]),
        });
        return Task.CompletedTask;
    }
}
