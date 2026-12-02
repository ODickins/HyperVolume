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

    public bool IsExpired(DateTimeOffset now) => now >= ExpiresUtc;

    public bool IsOwnedBy(Guid vmId) => OwnerVmId == vmId;
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(Lease))]
internal sealed partial class LeaseJsonContext : JsonSerializerContext;
