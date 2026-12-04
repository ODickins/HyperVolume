namespace HyperVolume.Agent.Leases;

public enum AcquireKind
{
    /// <summary>There was no lease file.</summary>
    Created,

    /// <summary>The caller already owned the lease; it was renewed.</summary>
    AlreadyOwned,

    /// <summary>Another VM's lease had expired and was taken over.</summary>
    TookOverExpired,

    /// <summary>An unreadable lease file had passed last-write + TTL and was replaced.</summary>
    TookOverCorrupt,
}

/// <summary>The caller now owns the lease.</summary>
public sealed record LeaseAcquired(Lease Lease, AcquireKind Kind, Lease? Previous);

public sealed record LeaseRenewed(Lease Lease);

/// <summary>The lease file was removed. <see cref="Previous"/> is null when it was unreadable.</summary>
public sealed record LeaseReleased(Lease? Previous);

public sealed record LeaseFound(Lease Lease);

public sealed record NoLease;

/// <summary>Another VM owns the lease. Check <see cref="Lease.IsExpired"/> before treating it as live.</summary>
public sealed record LeaseHeldByOther(Lease Lease);

/// <summary>The lease file can't be read or parsed. Treated as held until <see cref="HeldUntilUtc"/> (last write + TTL).</summary>
public sealed record LeaseCorrupt(string Reason, DateTimeOffset HeldUntilUtc)
{
    public bool IsExpired(DateTimeOffset now) => now >= HeldUntilUtc;
}

/// <summary>The lease file stayed locked (normally by another host) through every retry, or I/O failed.</summary>
public sealed record LeaseContended(string Reason);

/// <summary>The VHDX root is unavailable, so leases can't be read or written.</summary>
public sealed record LeaseRootUnavailable(string Reason);

/// <summary>
/// A compare-and-delete found the lease different from what the caller checked (another owner, generation, host or pin
/// state): nothing was deleted.
/// </summary>
public sealed record LeaseChanged(Lease Current);

public union LeaseAcquireResult(LeaseAcquired, LeaseHeldByOther, LeaseCorrupt, LeaseContended, LeaseRootUnavailable);

/// <summary>
/// The caller's own lease, but it expired longer ago than the caller allows reviving (<c>RenewIfHostAsync</c>,
/// <c>PinIfHostAsync</c>): left untouched.
/// </summary>
public sealed record LeaseLapsed(Lease Lease);

public union LeaseRenewResult(LeaseRenewed, NoLease, LeaseHeldByOther, LeaseLapsed, LeaseCorrupt, LeaseContended, LeaseRootUnavailable);

public union LeaseReleaseResult(LeaseReleased, NoLease, LeaseHeldByOther, LeaseCorrupt, LeaseContended, LeaseRootUnavailable);

public union LeaseReadResult(LeaseFound, NoLease, LeaseCorrupt, LeaseContended, LeaseRootUnavailable);

public union LeaseForceReleaseResult(LeaseReleased, NoLease, LeaseChanged, LeaseCorrupt, LeaseContended, LeaseRootUnavailable);
