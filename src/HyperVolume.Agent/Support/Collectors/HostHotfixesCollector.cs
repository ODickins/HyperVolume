using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary><c>host.hotfixes</c> → <c>host\hotfixes.json</c>: <c>Win32_QuickFixEngineering</c>, sorted by ID.</summary>
public sealed class HostHotfixesCollector : ISupportCollector
{
    public string Name => "host.hotfixes";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (Collect.Query(context, @"root\cimv2", "SELECT HotFixID, Description, InstalledOn FROM Win32_QuickFixEngineering", out var problem) is not { } rows)
        {
            throw new InvalidOperationException($"Win32_QuickFixEngineering: {problem}");
        }

        var sorted = rows.OrderBy(r => Collect.Text(r, "HotFixID"), StringComparer.OrdinalIgnoreCase).ToList();
        output.Json("host/hotfixes.json", new JsonObject
        {
            ["hotfixes"] = new JsonArray([.. sorted.Select(r => (JsonNode)Collect.Pick(r, "HotFixID", "Description", "InstalledOn"))]),
        });
        output.Fact(new HotfixFact([.. sorted.Select(r => Collect.Text(r, "HotFixID")).OfType<string>()]));
        return Task.CompletedTask;
    }
}
