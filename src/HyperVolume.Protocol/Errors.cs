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
