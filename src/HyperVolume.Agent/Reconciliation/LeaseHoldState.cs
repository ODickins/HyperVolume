using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>A VM as the last good listing showed it (what a hold-only cycle and the PRESHUTDOWN pinning go by).</summary>
public sealed record HeldVm(Guid Id, string Name, VmState State, VmAutomaticStopAction StopAction);

/// <summary>A lease this host holds for one of its VMs.</summary>
public sealed record HeldVolumeLease(VolumeKey Key, Guid VmId, string VmName);

/// <summary>
/// What the reconciler last held: the VMs of its last good listing and exactly the leases that cycle held (acquired,
/// renewed, pinned, or kept for a transitional VM). Stored, not re-derived: a hold-only cycle renews exactly these.
/// <paramref name="Seeded"/>: built after a restart from this host's own live lease files, with no listing yet.
/// </summary>
public sealed record LeaseHolds(DateTimeOffset? ListedUtc, IReadOnlyDictionary<Guid, HeldVm> Vms, IReadOnlyList<HeldVolumeLease> Leases, bool Seeded)
{
    public static readonly LeaseHolds None = new(null, new Dictionary<Guid, HeldVm>(), [], Seeded: false);
}

/// <summary>
/// The reconciler's hold state, shared (in memory, this process only) with the PRESHUTDOWN pinning and the host status
/// file. The reconciler writes it, one cycle at a time; readers take immutable snapshots.
/// </summary>
public sealed class LeaseHoldState
{
    private volatile LeaseHolds? _holds;
    private DateTimeOffset? _unavailableSince;
    private volatile bool _shutdownPinned;
    private readonly Lock _lock = new();
    private readonly Dictionary<HeldVolumeLease, long> _requestHolds = [];
    private long _requestSequence;

    /// <summary>The last good cycle's holds; null before the first good listing (or seeding).</summary>
    public LeaseHolds? Holds => _holds;

    /// <summary>
    /// Since when this host can't list its VMs (set once the alarm fires: 2 failed listings or 60 s); null while Hyper-V
    /// answers. Written to <c>_hosts\&lt;host&gt;.json</c> as <c>hyperVUnavailableSinceUtc</c>.
    /// </summary>
    public DateTimeOffset? HyperVUnavailableSince
    {
        get
        {
            lock (_lock)
            {
                return _unavailableSince;
            }
        }
    }

    /// <summary>
    /// Set at PRESHUTDOWN once leases were pinned for the host's shutdown: from then on the reconciler never unpins a
    /// lease (a Running VM keeps its pin until VMMS has saved it; the next agent start unpins by the normal rules).
    /// </summary>
    public bool ShutdownPinned
    {
        get => _shutdownPinned;
        set => _shutdownPinned = value;
    }

    /// <summary>Raised when <see cref="HyperVUnavailableSince"/> changes (the host status file is rewritten).</summary>
    public event Action? AvailabilityChanged;

    public void Publish(LeaseHolds holds) => _holds = holds;

    /// <summary>
    /// A request took or kept a lease (attach, an attach kept after a timeout, an idempotent re-attach): renewed by the
    /// hold ticker from now on, so a lease taken while a long cycle runs can't lapse before the next cycle holds it
    /// (re-review nit 2). Entries the next complete cycle saw are cleared by <see cref="ClearRequestHolds"/>.
    /// </summary>
    public void AddRequestHold(HeldVolumeLease held)
    {
        lock (_lock)
        {
            _requestHolds[held] = ++_requestSequence;
        }
    }

    /// <summary>The request holds now (the ticker and hold-only cycles renew them with the hold set).</summary>
    public IReadOnlyList<HeldVolumeLease> RequestHolds
    {
        get
        {
            lock (_lock)
            {
                return [.. _requestHolds.Keys];
            }
        }
    }

    /// <summary>The request-hold sequence now: a cycle reads it before it scans.</summary>
    public long RequestHoldMark
    {
        get
        {
            lock (_lock)
            {
                return _requestSequence;
            }
        }
    }

    /// <summary>Forgets the request holds added up to <paramref name="mark"/> (a cycle that started after them has judged them).</summary>
    public void ClearRequestHolds(long mark)
    {
        lock (_lock)
        {
            foreach (var (held, sequence) in _requestHolds.ToList())
            {
                if (sequence <= mark)
                {
                    _requestHolds.Remove(held);
                }
            }
        }
    }

    public void SetUnavailableSince(DateTimeOffset? since)
    {
        lock (_lock)
        {
            if (_unavailableSince == since)
            {
                return;
            }

            _unavailableSince = since;
        }

        AvailabilityChanged?.Invoke();
    }
}
