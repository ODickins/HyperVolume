using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>Writes the active case of <see cref="AgentRequest"/>; reads it back by the <c>type</c> discriminator.</summary>
public sealed class AgentRequestJsonConverter : JsonConverter<AgentRequest>
{
    public override AgentRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var root = JsonElement.ParseValue(ref reader);
        if (ProtocolCodec.ReadType(root, out var type) is { } readError)
        {
            throw new JsonException(readError.Message);
        }

        return ProtocolCodec.DecodeRequest(root, type!) switch
        {
            AgentRequest request => request,
            ProtocolError error => throw new JsonException(error.Message),
        };
    }

    public override void Write(Utf8JsonWriter writer, AgentRequest value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case PingRequest ping:
                JsonSerializer.Serialize(writer, ping, ProtocolJsonContext.Default.PingRequest);
                break;
            case HandshakeRequest handshake:
                JsonSerializer.Serialize(writer, handshake, ProtocolJsonContext.Default.HandshakeRequest);
                break;
            case CreateVolumeRequest create:
                JsonSerializer.Serialize(writer, create, ProtocolJsonContext.Default.CreateVolumeRequest);
                break;
            case AttachVolumeRequest attach:
                JsonSerializer.Serialize(writer, attach, ProtocolJsonContext.Default.AttachVolumeRequest);
                break;
            case DetachVolumeRequest detach:
                JsonSerializer.Serialize(writer, detach, ProtocolJsonContext.Default.DetachVolumeRequest);
                break;
            case ResizeVolumeRequest resize:
                JsonSerializer.Serialize(writer, resize, ProtocolJsonContext.Default.ResizeVolumeRequest);
                break;
            case DeleteVolumeRequest delete:
                JsonSerializer.Serialize(writer, delete, ProtocolJsonContext.Default.DeleteVolumeRequest);
                break;
            case CapacityRequest capacity:
                JsonSerializer.Serialize(writer, capacity, ProtocolJsonContext.Default.CapacityRequest);
                break;
            case ListVolumesRequest list:
                JsonSerializer.Serialize(writer, list, ProtocolJsonContext.Default.ListVolumesRequest);
                break;
            case GetVolumeRequest get:
                JsonSerializer.Serialize(writer, get, ProtocolJsonContext.Default.GetVolumeRequest);
                break;
            case CreateSharedVolumeRequest createShared:
                JsonSerializer.Serialize(writer, createShared, ProtocolJsonContext.Default.CreateSharedVolumeRequest);
                break;
            case AttachSharedVolumeRequest attachShared:
                JsonSerializer.Serialize(writer, attachShared, ProtocolJsonContext.Default.AttachSharedVolumeRequest);
                break;
            case FormatSharedVolumeRequest formatShared:
                JsonSerializer.Serialize(writer, formatShared, ProtocolJsonContext.Default.FormatSharedVolumeRequest);
                break;
            case DetachSharedVolumeRequest detachShared:
                JsonSerializer.Serialize(writer, detachShared, ProtocolJsonContext.Default.DetachSharedVolumeRequest);
                break;
            case ResizeSharedVolumeRequest resizeShared:
                JsonSerializer.Serialize(writer, resizeShared, ProtocolJsonContext.Default.ResizeSharedVolumeRequest);
                break;
            case DeleteSharedVolumeRequest deleteShared:
                JsonSerializer.Serialize(writer, deleteShared, ProtocolJsonContext.Default.DeleteSharedVolumeRequest);
                break;
            case GetSharedVolumeRequest getShared:
                JsonSerializer.Serialize(writer, getShared, ProtocolJsonContext.Default.GetSharedVolumeRequest);
                break;
            case GetSharedVolumeSizeRequest getSharedSize:
                JsonSerializer.Serialize(writer, getSharedSize, ProtocolJsonContext.Default.GetSharedVolumeSizeRequest);
                break;
            case GetSharedNodeStatusRequest getNodeStatus:
                JsonSerializer.Serialize(writer, getNodeStatus, ProtocolJsonContext.Default.GetSharedNodeStatusRequest);
                break;
            case GetSharedClusterRecordRequest getRecord:
                JsonSerializer.Serialize(writer, getRecord, ProtocolJsonContext.Default.GetSharedClusterRecordRequest);
                break;
            case PutSharedClusterRecordRequest putRecord:
                JsonSerializer.Serialize(writer, putRecord, ProtocolJsonContext.Default.PutSharedClusterRecordRequest);
                break;
            default:
                throw new JsonException("Cannot serialise an empty AgentRequest.");
        }
    }
}

/// <summary>Writes the active case of <see cref="AgentResponse"/>; reads it back by the <c>type</c> discriminator.</summary>
public sealed class AgentResponseJsonConverter : JsonConverter<AgentResponse>
{
    public override AgentResponse Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var root = JsonElement.ParseValue(ref reader);
        if (ProtocolCodec.ReadType(root, out var type) is { } readError)
        {
            throw new JsonException(readError.Message);
        }

        return ProtocolCodec.DecodeResponse(root, type!) switch
        {
            AgentResponse response => response,
            ProtocolError error => throw new JsonException(error.Message),
        };
    }

    public override void Write(Utf8JsonWriter writer, AgentResponse value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case HandshakeResponse handshake:
                JsonSerializer.Serialize(writer, handshake, ProtocolJsonContext.Default.HandshakeResponse);
                break;
            case HandshakeRefusedResponse refused:
                JsonSerializer.Serialize(writer, refused, ProtocolJsonContext.Default.HandshakeRefusedResponse);
                break;
            case VolumeResponse volume:
                JsonSerializer.Serialize(writer, volume, ProtocolJsonContext.Default.VolumeResponse);
                break;
            case VolumeAttachedResponse attached:
                JsonSerializer.Serialize(writer, attached, ProtocolJsonContext.Default.VolumeAttachedResponse);
                break;
            case VolumeDetachedResponse detached:
                JsonSerializer.Serialize(writer, detached, ProtocolJsonContext.Default.VolumeDetachedResponse);
                break;
            case VolumeDeletedResponse deleted:
                JsonSerializer.Serialize(writer, deleted, ProtocolJsonContext.Default.VolumeDeletedResponse);
                break;
            case CapacityResponse capacity:
                JsonSerializer.Serialize(writer, capacity, ProtocolJsonContext.Default.CapacityResponse);
                break;
            case VolumeListResponse list:
                JsonSerializer.Serialize(writer, list, ProtocolJsonContext.Default.VolumeListResponse);
                break;
            case VolumeInfoResponse info:
                JsonSerializer.Serialize(writer, info, ProtocolJsonContext.Default.VolumeInfoResponse);
                break;
            case SharedVolumeResponse sharedVolume:
                JsonSerializer.Serialize(writer, sharedVolume, ProtocolJsonContext.Default.SharedVolumeResponse);
                break;
            case SharedVolumeAttachedResponse sharedAttached:
                JsonSerializer.Serialize(writer, sharedAttached, ProtocolJsonContext.Default.SharedVolumeAttachedResponse);
                break;
            case SharedVolumeFormatResponse sharedFormat:
                JsonSerializer.Serialize(writer, sharedFormat, ProtocolJsonContext.Default.SharedVolumeFormatResponse);
                break;
            case SharedVolumeInfoResponse sharedInfo:
                JsonSerializer.Serialize(writer, sharedInfo, ProtocolJsonContext.Default.SharedVolumeInfoResponse);
                break;
            case SharedVolumeSizeResponse sharedSize:
                JsonSerializer.Serialize(writer, sharedSize, ProtocolJsonContext.Default.SharedVolumeSizeResponse);
                break;
            case SharedNodeStatusResponse nodeStatus:
                JsonSerializer.Serialize(writer, nodeStatus, ProtocolJsonContext.Default.SharedNodeStatusResponse);
                break;
            case SharedClusterRecordResponse record:
                JsonSerializer.Serialize(writer, record, ProtocolJsonContext.Default.SharedClusterRecordResponse);
                break;
            case SharedRefusedResponse sharedRefused:
                JsonSerializer.Serialize(writer, sharedRefused, ProtocolJsonContext.Default.SharedRefusedResponse);
                break;
            case PongResponse pong:
                JsonSerializer.Serialize(writer, pong, ProtocolJsonContext.Default.PongResponse);
                break;
            case UnauthorizedResponse unauthorized:
                JsonSerializer.Serialize(writer, unauthorized, ProtocolJsonContext.Default.UnauthorizedResponse);
                break;
            case ErrorResponse error:
                JsonSerializer.Serialize(writer, error, ProtocolJsonContext.Default.ErrorResponse);
                break;
            default:
                throw new JsonException("Cannot serialise an empty AgentResponse.");
        }
    }
}
