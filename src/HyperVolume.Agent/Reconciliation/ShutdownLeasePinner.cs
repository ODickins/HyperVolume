using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>
/// At <c>SERVICE_CONTROL_PRESHUTDOWN</c> (plan 06 amendment 4 (a)): before VMMS saves the VMs whose automatic stop action
/// is Save, pin the leases those VMs hold (<see cref="PinReasons.HostShutdownSave"/>), so they stay held while the host is
/// down and the VMs resume from saved memory. Goes by the reconciler's last good listing and hold set (never asks
/// Hyper-V, which may be shutting down). A seeded hold set (no listing since the agent started, so the stop actions are
/// unknown) is pinned whole: those are this host's own live leases of VMs that weren't off (review item 12).
/// ShutDown/TurnOff VMs are untouched. Each pin is <see cref="ILeaseStore.PinIfHostAsync"/>: only a lease the VM still
/// owns, through this host, unexpired; never a create or a takeover (review item 2: a stale hold set must never pin a
/// disk the VM no longer has). The whole step is bounded by <see cref="Budget"/>, each file operation included;
/// failures are logged and never block the shutdown. After the host is back, the next good listing unpins (Running) or
/// releases (Off); a VM that is still Saved keeps the pin as <see cref="PinReasons.VmSaved"/>.
/// </summary>
public sealed class ShutdownLeasePinner(
    LeaseHoldState holdState,
    ILeaseStore leases,
    VolumeLocks volumeLocks,
    TimeProvider timeProvider,
    ILogger<ShutdownLeasePinner> logger)
{
    /// <summary>
    /// The most the pinning may take. Windows' default preshutdown timeout (3 minutes; the MSI leaves it unchanged)
    /// covers it plus the host's own shutdown timeout (15 s, <c>HostOptions.ShutdownTimeout</c>) that follows when the
    /// service stops.
    /// </summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    /// <summary>How long it waits for a volume the reconciler is working on before pinning without its lock.</summary>
    public static readonly TimeSpan LockWait = TimeSpan.FromSeconds(2);

    /// <summary>Pins the leases of every Save-action VM (every seeded hold); returns how many were pinned. Never throws (cancellation aside).</summary>
    public async Task<int> PinForShutdownAsync(CancellationToken cancellationToken = default)
    {
        // First, so a cycle running now (or later, until the service stops) never unpins what we pin.
        holdState.ShutdownPinned = true;
        if (holdState.Holds is not { } holds)
        {
            logger.LogWarning("Host shutting down: no VM listing has succeeded and no leases were held yet, so no leases are pinned for VMs that Hyper-V saves");
            return 0;
        }

        var started = timeProvider.GetTimestamp();
        var pinned = 0;
        var saving = holds.Seeded
            ? [.. holds.Leases]
            : holds.Leases.Where(l => holds.Vms.GetValueOrDefault(l.VmId)?.StopAction == VmAutomaticStopAction.Save).ToList();
        foreach (var held in saving)
        {
            var left = Budget - timeProvider.GetElapsedTime(started);
            if (left <= TimeSpan.Zero)
            {
                logger.LogError("Host shutting down: pinning leases took longer than {Seconds} s; {Left} lease(s) were not pinned", Budget.TotalSeconds, saving.Count - pinned);
                break;
            }

            try
            {
                // The file I/O is bounded too (a hung CSV must not hold the shutdown up).
                var result = await PinOneAsync(held, cancellationToken).WaitAsync(left, timeProvider, cancellationToken).ConfigureAwait(false);
                switch (result.Value)
                {
                    case LeaseRenewed:
                        pinned++;
                        logger.LogInformation(
                            "Host shutting down: pinned the lease on volume {Volume} for VM {VmName} ({VmId}){Why}; it stays held while the VM is saved",
                            held.Key, held.VmName, held.VmId, holds.Seeded ? " (its stop action is unknown: no listing since the agent started)" : ", whose automatic stop action is Save");
                        break;
                    case NoLease or LeaseHeldByOther or LeaseLapsed:
                        logger.LogInformation(
                            "Host shutting down: not pinning volume {Volume} for VM {VmName} ({VmId}): the lease is no longer this VM's through this host ({Result})",
                            held.Key, held.VmName, held.VmId, result.Value?.GetType().Name ?? "no result");
                        break;
                    default:
                        logger.LogWarning("Host shutting down: could not pin the lease on volume {Volume} for VM {VmName} ({VmId}): {Result}",
                            held.Key, held.VmName, held.VmId, result.Value?.GetType().Name ?? "no result");
                        break;
                }
            }
            catch (TimeoutException)
            {
                logger.LogError("Host shutting down: pinning leases took longer than {Seconds} s (the lease files didn't answer); {Left} lease(s) were not pinned",
                    Budget.TotalSeconds, saving.Count - pinned);
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Host shutting down: pinning the lease on volume {Volume} for VM {VmName} failed", held.Key, held.VmName);
            }
        }

        logger.LogInformation(
            holds.Seeded
                ? "Host shutting down: pinned {Pinned} of {Saving} lease(s) this host held (no VM listing since the agent started, so every held lease was pinned); {Skipped} other lease(s)"
                : "Host shutting down: pinned {Pinned} of {Saving} lease(s) held by VMs Hyper-V saves; {Skipped} lease(s) of VMs that shut down or turn off are left to expire",
            pinned, saving.Count, holds.Leases.Count - saving.Count);
        return pinned;
    }

    private async Task<LeaseRenewResult> PinOneAsync(HeldVolumeLease held, CancellationToken cancellationToken)
    {
        using var volumeLock = await volumeLocks.TryAcquireAsync(held.Key, LockWait, cancellationToken).ConfigureAwait(false);
        return await leases.PinIfHostAsync(held.Key, held.VmId, PinReasons.HostShutdownSave, cancellationToken).ConfigureAwait(false);
    }
}
