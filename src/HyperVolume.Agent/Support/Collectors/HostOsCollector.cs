using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>host.os</c> → <c>host\os.json</c>: <c>Win32_OperatingSystem</c>, the <c>CurrentVersion</c> registry key (display
/// version, build, UBR, edition, Server/Server Core), uptime, time zone and whether a reboot is pending (presence only:
/// never the pending file names).
/// </summary>
public sealed class HostOsCollector : ISupportCollector
{
    public const string CurrentVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public string Name => "host.os";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var now = context.Time.GetUtcNow();
        var json = new JsonObject();
        var os = Collect.Rows(context, json, "win32OperatingSystem", @"root\cimv2",
            "SELECT Caption, Version, BuildNumber, OSArchitecture, InstallDate, LastBootUpTime, Locale, OSLanguage, OperatingSystemSKU FROM Win32_OperatingSystem",
            "Caption", "Version", "BuildNumber", "OSArchitecture", "InstallDate", "LastBootUpTime", "Locale", "OSLanguage", "OperatingSystemSKU");

        var registry = new JsonObject();
        foreach (var name in new[] { "ProductName", "DisplayVersion", "CurrentBuild", "UBR", "EditionID", "InstallationType" })
        {
            registry[name] = Collect.Registry(context, CurrentVersionKey, name);
        }

        json["currentVersion"] = registry;

        DateTimeOffset? lastBoot = null;
        if (os is [JsonObject first, ..] && first["LastBootUpTime"] is JsonValue boot && DateTimeOffset.TryParse(boot.ToString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
        {
            lastBoot = parsed;
            json["uptime"] = (now - parsed).ToString(@"d\.hh\:mm\:ss", System.Globalization.CultureInfo.InvariantCulture);
        }

        json["timeZone"] = new JsonObject { ["id"] = TimeZoneInfo.Local.Id, ["utcOffset"] = TimeZoneInfo.Local.GetUtcOffset(now).ToString() };

        var pending = new List<string>();
        if (context.System.Registry.GetSubKeyNames(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") is not null)
        {
            pending.Add("Component Based Servicing\\RebootPending");
        }

        if (context.System.Registry.GetSubKeyNames(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") is not null)
        {
            pending.Add("WindowsUpdate\\Auto Update\\RebootRequired");
        }

        if (context.System.Registry.GetValue(@"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations") is not null)
        {
            pending.Add("PendingFileRenameOperations");
        }

        json["rebootPending"] = new JsonObject { ["pending"] = pending.Count > 0, ["reasons"] = new JsonArray([.. pending.Select(p => (JsonNode)p)]) };
        output.Json("host/os.json", json);

        var caption = os is [JsonObject row, ..] ? row["Caption"]?.ToString() : registry["ProductName"]?.ToString();
        output.Fact(new OsFact(
            caption,
            registry["CurrentBuild"]?.ToString() ?? (os is [JsonObject r2, ..] ? r2["BuildNumber"]?.ToString() : null),
            registry["UBR"] is JsonValue ubr && ubr.TryGetValue<long>(out var u) ? u : null,
            registry["DisplayVersion"]?.ToString(),
            registry["InstallationType"]?.ToString(),
            lastBoot,
            pending));
        return Task.CompletedTask;
    }
}
