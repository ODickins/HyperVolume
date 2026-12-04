using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>host.hardware</c> → <c>host\hardware.json</c>: computer system, processors, BIOS and baseboard (never a serial
/// number: only the named properties are queried), and free memory.
/// </summary>
public sealed class HostHardwareCollector : ISupportCollector
{
    public string Name => "host.hardware";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var json = new JsonObject();
        var system = Collect.Rows(context, json, "computerSystem", @"root\cimv2",
            "SELECT Manufacturer, Model, TotalPhysicalMemory, NumberOfProcessors, NumberOfLogicalProcessors, HypervisorPresent, Domain, PartOfDomain FROM Win32_ComputerSystem",
            "Manufacturer", "Model", "TotalPhysicalMemory", "NumberOfProcessors", "NumberOfLogicalProcessors", "HypervisorPresent", "Domain", "PartOfDomain");
        var cpus = Collect.Rows(context, json, "processors", @"root\cimv2",
            "SELECT Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed, VirtualizationFirmwareEnabled, SecondLevelAddressTranslationExtensions FROM Win32_Processor",
            "Name", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed", "VirtualizationFirmwareEnabled", "SecondLevelAddressTranslationExtensions");
        Collect.Rows(context, json, "bios", @"root\cimv2", "SELECT Manufacturer, SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS",
            "Manufacturer", "SMBIOSBIOSVersion", "ReleaseDate");
        Collect.Rows(context, json, "baseBoard", @"root\cimv2", "SELECT Manufacturer, Product FROM Win32_BaseBoard", "Manufacturer", "Product");
        Collect.Rows(context, json, "memory", @"root\cimv2", "SELECT FreePhysicalMemory, TotalVisibleMemorySize FROM Win32_OperatingSystem",
            "FreePhysicalMemory", "TotalVisibleMemorySize");
        if (system is null && cpus is null)
        {
            throw new InvalidOperationException($"neither Win32_ComputerSystem nor Win32_Processor could be read: {json["computerSystem"]?.ToJsonString()}");
        }

        output.Json("host/hardware.json", json);
        var cs = system is [JsonObject s, ..] ? s : null;
        output.Fact(new HardwareFact(
            cs?["Manufacturer"]?.ToString(),
            cs?["Model"]?.ToString(),
            cpus is [JsonObject c, ..] ? $"{c["Name"]} x{cpus.Count}" : null,
            cs?["TotalPhysicalMemory"] is JsonValue m && m.TryGetValue<long>(out var bytes) ? bytes : null,
            cs?["Domain"]?.ToString()));
        return Task.CompletedTask;
    }
}
