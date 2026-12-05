using System.Globalization;
using HyperVolume.Agent.Leases;

namespace HyperVolume.Agent.Volumes;

/// <summary>A volume's state in one word, for <c>volume show</c>'s <c>Verdict:</c> line and the support snapshot's views.</summary>
public enum VolumeVerdictCode
{
    /// <summary>Nothing holds it: no live lease, no VM on this host has it.</summary>
    Free,

    /// <summary>A VM on this host that isn't off has it attached.</summary>
    InUseHere,

    /// <summary>Only Off VMs on this host have it: the agent detaches it.</summary>
    AgentWillDetach,

    /// <summary>Another host's live lease holds it.</summary>
    InUseElsewhere,

    /// <summary>This host's live lease, but no VM here has the disk: the agent releases it.</summary>
    AgentWillRelease,

    /// <summary>This host's live lease, and this host's VMs couldn't be listed.</summary>
    HeldHere,

    /// <summary>
    /// A pinned lease holds it: its VM is saved (or was being saved at a host shutdown). No expiry: freed when the VM is
    /// resumed or turned off, or by <c>volume release-lease</c> when the VM or its host is gone.
    /// </summary>
    Pinned,

    /// <summary>In a checkpoint chain: a human merges or deletes the checkpoints.</summary>
    Chain,

    /// <summary>A lease without its <c>.vhdx</c>.</summary>
    OrphanLease,

    /// <summary>No <c>.vhdx</c> and no lease (the name came from elsewhere: an attachment, <c>--volume</c>).</summary>
    Missing,

    /// <summary>The <c>.vhdx</c> couldn't be stat'ed: whether it exists is unknown.</summary>
    CantTell,

    /// <summary>The lease file is unreadable and counts as held until last write + TTL.</summary>
    LeaseUnreadable,

    /// <summary>The lease file stayed locked while it was read.</summary>
    LeaseLocked,
}

/// <summary>A verdict: <see cref="Code"/> for machines (camelCase in JSON) and <see cref="Text"/> for people.</summary>
public sealed record VolumeVerdict(VolumeVerdictCode Code, string Text)
{
    /// <summary>The code as written in JSON (<c>inUseElsewhere</c>).</summary>
    public string CodeName => char.ToLowerInvariant(Code.ToString()[0]) + Code.ToString()[1..];
}

/// <summary>
/// What a verdict is decided from: the <c>.vhdx</c>'s stat, its lease, the VMs on this host that have it (null when
/// they couldn't be listed) and how many checkpoint files descend from it.
/// </summary>
public sealed record VolumeVerdictFindings(
    VolumeFileStat Disk,
    LeaseReadResult Lease,
    IReadOnlyList<LocalAttachment>? LocalAttachments,
    int CheckpointChildren,
    string HostName,
    DateTimeOffset Now);

/// <summary>
/// The pure rules behind a volume's one-line verdict. The same order as <see cref="VolumeCommand.Advise"/> (which stays
/// the long advice): can't tell first (never guess "missing"), then the checkpoint chain (it needs a human), a missing
/// <c>.vhdx</c> (orphan lease or missing), a VM on this host that has it, a live lease (elsewhere or here), an
/// unreadable or locked lease; otherwise free (or can't tell, when this host's VMs couldn't be listed).
/// </summary>
public static class VolumeVerdicts
{
    public static VolumeVerdict Decide(VolumeVerdictFindings findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Disk.Value is VolumeFileStatFailed failed)
        {
            return new(VolumeVerdictCode.CantTell, failed.Win32Error is { } code ? $"can't tell (stat: error {code})" : "can't tell (stat failed)");
        }

        var local = findings.LocalAttachments ?? [];
        if (findings.CheckpointChildren > 0 || local.Any(a => a.ThroughChain))
        {
            return new(VolumeVerdictCode.Chain, "in a checkpoint chain: merge or delete the checkpoints");
        }

        var missing = findings.Disk.Value is VolumeFileNotFound;
        if (missing && local.Count == 0)
        {
            return findings.Lease.Value is LeaseFound or LeaseCorrupt
                ? new(VolumeVerdictCode.OrphanLease, "orphan lease (no .vhdx)")
                : new(VolumeVerdictCode.Missing, "missing (no .vhdx)");
        }

        if (local.FirstOrDefault(a => !a.Vm.IsOff) is { } running)
        {
            return findings.Lease.Value is LeaseFound { Lease: { IsPinned: true } pin } && pin.IsOwnedBy(running.Vm.Id)
                ? ForShutdown(pin)
                    ? new(VolumeVerdictCode.Pinned, $"pinned for a host shutdown: held for {running.Vm.Name} ({running.Vm.State}; {Pinned(pin)})")
                    : new(VolumeVerdictCode.Pinned, $"held while {running.Vm.Name} is saved ({Pinned(pin)})")
                : new(VolumeVerdictCode.InUseHere, $"in use here by {running.Vm.Name} ({running.Vm.State})");
        }

        if (local.Count > 0)
        {
            return new(VolumeVerdictCode.AgentWillDetach, "agent will detach (VM off)");
        }

        switch (findings.Lease.Value)
        {
            case LeaseFound { Lease: { IsPinned: true } pinned }
                when findings.LocalAttachments is not null && string.Equals(pinned.HostName, findings.HostName, StringComparison.OrdinalIgnoreCase):
                // Pinned by this host, this host's VMs were listed and none has the disk (a Saved VM keeps its disks):
                // the VM was deleted, moved, or lost the disk. Nothing frees it automatically.
                return new(VolumeVerdictCode.Pinned, $"pinned for {pinned.OwnerVmName}, which no longer has it on this host ({Pinned(pinned)}): release with volume release-lease");
            case LeaseFound { Lease: { IsPinned: true } pinned }:
                return ForShutdown(pinned)
                    ? new(VolumeVerdictCode.Pinned, $"pinned for a host shutdown: held for {pinned.OwnerVmName} on {pinned.HostName} ({Pinned(pinned)})")
                    : new(VolumeVerdictCode.Pinned, $"held while {pinned.OwnerVmName} on {pinned.HostName} is saved ({Pinned(pinned)})");
            case LeaseFound { Lease: var lease } when !lease.IsExpired(findings.Now):
                if (!string.Equals(lease.HostName, findings.HostName, StringComparison.OrdinalIgnoreCase))
                {
                    return new(VolumeVerdictCode.InUseElsewhere, $"in use on {lease.HostName} (lease until {Utc(lease.ExpiresUtc)})");
                }

                return findings.LocalAttachments is null
                    ? new(VolumeVerdictCode.HeldHere, $"held by {lease.OwnerVmName} on this host (VMs not listed)")
                    : new(VolumeVerdictCode.AgentWillRelease, $"agent will release ({lease.OwnerVmName} no longer has it)");
            case LeaseCorrupt corrupt when !corrupt.IsExpired(findings.Now):
                return new(VolumeVerdictCode.LeaseUnreadable, $"lease unreadable, held until {Utc(corrupt.HeldUntilUtc)}");
            case LeaseContended:
                return new(VolumeVerdictCode.LeaseLocked, "can't tell (lease file locked)");
            default:
                return findings.LocalAttachments is null
                    ? new(VolumeVerdictCode.CantTell, "can't tell (no live lease; this host's VMs couldn't be listed)")
                    : new(VolumeVerdictCode.Free, "free");
        }
    }

    /// <summary>Pinned at a host's PRESHUTDOWN: the VM may still be running (VMMS saves it next), so never call it "saved".</summary>
    private static bool ForShutdown(Lease lease) => lease.PinnedReason == PinReasons.HostShutdownSave;

    private static string Pinned(Lease lease) => lease.PinnedUtc is { } at ? $"pinned at {Utc(at)}, no expiry" : "pinned, no expiry";

    private static string Utc(DateTimeOffset time) => time.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture);
}
