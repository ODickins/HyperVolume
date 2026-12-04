using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hyperv.host</c> → <c>hyperv\host.json</c>: the management service's default paths (paths only),
/// <c>vmms.exe</c>'s version and the Hyper-V features' install state. Skipped without the Hyper-V role.
/// (The host's supported VM configuration versions aren't collected: no read-only WMI query for them is verified.)
/// </summary>
public sealed class HyperVHostCollector : ISupportCollector
{
    public const string Namespace = @"root\virtualization\v2";

    public string Name => "hyperv.host";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var json = new JsonObject();
        switch (context.System.Cim.Query(Namespace, "SELECT DefaultExternalDataRoot, DefaultVirtualHardDiskPath FROM Msvm_VirtualSystemManagementServiceSettingData").Value)
        {
            case CimNotPresent missing:
                output.Skip($"the Hyper-V role isn't installed ({missing.What})");
                return Task.CompletedTask;
            case CimFailed failed:
                throw new InvalidOperationException($"Msvm_VirtualSystemManagementServiceSettingData: {failed.Message}");
            case CimRows rows:
                json["managementServiceSettings"] = new JsonArray([.. rows.Rows.Select(r => (JsonNode)Collect.Pick(r, "DefaultExternalDataRoot", "DefaultVirtualHardDiskPath"))]);
                break;
        }

        var vmms = context.System.Host.File(Path.Combine(Environment.SystemDirectory, "vmms.exe"));
        json["vmms"] = vmms is null ? null : new JsonObject { ["fileVersion"] = vmms.FileVersion, ["productVersion"] = vmms.ProductVersion };
        Collect.Rows(context, json, "features", @"root\cimv2", "SELECT Name, InstallState FROM Win32_OptionalFeature WHERE Name LIKE 'Microsoft-Hyper-V%'", "Name", "InstallState");
        json["supportedConfigurationVersions"] = "not collected";
        output.Json("hyperv/host.json", json);
        return Task.CompletedTask;
    }
}
