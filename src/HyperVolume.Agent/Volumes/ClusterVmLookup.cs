using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace HyperVolume.Agent.Volumes;

/// <summary>A failover cluster's Virtual Machine resource for a VM ID.</summary>
public sealed record ClusterVmFound(string ResourceName, string State);

/// <summary>The cluster knows no VM resource with that VM ID.</summary>
public sealed record ClusterVmNotFound;

/// <summary>This host isn't a failover cluster node (no <c>root\MSCluster</c>).</summary>
public sealed record NotAClusterNode;

/// <summary>The cluster couldn't be asked.</summary>
public sealed record ClusterLookupFailed(string Reason);

public union ClusterVmLookupResult(ClusterVmFound, ClusterVmNotFound, NotAClusterNode, ClusterLookupFailed);

/// <summary>
/// Whether the failover cluster knows a VM resource for a VM ID, in any state (<c>volume release-lease</c> refuses
/// without <c>--force</c> when it does: the VM may come back on another node with its saved state). Tests use a fake.
/// </summary>
public interface IClusterVmLookup
{
    ClusterVmLookupResult Find(Guid vmId);
}

/// <summary>The pure matching rule, over <c>MSCluster_Resource</c> rows of type "Virtual Machine" (name, state, <c>VmID</c>).</summary>
public static class ClusterVmMatch
{
    public static ClusterVmLookupResult Find(IEnumerable<(string Name, string State, string? VmId)> resources, Guid vmId)
    {
        ArgumentNullException.ThrowIfNull(resources);
        foreach (var (name, state, id) in resources)
        {
            if (Guid.TryParse(id, out var parsed) && parsed == vmId)
            {
                return new ClusterVmFound(name, state);
            }
        }

        return new ClusterVmNotFound();
    }

    /// <summary><c>MSCluster_Resource.State</c>: -1 Unknown, 0 Inherited, 1 Initializing, 2 Online, 3 Offline, 4 Failed, 128+ pending.</summary>
    public static string StateName(object? state) => (state is null ? null : Convert.ToString(state, System.Globalization.CultureInfo.InvariantCulture)) switch
    {
        "0" => "Inherited",
        "1" => "Initializing",
        "2" => "Online",
        "3" => "Offline",
        "4" => "Failed",
        "128" => "Pending",
        "129" => "OnlinePending",
        "130" => "OfflinePending",
        _ => "Unknown",
    };
}

/// <summary>
/// <c>root\MSCluster</c> over DCOM with packet privacy (which the namespace requires): every
/// <c>MSCluster_Resource WHERE Type = 'Virtual Machine'</c> and its <c>PrivateProperties.VmID</c>. <b>Verify on a
/// cluster node</b> the property names and that an Offline resource of a deleted VM is reported.
/// </summary>
public sealed class WindowsClusterVmLookup(TimeSpan timeout) : IClusterVmLookup
{
    private const string Namespace = @"root\MSCluster";

    /// <summary>
    /// Bounded like every Hyper-V call (review item 4): the query runs on the thread pool and is abandoned after the
    /// timeout + <see cref="HyperV.GuardedHyperVHost.GuardMargin"/> (a hung cluster service can't hang the CLI), which is a
    /// <see cref="ClusterLookupFailed"/> (a refusal without <c>--force</c>).
    /// </summary>
    public ClusterVmLookupResult Find(Guid vmId)
    {
        var lookup = Task.Run(() => Query(vmId));
        var limit = timeout + HyperV.GuardedHyperVHost.GuardMargin;
        return lookup.Wait(limit) ? lookup.Result : new ClusterLookupFailed($"the cluster didn't answer within {limit.TotalSeconds:0} s");
    }

    private ClusterVmLookupResult Query(Guid vmId)
    {
        try
        {
            using var sessionOptions = new DComSessionOptions { PacketPrivacy = true, PacketIntegrity = true, Impersonation = ImpersonationType.Impersonate };
            using var session = CimSession.Create(null, sessionOptions);
            using var operation = new CimOperationOptions { Timeout = timeout };
            var rows = new List<(string Name, string State, string? VmId)>();
            foreach (var resource in session.QueryInstances(Namespace, "WQL", "SELECT Name, State, PrivateProperties FROM MSCluster_Resource WHERE Type = 'Virtual Machine'", operation))
            {
                using (resource)
                {
                    var properties = resource.CimInstanceProperties["PrivateProperties"]?.Value as CimInstance;
                    rows.Add((
                        resource.CimInstanceProperties["Name"]?.Value as string ?? "?",
                        ClusterVmMatch.StateName(resource.CimInstanceProperties["State"]?.Value),
                        properties?.CimInstanceProperties["VmID"]?.Value as string));
                }
            }

            return ClusterVmMatch.Find(rows, vmId);
        }
        catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass)
        {
            return new NotAClusterNode();
        }
        catch (CimException ex)
        {
            return new ClusterLookupFailed($"{ex.Message} (native error {ex.NativeErrorCode})");
        }
    }
}
