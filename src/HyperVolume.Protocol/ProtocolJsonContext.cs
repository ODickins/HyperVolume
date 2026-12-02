using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(HandshakeRequest))]
[JsonSerializable(typeof(HandshakeResponse))]
[JsonSerializable(typeof(HandshakeRefusedResponse))]
[JsonSerializable(typeof(CreateVolumeRequest))]
[JsonSerializable(typeof(AttachVolumeRequest))]
[JsonSerializable(typeof(DetachVolumeRequest))]
[JsonSerializable(typeof(ResizeVolumeRequest))]
[JsonSerializable(typeof(VolumeResponse))]
[JsonSerializable(typeof(VolumeAttachedResponse))]
[JsonSerializable(typeof(VolumeDetachedResponse))]
[JsonSerializable(typeof(DeleteVolumeRequest))]
[JsonSerializable(typeof(VolumeDeletedResponse))]
[JsonSerializable(typeof(CapacityRequest))]
[JsonSerializable(typeof(ListVolumesRequest))]
[JsonSerializable(typeof(CapacityResponse))]
[JsonSerializable(typeof(VolumeListResponse))]
[JsonSerializable(typeof(GetVolumeRequest))]
[JsonSerializable(typeof(VolumeInfoResponse))]
[JsonSerializable(typeof(PingRequest))]
[JsonSerializable(typeof(PongResponse))]
[JsonSerializable(typeof(UnauthorizedResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(AgentRequest))]
[JsonSerializable(typeof(AgentResponse))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
