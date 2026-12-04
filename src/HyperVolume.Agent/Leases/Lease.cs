using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Agent.Leases;

/// <summary>
/// Contents of <c>VhdRoot\&lt;pool&gt;\&lt;name&gt;.lease</c>: "this disk is attached to this VM, which is not off".
/// Owned and renewed by the agent on whichever host currently runs the VM.
/// </summary>
public sealed record Lease
{
    /// <summary>Pool folder the volume lives in (e.g. <c>_default</c>).</summary>
    public required string Pool { get; init; }

    /// <summary>The volume name (= CSI volume name / PV name): the volume ID within its pool.</summary>
    public required string VolumeId { get; init; }

    public required Guid OwnerVmId { get; init; }

    public required string OwnerVmName { get; init; }

    /// <summary>Host whose agent last wrote the lease.</summary>
    public required string HostName { get; init; }

    public required DateTimeOffset AcquiredUtc { get; init; }

    public required DateTimeOffset RenewedUtc { get; init; }

    public required DateTimeOffset ExpiresUtc { get; init; }

    /// <summary>Increments on every change of owner.</summary>
    public required long Generation { get; init; }

    public required string AgentVersion { get; init; }

    /// <summary>
    /// When the lease was pinned (informational; <see cref="ExpiresUtc"/> = <see cref="PinnedExpiry"/> is what pins it).
    /// Omitted from the file when not pinned. An older agent ignores it, and sees the lease as simply live.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PinnedUtc { get; init; }

    /// <summary>Why the lease is pinned (<see cref="PinReasons"/>); informational, omitted when not pinned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PinnedReason { get; init; }

    /// <summary>
    /// The far-future expiry of a pinned lease: "held until a human or the VM's next state frees it". A date, not
    /// <c>null</c>, so every agent version (an older one included, during a rolling upgrade) reads it as live; well
    /// below <see cref="DateTimeOffset.MaxValue"/>, so adding a TTL or a clock skew to it never overflows.
    /// </summary>
    public static readonly DateTimeOffset PinnedExpiry = new(9999, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The lease never expires on its own: its VM is Saved (or was being saved at a host shutdown).</summary>
    [JsonIgnore]
    public bool IsPinned => ExpiresUtc >= PinnedExpiry;

    /// <summary>
    /// The informational pin fields disagree with <see cref="ExpiresUtc"/> (pinned without them, or them without a pin).
    /// Never makes the lease corrupt: <see cref="ExpiresUtc"/> alone decides; the reconciler logs a Warning.
    /// </summary>
    [JsonIgnore]
    public bool HasInconsistentPin => IsPinned != (PinnedUtc is not null || PinnedReason is not null);

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresUtc;

    public bool IsOwnedBy(Guid vmId) => OwnerVmId == vmId;
}

/// <summary>Values of <see cref="Lease.PinnedReason"/>.</summary>
public static class PinReasons
{
    /// <summary>A successful listing showed the owner VM Saved: its memory holds the volume's state.</summary>
    public const string VmSaved = "vmSaved";

    /// <summary>The host is shutting down and the VM's automatic stop action is Save (pinned at PRESHUTDOWN).</summary>
    public const string HostShutdownSave = "hostShutdownSave";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(Lease))]
internal sealed partial class LeaseJsonContext : JsonSerializerContext;
