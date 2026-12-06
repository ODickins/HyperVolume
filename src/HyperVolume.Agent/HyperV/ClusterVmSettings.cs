using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// A clustered VM's failover settings that decide whether the cluster can save it (plan 07 D2): its Virtual Machine
/// resource's <c>OfflineAction</c> and <c>DefaultMoveType</c>, its group's <c>Priority</c>, and the cluster's
/// <c>MoveTypeThreshold</c> (the Virtual Machine resource type's private property). Raw numbers as WMI reports them.
/// </summary>
public sealed record ClusterVmSettings(int OfflineAction, int DefaultMoveType, int Priority, int MoveTypeThreshold);

public sealed record ClusterVmSettingsFound(ClusterVmSettings Settings);

/// <summary>The VM isn't a failover cluster role (standalone host, or not clustered on this cluster).</summary>
public sealed record VmNotClustered;

/// <summary>The cluster couldn't be asked (or didn't answer in time).</summary>
public sealed record ClusterSettingsLookupFailed(string Reason);

public union ClusterVmSettingsResult(ClusterVmSettingsFound, VmNotClustered, ClusterSettingsLookupFailed);

/// <summary>Reads a VM's failover settings from <c>root\MSCluster</c>, bounded by <c>Agent:HyperVTimeoutSeconds</c> + 5 s.</summary>
public interface IClusterVmSettingsLookup
{
    Task<ClusterVmSettingsResult> GetAsync(Guid vmId, CancellationToken cancellationToken);
}

/// <summary>The settings are fine for OCFS2: the cluster never saves or quick-migrates the VM.</summary>
public sealed record ClusterSettingsAcceptable;

/// <summary>A setting would let the cluster save the VM. <see cref="Setting"/> names it; <see cref="Message"/> says the fix.</summary>
public sealed record ClusterSettingsRefused(string Setting, string Message);

public union ClusterSettingsVerdict(ClusterSettingsAcceptable, ClusterSettingsRefused);

/// <summary>
/// The D2 checks, pure: <c>OfflineAction</c> = Shut down; <c>DefaultMoveType</c> not quick; group <c>Priority</c> ≥ the
/// cluster's <c>MoveTypeThreshold</c> (so a drain or Cluster-Aware Updating live-migrates, never quick-migrates).
/// <b>Verify on a host</b> (real-host test 1): the numeric values below.
/// </summary>
public static class ClusterVmSettingsRules
{
    /// <summary><c>OfflineAction</c>: 0 Turn off, 1 Save (the default), 2 Shut down, 3 Shut down (forced).</summary>
    public const int OfflineActionTurnOff = 0;
    public const int OfflineActionSave = 1;
    public const int OfflineActionShutDown = 2;
    public const int OfflineActionShutDownForced = 3;

    /// <summary><c>DefaultMoveType</c>: 1 Quick (save, move, restore); -1 the cluster default (quick).</summary>
    public const int MoveTypeQuick = 1;
    public const int MoveTypeClusterDefault = -1;

    public static ClusterSettingsVerdict Check(ClusterVmSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.OfflineAction is not (OfflineActionShutDown or OfflineActionShutDownForced))
        {
            return new ClusterSettingsRefused("OfflineAction",
                $"the VM's cluster OfflineAction is {OfflineActionName(settings.OfflineAction)}, not Shut down; set it with (Get-ClusterResource <vm resource>).OfflineAction = 2");
        }

        if (settings.DefaultMoveType is MoveTypeQuick or MoveTypeClusterDefault)
        {
            return new ClusterSettingsRefused("DefaultMoveType",
                "the VM's cluster DefaultMoveType is quick migration (save and restore); set it to live migration");
        }

        if (settings.Priority < settings.MoveTypeThreshold)
        {
            return new ClusterSettingsRefused("Priority",
                $"the VM's cluster group priority ({settings.Priority}) is below the cluster's MoveTypeThreshold ({settings.MoveTypeThreshold}), so a drain quick-migrates it; raise the priority");
        }

        return new ClusterSettingsAcceptable();
    }

    private static string OfflineActionName(int value) => value switch
    {
        OfflineActionTurnOff => "Turn off",
        OfflineActionSave => "Save",
        _ => value.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// <c>root\MSCluster</c> over DCOM with packet privacy: the <c>MSCluster_Resource</c> of type Virtual Machine whose
/// <c>PrivateProperties.VmID</c> is the VM (its <c>OfflineAction</c>, <c>DefaultMoveType</c>), its group
/// (<c>MSCluster_ResourceGroupToResource</c>, <c>Priority</c>) and the Virtual Machine resource type's
/// <c>MoveTypeThreshold</c>. Bounded like <see cref="Volumes.WindowsClusterVmLookup"/>: abandoned after the timeout + 5 s.
/// <b>Verify on a cluster node</b>: every property name and value.
/// </summary>
public sealed class WindowsClusterVmSettingsLookup(TimeSpan timeout) : IClusterVmSettingsLookup
{
    private const string Namespace = @"root\MSCluster";

    public async Task<ClusterVmSettingsResult> GetAsync(Guid vmId, CancellationToken cancellationToken)
    {
        var lookup = Task.Run(() => Query(vmId), CancellationToken.None);
        var limit = timeout + GuardedHyperVHost.GuardMargin;
        try
        {
            return await lookup.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return new ClusterSettingsLookupFailed($"the cluster didn't answer within {limit.TotalSeconds:0} s");
        }
    }

    private ClusterVmSettingsResult Query(Guid vmId)
    {
        try
        {
            using var sessionOptions = new DComSessionOptions { PacketPrivacy = true, PacketIntegrity = true, Impersonation = ImpersonationType.Impersonate };
            using var session = CimSession.Create(null, sessionOptions);
            using var operation = new CimOperationOptions { Timeout = timeout };
            foreach (var resource in session.QueryInstances(Namespace, "WQL", "SELECT Name, PrivateProperties FROM MSCluster_Resource WHERE Type = 'Virtual Machine'", operation))
            {
                using (resource)
                {
                    var properties = resource.CimInstanceProperties["PrivateProperties"]?.Value as CimInstance;
                    if (!Guid.TryParse(properties?.CimInstanceProperties["VmID"]?.Value as string, out var id) || id != vmId)
                    {
                        continue;
                    }

                    var name = resource.CimInstanceProperties["Name"]?.Value as string ?? "";
                    var offline = Number(properties!.CimInstanceProperties["OfflineAction"]?.Value) ?? ClusterVmSettingsRules.OfflineActionSave;
                    var moveType = Number(properties.CimInstanceProperties["DefaultMoveType"]?.Value) ?? ClusterVmSettingsRules.MoveTypeClusterDefault;
                    var priority = GroupPriority(session, operation, name);
                    var threshold = MoveTypeThreshold(session, operation);
                    return priority is null || threshold is null
                        ? new ClusterSettingsLookupFailed("the VM's cluster group priority or the cluster's MoveTypeThreshold couldn't be read")
                        : new ClusterVmSettingsFound(new ClusterVmSettings(offline, moveType, priority.Value, threshold.Value));
                }
            }

            return new VmNotClustered();
        }
        catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass)
        {
            return new VmNotClustered();
        }
        catch (CimException ex)
        {
            return new ClusterSettingsLookupFailed($"{ex.Message} (native error {ex.NativeErrorCode})");
        }
    }

    private static int? GroupPriority(CimSession session, CimOperationOptions operation, string resourceName)
    {
        var escaped = resourceName.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("'", @"\'", StringComparison.Ordinal);
        foreach (var group in session.QueryInstances(Namespace, "WQL",
                     $"ASSOCIATORS OF {{MSCluster_Resource.Name='{escaped}'}} WHERE AssocClass = MSCluster_ResourceGroupToResource", operation))
        {
            using (group)
            {
                return Number(group.CimInstanceProperties["Priority"]?.Value);
            }
        }

        return null;
    }

    private static int? MoveTypeThreshold(CimSession session, CimOperationOptions operation)
    {
        foreach (var type in session.QueryInstances(Namespace, "WQL", "SELECT PrivateProperties FROM MSCluster_ResourceType WHERE Name = 'Virtual Machine'", operation))
        {
            using (type)
            {
                return Number((type.CimInstanceProperties["PrivateProperties"]?.Value as CimInstance)?.CimInstanceProperties["MoveTypeThreshold"]?.Value);
            }
        }

        return null;
    }

    private static int? Number(object? value)
    {
        try
        {
            return value is null ? null : Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
