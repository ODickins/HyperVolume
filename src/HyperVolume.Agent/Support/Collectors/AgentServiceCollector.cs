using System.Buffers.Binary;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>agent.service</c> → <c>agent\service.json</c>: the <c>HyperVolumeAgent</c> service (<c>Win32_Service</c>), its
/// failure actions (the service's <c>FailureActions</c> registry value, as <c>sc qfailure</c> shows), the process's
/// start time and working set when running, and whether the instance mutex exists (opened, never acquired: amendment
/// 18). Skipped when the service isn't installed. Read-only: no service control.
/// </summary>
public sealed class AgentServiceCollector : ISupportCollector
{
    public const string ServiceKey = $@"SYSTEM\CurrentControlSet\Services\{AgentInfo.ServiceName}";

    public string Name => "agent.service";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var mutex = context.System.Host.InstanceMutex();
        if (Collect.Query(context, @"root\cimv2",
                $"SELECT Name, State, Status, StartMode, StartName, PathName, ProcessId, ExitCode, ServiceSpecificExitCode FROM Win32_Service WHERE Name = '{AgentInfo.ServiceName}'",
                out var problem) is not { } rows)
        {
            throw new InvalidOperationException($"Win32_Service: {problem}");
        }

        if (rows.Count == 0)
        {
            output.Skip($"the {AgentInfo.ServiceName} service isn't installed");
            output.Fact(new ServiceFact(false, null, null, null, mutex));
            return Task.CompletedTask;
        }

        var row = rows[0];
        var json = Collect.Pick(row, "Name", "State", "Status", "StartMode", "StartName", "PathName", "ProcessId", "ExitCode", "ServiceSpecificExitCode");
        json["failureActions"] = context.System.Registry.GetValue(ServiceKey, "FailureActions") is byte[] blob ? FailureActions(blob) : null;
        json["failureActionsOnNonCrashFailures"] = Collect.Registry(context, ServiceKey, "FailureActionsOnNonCrashFailures");
        var pid = Collect.Number(row, "ProcessId");
        if (pid is > 0 && context.System.Host.Process((int)pid.Value) is { } process)
        {
            json["process"] = new JsonObject { ["startTimeUtc"] = Collect.Iso(process.StartTimeUtc), ["workingSetBytes"] = process.WorkingSetBytes };
        }

        json["instanceMutex"] = mutex.ToString();
        output.Json("agent/service.json", json);
        output.Fact(new ServiceFact(true, Collect.Text(row, "State"), Collect.Text(row, "StartMode"), pid, mutex, ExePath(Collect.Text(row, "PathName"))));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The registry's <c>SERVICE_FAILURE_ACTIONS</c> blob: reset period (s), then <c>cActions</c> × (type, delay ms) after
    /// a 20-byte header. <b>Verify on a real host</b> against <c>sc qfailure HyperVolumeAgent</c>.
    /// </summary>
    public static JsonObject FailureActions(byte[] blob)
    {
        ArgumentNullException.ThrowIfNull(blob);
        const int Header = 20;
        if (blob.Length < Header)
        {
            return new JsonObject { ["unparsed"] = Convert.ToHexString(blob) };
        }

        var count = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(12));
        var actions = new JsonArray();
        for (var i = 0; i < count && Header + ((i + 1) * 8) <= blob.Length; i++)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(Header + (i * 8)));
            var delay = BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(Header + (i * 8) + 4));
            actions.Add(new JsonObject
            {
                ["type"] = type switch { 0 => "none", 1 => "restart", 2 => "reboot", 3 => "runCommand", _ => type.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                ["delayMs"] = (long)delay,
            });
        }

        return new JsonObject { ["resetPeriodSeconds"] = (long)BinaryPrimitives.ReadUInt32LittleEndian(blob), ["actions"] = actions };
    }

    /// <summary>The executable in a service's <c>PathName</c> (quoted, or up to <c>.exe</c>), or null.</summary>
    public static string? ExePath(string? pathName)
    {
        if (string.IsNullOrWhiteSpace(pathName))
        {
            return null;
        }

        var text = pathName.Trim();
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end > 1 ? text[1..end] : null;
        }

        var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? text[..(exe + 4)] : text;
    }
}
