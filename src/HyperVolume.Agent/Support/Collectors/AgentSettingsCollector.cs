using System.Text;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>agent.settings</c> → <c>agent\agent.json</c>, <c>agent\cluster.lastgood.json</c> (masked copies, decision 5),
/// <c>agent\settings-validation.txt</c> (<c>config validate</c>'s exact output for each) and
/// <c>agent\environment.json</c>: the <c>HYPERVOLUME_AGENT_SETTINGS</c> override of this command and of the service
/// (its registry <c>Environment</c>, amendment 16; only that variable, never the others). When they point at different
/// files, the service's is copied too (<c>agent\agent.service.json</c>).
/// </summary>
public sealed class AgentSettingsCollector : ISupportCollector
{
    public string Name => "agent.settings";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var validation = new StringBuilder();
        Copy(context, output, validation, "agent/agent.json", context.SettingsPath);
        Copy(context, output, validation, "agent/cluster.lastgood.json", ClusterConfigFiles.BesideSettings(context.SettingsPath).LastGoodPath);

        var cliOverride = Environment.GetEnvironmentVariable(SettingsPaths.OverrideVariable);
        var serviceOverride = ServiceOverride(context);
        var servicePath = string.IsNullOrEmpty(serviceOverride) ? Path.Combine(context.DataDirectory, "agent.json") : serviceOverride;
        var differs = !string.Equals(Full(servicePath), Full(context.SettingsPath), StringComparison.OrdinalIgnoreCase);
        if (differs)
        {
            output.Note($"the service reads {servicePath}, this command {context.SettingsPath}: both are copied");
            Copy(context, output, validation, "agent/agent.service.json", servicePath);
        }

        output.Text("agent/settings-validation.txt", validation.ToString());
        output.Json("agent/environment.json", new JsonObject
        {
            ["settingsPath"] = context.SettingsPath,
            ["commandOverride"] = cliOverride,
            ["serviceOverride"] = serviceOverride,
            ["serviceSettingsPath"] = servicePath,
            ["serviceReadsAnotherFile"] = differs,
        });
        return Task.CompletedTask;
    }

    private static void Copy(SupportContext context, SupportOutput output, StringBuilder validation, string path, string source)
    {
        validation.Append("== ").Append(source).Append('\n');
        if (!File.Exists(source))
        {
            validation.Append("(does not exist)\n\n");
            output.Note($"{source} does not exist");
            return;
        }

        output.MaskedCopy(path, source);
        var text = Collect.Validation(source, null, Collect.Forbidden(context), out var problem);
        validation.Append(text ?? $"(not read: {problem})\n").Append('\n');
    }

    /// <summary><c>HYPERVOLUME_AGENT_SETTINGS</c> from the service's registry <c>Environment</c> (REG_MULTI_SZ), or null.</summary>
    internal static string? ServiceOverride(SupportContext context)
    {
        var prefix = SettingsPaths.OverrideVariable + "=";
        return context.System.Registry.GetValue(AgentServiceCollector.ServiceKey, "Environment") is string[] entries
            ? entries.FirstOrDefault(e => e.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..]
            : null;
    }

    private static string Full(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
