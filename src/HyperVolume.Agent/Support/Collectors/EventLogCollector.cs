using System.Text.Json.Nodes;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>eventlog.*</c> → <c>eventlog\&lt;file&gt;.json</c>: one channel's events of the last <c>--log-days</c> (7 by default),
/// newest first, at most <see cref="MaxEvents"/>: time (UTC), ID, level, provider, rendered message (scrubbed when
/// written, like everything else). The Hyper-V VMMS and Worker channels keep only events naming a VM in scope (by name
/// or ID; amendment 7) unless <c>--all-vms</c>. A channel that isn't registered here is skipped. One collector per
/// channel, so a hung channel times out alone.
/// </summary>
public sealed class EventLogCollector(string name, string file, string channel, string? provider = null, bool errorsAndWarningsOnly = false, bool onlyScopedVms = false) : ISupportCollector
{
    public const int MaxEvents = 2000;

    public static readonly TimeSpan MinimumTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Every channel the snapshot reads (amendment 24 adds StorageVSP).</summary>
    public static IReadOnlyList<EventLogCollector> All { get; } =
    [
        new("eventlog.hypervolume", "hypervolume.json", "Application", provider: AgentInfo.EventLogSource),
        new("eventlog.hyperv-vmms", "hyperv-vmms.json", "Microsoft-Windows-Hyper-V-VMMS-Admin", onlyScopedVms: true),
        new("eventlog.hyperv-worker", "hyperv-worker.json", "Microsoft-Windows-Hyper-V-Worker-Admin", onlyScopedVms: true),
        new("eventlog.hyperv-storagevsp", "hyperv-storagevsp.json", "Microsoft-Windows-Hyper-V-StorageVSP-Admin"),
        new("eventlog.failoverclustering", "failoverclustering.json", "Microsoft-Windows-FailoverClustering/Operational"),
        new("eventlog.system", "system.json", "System", errorsAndWarningsOnly: true),
    ];

    /// <summary>
    /// True when <paramref name="message"/> names the VM: its ID anywhere (any case), or its name as a whole token (not
    /// inside a longer name: a VM called "a" doesn't match every message; S9).
    /// </summary>
    public static bool NamesVm(string message, string vmName, Guid vmId)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.Contains(vmId.ToString("D"), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrEmpty(vmName))
        {
            return false;
        }

        static bool NamePart(char c) => char.IsLetterOrDigit(c) || c is '-' or '_' or '.';
        for (var at = message.IndexOf(vmName, StringComparison.OrdinalIgnoreCase); at >= 0; at = message.IndexOf(vmName, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + vmName.Length;
            if ((at == 0 || !NamePart(message[at - 1])) && (end == message.Length || !NamePart(message[end]) || (message[end] == '.' && (end + 1 == message.Length || !NamePart(message[end + 1])))))
            {
                return true;
            }
        }

        return false;
    }

    public string Name => name;

    public string Channel => channel;

    public TimeSpan Timeout(SupportContext context) => HyperVolumePoolsCollector.Max(context.Options.CollectorTimeout, MinimumTimeout);

    public async Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Options.NoEventLog)
        {
            output.Skip("--no-eventlog");
            return;
        }

        var since = context.Time.GetUtcNow() - TimeSpan.FromDays(context.Options.LogDays ?? SupportOptions.DefaultEventLogDays);
        var query = new EventQuery(channel, since, MaxEvents, provider, errorsAndWarningsOnly);
        switch (context.System.EventLog.Read(query, cancellationToken).Value)
        {
            case EventChannelMissing:
                output.Skip($"the event log channel '{channel}' isn't registered on this host");
                output.Fact(new EventLogFact(channel, CollectorStatus.Skipped, 0));
                return;
            case EventReadFailed failed:
                throw new InvalidOperationException($"{channel}: {failed.Message}");
            case SupportEvents read:
                var events = read.Events;
                string? filter = null;
                if (onlyScopedVms && !context.Options.AllVms)
                {
                    var scope = await context.VmScopeAsync(cancellationToken).ConfigureAwait(false);
                    if (scope.Listing is null)
                    {
                        // C9: without a listing the scope is unknown; keep the events rather than drop them all, and say so.
                        filter = $"not filtered: this host's VMs couldn't be listed ({scope.Problem})";
                        output.Note($"{channel}: events not filtered to HyperVolume's VMs (the VM listing failed)");
                    }
                    else
                    {
                        events = [.. events.Where(e => e.Message is { } m && scope.InScope.Any(vm => NamesVm(m, vm.Name, vm.Id)))];
                        filter = $"only events naming one of the {scope.InScope.Count} VM(s) in scope by whole name or ID ({read.Events.Count - events.Count} other event(s) left out; --all-vms keeps them)";
                    }
                }

                output.Json($"eventlog/{file}", new JsonObject
                {
                    ["channel"] = channel,
                    ["provider"] = provider,
                    ["levels"] = errorsAndWarningsOnly ? "Critical, Error, Warning" : "all",
                    ["sinceUtc"] = Collect.Iso(since),
                    ["maxEvents"] = MaxEvents,
                    ["truncated"] = read.Truncated,
                    ["filter"] = filter,
                    ["events"] = new JsonArray([.. events.Select(e => (JsonNode)new JsonObject
                    {
                        ["timeUtc"] = Collect.Iso(e.TimeUtc),
                        ["id"] = e.Id,
                        ["level"] = e.Level,
                        ["provider"] = e.Provider,
                        ["message"] = e.Message,
                    })]),
                });
                output.Fact(new EventLogFact(channel, CollectorStatus.Ok, events.Count));
                break;
        }
    }
}
