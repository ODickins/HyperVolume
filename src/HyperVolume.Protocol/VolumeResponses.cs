using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Reply to <see cref="CreateVolumeRequest"/> and <see cref="ResizeVolumeRequest"/>.</summary>
public sealed record VolumeResponse
{
    public const string TypeName = "volume";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>The volume's virtual size as the guest sees it.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>True if this request created the VHDX; false if it already existed with this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Created { get; init; }

    /// <summary>True if this request grew the VHDX; false if it already had this size.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Resized { get; init; }
}

/// <summary>
/// Reply to <see cref="AttachVolumeRequest"/>: where the disk sits on the calling VM, read back from Hyper-V after the
/// attach. In the guest the controller is <c>/sys/bus/vmbus/devices/&lt;ControllerVmbusId&gt;</c>, the LUN is
/// <see cref="ControllerLocation"/>, and the block device must be <see cref="VirtualSizeBytes"/> long.
/// </summary>
public sealed record VolumeAttachedResponse
{
    public const string TypeName = "volumeAttached";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>Index of the SCSI controller in the VM (host-side numbering; not visible in the guest).</summary>
    public required int ControllerNumber { get; init; }

    /// <summary>Location on the controller = SCSI LUN in the guest.</summary>
    public required int ControllerLocation { get; init; }

    /// <summary>The controller's VMBus device ID (its <c>VirtualSystemIdentifiers</c>), as the guest sees it.</summary>
    public required Guid ControllerVmbusId { get; init; }

    /// <summary>The VHDX's virtual size: the size of the block device in the guest.</summary>
    public required long VirtualSizeBytes { get; init; }

    /// <summary>True if the disk was already attached to the caller (an idempotent no-op).</summary>
    public required bool AlreadyAttached { get; init; }

    /// <summary>
    /// The VHDX's virtual disk identifier (<c>Msvm_VirtualHardDiskSettingData.VirtualDiskId</c>, as Hyper-V reports it;
    /// null if it couldn't be read). The guest compares it with the identity its block device exposes before formatting
    /// or mounting. Always written (null included).
    /// </summary>
    public string? VirtualDiskId { get; init; }

    /// <summary>The volume is shared (attached with SCSI persistent reservations; other VMs may have it too). Omitted when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Shared { get; init; }
}

/// <summary>Reply to <see cref="DetachVolumeRequest"/>.</summary>
public sealed record VolumeDetachedResponse
{
    public const string TypeName = "volumeDetached";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>False if the disk wasn't attached to the caller (nothing to do).</summary>
    public required bool WasAttached { get; init; }
}

/// <summary>Reply to <see cref="DeleteVolumeRequest"/>.</summary>
public sealed record VolumeDeletedResponse
{
    public const string TypeName = "volumeDeleted";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string Pool { get; init; }

    public required string Name { get; init; }

    /// <summary>False if the volume didn't exist (already deleted).</summary>
    public required bool Deleted { get; init; }
}
