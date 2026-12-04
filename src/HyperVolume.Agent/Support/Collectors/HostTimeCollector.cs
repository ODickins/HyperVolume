using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>host.time</c> → <c>host\time.json</c>: UTC and local time, the time zone, the W32Time service and its
/// configuration (<c>Type</c>, <c>NtpServer</c>). Leases need synchronised clocks; the view flags gross skew it can see.
/// </summary>
public sealed class HostTimeCollector : ISupportCollector
{
    public const string W32TimeParameters = @"SYSTEM\CurrentControlSet\Services\W32Time\Parameters";

    public string Name => "host.time";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var now = context.Time.GetUtcNow();
        var json = new JsonObject
        {
            ["utcNow"] = Collect.Iso(now),
            ["localNow"] = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).ToString("o", System.Globalization.CultureInfo.InvariantCulture),
            ["timeZone"] = new JsonObject { ["id"] = TimeZoneInfo.Local.Id, ["displayName"] = TimeZoneInfo.Local.DisplayName },
        };
        Collect.Rows(context, json, "w32TimeService", @"root\cimv2", "SELECT Name, State, StartMode FROM Win32_Service WHERE Name = 'W32Time'", "Name", "State", "StartMode");
        json["w32TimeParameters"] = new JsonObject
        {
            ["Type"] = Collect.Registry(context, W32TimeParameters, "Type"),
            ["NtpServer"] = Collect.Registry(context, W32TimeParameters, "NtpServer"),
        };
        output.Json("host/time.json", json);
        return Task.CompletedTask;
    }
}
