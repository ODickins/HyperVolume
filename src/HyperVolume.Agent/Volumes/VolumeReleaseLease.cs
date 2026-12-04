using System.Text.Json;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;

namespace HyperVolume.Agent.Volumes;

public static partial class VolumeCommand
{
    /// <summary>
    /// <c>volume release-lease [--pool p] --name v --confirm [--force]</c> (plan 06 D, amendment S7): the human
    /// confirmation that frees a volume. The only way to free a pinned lease whose VM or host is gone.
    /// <list type="number">
    /// <item>Refused (never overridable) when a successful listing on this host shows the owner VM, not off, with the
    /// disk (directly or through a checkpoint chain): "turn it off or detach the disk first".</item>
    /// <item>This host's VMs can't be listed (same Hyper-V timeout as the service) → refused unless <c>--force</c>.</item>
    /// <item>The lease names another host whose <c>_hosts</c> status is live → refused unless <c>--force</c>.</item>
    /// <item>The failover cluster knows a VM resource with the owner VM ID (any state) → refused unless <c>--force</c>.</item>
    /// <item>Then a compare-and-delete inside the exclusive handle: owner, generation, host and pin state must be what was
    /// checked, else "lease changed; re-run".</item>
    /// </list>
    /// Every release and refusal is audited; a release at Warning with the full lease.
    /// </summary>
    private static async Task<int> ReleaseLeaseAsync(string root, VolumeKey key, bool force, VolumeCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        var (leases, _, _) = ClusterTimings(root);
        var path = VolumeFiles.LeasePath(root, key);
        Lease lease;
        switch (LeaseStore.Inspect(path, key, leases.Ttl).Value)
        {
            case NoLease:
                output.InfoLine($"Volume {key} has no lease file; nothing to release.");
                return ExitSuccess;
            case LeaseCorrupt corrupt:
                error.ErrorLine($"The lease file of {key} is unreadable ({corrupt.Reason}); it counts as held until {Utc(corrupt.HeldUntilUtc)}, then an agent replaces it. It is never released by hand.");
                return ExitFailure;
            case LeaseContended contended:
                error.ErrorLine($"The lease file of {key} is locked right now ({contended.Reason}); run the command again.");
                return ExitFailure;
            case LeaseFound found:
                lease = found.Lease;
                break;
            default:
                error.ErrorLine($"The lease of {key} can't be read.");
                return ExitFailure;
        }

        var describe = Describe(lease);
        var forced = new List<string>();

        // 1. The owner VM on this host, with the disk, not off: never released (not even with --force).
        var hyperV = context.HyperV;
        switch ((await hyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case VirtualMachineList list:
                if (list.Machines.FirstOrDefault(vm => vm.Id == lease.OwnerVmId) is { IsOff: false } owner
                    && await HasDiskAsync(root, key, owner, new CheckpointInspector(hyperV), cancellationToken).ConfigureAwait(false))
                {
                    return Refuse(context, key, describe,
                        $"VM {owner.Name} ({owner.State}) on this host has the disk. Turn it off or detach the disk first; the agent then releases the lease by itself.");
                }

                break;
            case HyperVError hyperVError:
                if (!force)
                {
                    return Refuse(context, key, describe,
                        $"This host's VMs can't be listed ({hyperVError.Message}), so Hyper-V can't confirm that VM {lease.OwnerVmName} doesn't have the disk. Check it by hand, then add {ForceFlag}.");
                }

                error.WarningLine($"This host's VMs can't be listed ({hyperVError.Message}): Hyper-V can't confirm that VM {lease.OwnerVmName} doesn't have the disk. Releasing anyway ({ForceFlag}).");
                forced.Add("this host's VMs couldn't be listed");
                break;
        }

        // 2. Another host's lease while that host is live: release it there. A status file that exists but can't be read
        // is no evidence the host is gone: refused too (fail closed, review item 4).
        var now = context.TimeProvider.GetUtcNow();
        var otherHost = !string.Equals(lease.HostName, context.HostName, StringComparison.OrdinalIgnoreCase);
        if (otherHost && ReadHostStatus(root, lease.HostName, out var unreadable) is null && unreadable is { } why)
        {
            if (!force)
            {
                return Refuse(context, key, describe,
                    $"Host {lease.HostName}'s status file can't be read ({why}), so whether that host is live can't be told. Check it, or confirm that host's VM {lease.OwnerVmName} is off and add {ForceFlag}.");
            }

            error.WarningLine($"Host {lease.HostName}'s status file can't be read ({why}); releasing its lease anyway ({ForceFlag}).");
            forced.Add($"host {lease.HostName}'s status file is unreadable");
        }

        if (otherHost && ReadHostStatus(root, lease.HostName) is { } other && HostStatusService.IsLive(other, now))
        {
            if (!force)
            {
                return Refuse(context, key, describe,
                    $"Host {lease.HostName} is live (heartbeat {Utc(other.LastHeartbeatUtc)}). Release it on {lease.HostName}, or confirm that host's VM {lease.OwnerVmName} is off and add {ForceFlag}.");
            }

            error.WarningLine($"Host {lease.HostName} is live (heartbeat {Utc(other.LastHeartbeatUtc)}); releasing its lease anyway ({ForceFlag}).");
            forced.Add($"host {lease.HostName} is live");
        }

        // 3. A failover cluster that knows the VM: it may come back on another node (with its saved state).
        switch (context.ClusterVms?.Find(lease.OwnerVmId).Value)
        {
            case ClusterVmFound resource when !force:
                return Refuse(context, key, describe,
                    $"The failover cluster has VM resource '{resource.ResourceName}' ({resource.State}) for VM {lease.OwnerVmName}: it may come back on another node. Remove it from the cluster, or confirm it will never run again and add {ForceFlag}.");
            case ClusterVmFound resource:
                error.WarningLine($"The failover cluster has VM resource '{resource.ResourceName}' ({resource.State}) for VM {lease.OwnerVmName}; releasing anyway ({ForceFlag}).");
                forced.Add($"cluster resource '{resource.ResourceName}' ({resource.State}) exists");
                break;
            case ClusterLookupFailed failed when !force:
                return Refuse(context, key, describe,
                    $"The failover cluster couldn't be asked whether it knows VM {lease.OwnerVmName} ({failed.Reason}). Check it (Get-ClusterResource), or confirm the VM will never run again and add {ForceFlag}.");
            case ClusterLookupFailed failed:
                error.WarningLine($"The failover cluster couldn't be asked whether it knows VM {lease.OwnerVmName} ({failed.Reason}); releasing anyway ({ForceFlag}).");
                forced.Add("the failover cluster couldn't be asked");
                break;
        }

        // 4. Compare-and-delete: only the lease that was checked.
        switch (LeaseStore.ReleaseIfUnchanged(path, key, leases.Ttl, lease).Value)
        {
            case LeaseReleased:
                var leaseJson = JsonSerializer.Serialize(lease, LeaseJsonContext.Default.Lease).ReplaceLineEndings(" ");
                context.Audit?.Warning(
                    "Volume command 'release-lease' released the lease on {Volume} on {Host} (user {User}){Forced}: {Lease}",
                    key.ToString(), context.HostName, context.User ?? "unknown", forced.Count == 0 ? "" : $" with --force ({string.Join("; ", forced)})", leaseJson);
                output.SuccessLine($"Released the lease on {key}: {describe}.");
                output.WriteLine("The volume can now be attached by another VM. Make sure the old VM never resumes with it.");
                return ExitSuccess;
            case NoLease:
                output.InfoLine($"The lease on {key} was already gone; nothing released.");
                return ExitSuccess;
            case LeaseChanged changed:
                return Refuse(context, key, describe, $"The lease changed while it was checked (now {Describe(changed.Current)}); nothing was released. Run the command again.");
            case LeaseCorrupt corrupt:
                return Refuse(context, key, describe, $"The lease file became unreadable ({corrupt.Reason}); nothing was released.");
            case LeaseContended contended:
                return Refuse(context, key, describe, $"The lease file stayed locked ({contended.Reason}); nothing was released. Run the command again.");
            case LeaseRootUnavailable unavailable:
                return Refuse(context, key, describe, $"The VHDX root is unavailable ({unavailable.Reason}); nothing was released.");
            default:
                return Refuse(context, key, describe, "Unexpected result; nothing was released.");
        }
    }

    /// <summary>The VM has the volume attached: its <c>.vhdx</c>, or a checkpoint chain ending in it.</summary>
    private static async Task<bool> HasDiskAsync(string root, VolumeKey key, VirtualMachine vm, CheckpointInspector inspector, CancellationToken cancellationToken)
    {
        foreach (var disk in vm.Disks)
        {
            switch ((await inspector.BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value)
            {
                case ManagedDisk managed when managed.Key == key:
                    return true;
            }
        }

        return false;
    }

    private static int Refuse(VolumeCommandContext context, VolumeKey key, string describe, string reason)
    {
        context.Error.ErrorLine($"Not releasing the lease on {key} ({describe}): {reason}");
        context.Audit?.Information(
            "Volume command 'release-lease' refused for {Volume} on {Host} (user {User}): {Reason}",
            key.ToString(), context.HostName, context.User ?? "unknown", reason);
        return ExitFailure;
    }

    private static string Describe(Lease lease) =>
        $"VM {lease.OwnerVmName} ({lease.OwnerVmId}) via host {lease.HostName}, generation {lease.Generation}, "
        + (lease.IsPinned ? $"pinned{(lease.PinnedReason is { } why ? $" ({why})" : "")}" : $"expires {Utc(lease.ExpiresUtc)}");
}
