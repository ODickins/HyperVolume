using System.Text;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>agent.install</c> → <c>agent\install.json</c>: the MSI products installed for the agent's fixed UpgradeCode
/// (<c>HKLM\SOFTWARE\Classes\Installer\UpgradeCodes\&lt;packed&gt;</c>, amendment 17), the agent exe's path, version,
/// size and SHA-256, and whether the Event Log source is registered. Skipped when no MSI install is found (the file is
/// still written).
/// </summary>
public sealed class AgentInstallCollector : ISupportCollector
{
    /// <summary>The MSI's UpgradeCode (<c>installer/HyperVolume.Installer/Package.wxs</c>): the same for every version.</summary>
    public const string UpgradeCode = "6b0c2a8e-5f31-4c47-9d2e-8a1f3b7c4e19";

    public string Name => "agent.install";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var registry = context.System.Registry;
        var products = new JsonArray();
        string? msiVersion = null;
        foreach (var packedProduct in registry.GetValueNames($@"SOFTWARE\Classes\Installer\UpgradeCodes\{Pack(Guid.Parse(UpgradeCode))}") ?? [])
        {
            var productKey = $@"SOFTWARE\Classes\Installer\Products\{packedProduct}";
            var properties = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\{packedProduct}\InstallProperties";
            var version = registry.GetValue(properties, "DisplayVersion") as string;
            msiVersion ??= version;
            products.Add(new JsonObject
            {
                ["productCode"] = Unpack(packedProduct)?.ToString("B").ToUpperInvariant(),
                ["productName"] = Collect.Registry(context, productKey, "ProductName"),
                ["version"] = version,
                ["installDate"] = Collect.Registry(context, properties, "InstallDate"),
                ["installLocation"] = Collect.Registry(context, properties, "InstallLocation"),
            });
        }

        var exe = context.Facts.Get<ServiceFact>()?.ExePath ?? context.System.Host.ProcessPath;
        var details = exe is null ? null : context.System.Host.File(exe);
        output.Json("agent/install.json", new JsonObject
        {
            ["upgradeCode"] = UpgradeCode,
            ["msiProducts"] = products,
            ["exe"] = details is null
                ? new JsonObject { ["path"] = exe, ["error"] = "couldn't be read" }
                : new JsonObject { ["path"] = details.Path, ["fileVersion"] = details.FileVersion, ["productVersion"] = details.ProductVersion, ["sizeBytes"] = details.SizeBytes, ["sha256"] = details.Sha256 },
            ["eventLogSourceRegistered"] = registry.GetSubKeyNames($@"SYSTEM\CurrentControlSet\Services\EventLog\Application\{AgentInfo.EventLogSource}") is not null,
        });
        output.Fact(new InstallFact(msiVersion, details?.FileVersion));
        if (products.Count == 0)
        {
            output.Skip("no MSI install of the agent was found (UpgradeCode not registered)");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// The Windows Installer "packed" form of a GUID, as its registry keys use it: the first three groups reversed, the
    /// last two groups' bytes each with their two hex digits swapped; upper case, no punctuation.
    /// </summary>
    public static string Pack(Guid guid)
    {
        var hex = guid.ToString("N").ToUpperInvariant();
        var packed = new StringBuilder(32);
        packed.Append(Reverse(hex[..8])).Append(Reverse(hex[8..12])).Append(Reverse(hex[12..16]));
        for (var i = 16; i < 32; i += 2)
        {
            packed.Append(hex[i + 1]).Append(hex[i]);
        }

        return packed.ToString();
    }

    /// <summary>The GUID a packed form stands for, or null when it isn't one.</summary>
    public static Guid? Unpack(string packed)
    {
        if (packed is not { Length: 32 } || !packed.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        var hex = new StringBuilder(32);
        hex.Append(Reverse(packed[..8])).Append(Reverse(packed[8..12])).Append(Reverse(packed[12..16]));
        for (var i = 16; i < 32; i += 2)
        {
            hex.Append(packed[i + 1]).Append(packed[i]);
        }

        return Guid.ParseExact(hex.ToString(), "N");
    }

    private static string Reverse(string text) => string.Create(text.Length, text, (span, t) =>
    {
        for (var i = 0; i < t.Length; i++)
        {
            span[i] = t[t.Length - 1 - i];
        }
    });
}
