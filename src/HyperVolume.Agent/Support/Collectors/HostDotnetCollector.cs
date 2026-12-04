using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Hosting;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary><c>host.dotnet</c> → <c>host\dotnet.json</c>: the runtime, the agent's version (with commit) and whether elevated.</summary>
public sealed class HostDotnetCollector : ISupportCollector
{
    public string Name => "host.dotnet";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        output.Json("host/dotnet.json", new JsonObject
        {
            ["framework"] = RuntimeInformation.FrameworkDescription,
            ["osDescription"] = RuntimeInformation.OSDescription,
            ["processArchitecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["osArchitecture"] = RuntimeInformation.OSArchitecture.ToString(),
            ["runtimeIdentifier"] = RuntimeInformation.RuntimeIdentifier,
            ["is64BitProcess"] = Environment.Is64BitProcess,
            ["agentVersion"] = AgentInfo.Version,
            ["agentInformationalVersion"] = typeof(AgentInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            ["elevated"] = context.System.Host.IsElevated,
        });
        return Task.CompletedTask;
    }
}
