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
[JsonSerializable(typeof(CreateSharedVolumeRequest))]
[JsonSerializable(typeof(AttachSharedVolumeRequest))]
[JsonSerializable(typeof(FormatSharedVolumeRequest))]
[JsonSerializable(typeof(DetachSharedVolumeRequest))]
[JsonSerializable(typeof(ResizeSharedVolumeRequest))]
[JsonSerializable(typeof(DeleteSharedVolumeRequest))]
[JsonSerializable(typeof(GetSharedVolumeRequest))]
[JsonSerializable(typeof(GetSharedVolumeSizeRequest))]
[JsonSerializable(typeof(GetSharedNodeStatusRequest))]
[JsonSerializable(typeof(GetSharedClusterRecordRequest))]
[JsonSerializable(typeof(PutSharedClusterRecordRequest))]
[JsonSerializable(typeof(SharedVolumeResponse))]
[JsonSerializable(typeof(SharedVolumeAttachedResponse))]
[JsonSerializable(typeof(SharedVolumeFormatResponse))]
[JsonSerializable(typeof(SharedVolumeInfoResponse))]
[JsonSerializable(typeof(SharedVolumeSizeResponse))]
[JsonSerializable(typeof(SharedNodeStatusResponse))]
[JsonSerializable(typeof(SharedClusterRecordResponse))]
[JsonSerializable(typeof(SharedRefusedResponse))]
[JsonSerializable(typeof(AgentRequest))]
[JsonSerializable(typeof(AgentResponse))]
public sealed partial class ProtocolJsonContext : JsonSerializerContext;
