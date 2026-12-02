using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

public enum ErrorCode
{
    [JsonStringEnumMemberName("invalidJson")]
    InvalidJson,

    [JsonStringEnumMemberName("missingType")]
    MissingType,

    [JsonStringEnumMemberName("unknownType")]
    UnknownType,

    [JsonStringEnumMemberName("invalidMessage")]
    InvalidMessage,

    [JsonStringEnumMemberName("messageTooLarge")]
    MessageTooLarge,

    [JsonStringEnumMemberName("internalError")]
    InternalError,

    /// <summary>The VHDX root folder is offline, missing its marker, or not writable. Retry later.</summary>
    [JsonStringEnumMemberName("vhdRootUnavailable")]
    VhdRootUnavailable,

    /// <summary>A request field is invalid (bad volume name, size out of range, shrinking a volume).</summary>
    [JsonStringEnumMemberName("invalidArgument")]
    InvalidArgument,

    /// <summary>No such volume in the caller's pool.</summary>
    [JsonStringEnumMemberName("notFound")]
    NotFound,

    /// <summary>The volume exists with a different size.</summary>
    [JsonStringEnumMemberName("alreadyExists")]
    AlreadyExists,

    /// <summary>Another VM holds the volume (attached, or a live lease).</summary>
    [JsonStringEnumMemberName("volumeInUse")]
    VolumeInUse,

    /// <summary>The pool's quota doesn't allow this size.</summary>
    [JsonStringEnumMemberName("quotaExceeded")]
    QuotaExceeded,

    /// <summary>Temporary: the agent doesn't know the caller or the pool usage yet, or a lease file is busy. Retry.</summary>
    [JsonStringEnumMemberName("notReady")]
    NotReady,

    /// <summary>The calling VM has no usable pool (see the handshake's <c>handshakeRefused</c> reason).</summary>
    [JsonStringEnumMemberName("poolRefused")]
    PoolRefused,

    /// <summary>Every location on the VM's SCSI controllers is taken.</summary>
    [JsonStringEnumMemberName("noFreeSlot")]
    NoFreeSlot,

    /// <summary>A Hyper-V operation failed; the message has the details.</summary>
    [JsonStringEnumMemberName("hyperVError")]
    HyperVError,

    /// <summary>
    /// The disk is attached, but its SCSI controller's VMBus ID couldn't be read, so the guest can't safely find it.
    /// The disk stays attached and the lease held; retry the attach, or detach.
    /// </summary>
    [JsonStringEnumMemberName("controllerUnresolved")]
    ControllerUnresolved,
}

/// <summary>A message that could not be decoded or processed.</summary>
public sealed record ProtocolError(ErrorCode Code, string Message)
{
    public ErrorResponse ToResponse() => new() { Code = Code, Message = Message };
}

/// <summary>Result of decoding a request line.</summary>
public union RequestDecodeResult(AgentRequest, ProtocolError);

/// <summary>Result of decoding a response line.</summary>
public union ResponseDecodeResult(AgentResponse, ProtocolError);
