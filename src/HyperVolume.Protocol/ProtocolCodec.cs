using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace HyperVolume.Protocol;

/// <summary>
/// Encodes and decodes single protocol messages (one JSON object, no trailing newline).
/// Dispatches on the <c>type</c> discriminator; unknown or malformed input becomes a <see cref="ProtocolError"/>.
/// </summary>
public static class ProtocolCodec
{
    private const int MaxDepth = 16;
    private const int MaxEchoedTypeLength = 64;

    private static ProtocolJsonContext Context => ProtocolJsonContext.Default;

    public static byte[] Encode(AgentRequest request) =>
        JsonSerializer.SerializeToUtf8Bytes(request, Context.AgentRequest);

    public static byte[] Encode(AgentResponse response) =>
        JsonSerializer.SerializeToUtf8Bytes(response, Context.AgentResponse);

    public static RequestDecodeResult DecodeRequest(ReadOnlySpan<byte> utf8Json) =>
        ParseObject(utf8Json, out var root, out var type) is { } error ? error : DecodeRequest(root, type!);

    public static ResponseDecodeResult DecodeResponse(ReadOnlySpan<byte> utf8Json) =>
        ParseObject(utf8Json, out var root, out var type) is { } error ? error : DecodeResponse(root, type!);

    internal static RequestDecodeResult DecodeRequest(JsonElement root, string type)
    {
        try
        {
            return type switch
            {
                PingRequest.TypeName => new AgentRequest(Deserialize(root, Context.PingRequest)),
                HandshakeRequest.TypeName => new AgentRequest(Deserialize(root, Context.HandshakeRequest)),
                CreateVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.CreateVolumeRequest)),
                AttachVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.AttachVolumeRequest)),
                DetachVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.DetachVolumeRequest)),
                ResizeVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.ResizeVolumeRequest)),
                DeleteVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.DeleteVolumeRequest)),
                CapacityRequest.TypeName => new AgentRequest(Deserialize(root, Context.CapacityRequest)),
                ListVolumesRequest.TypeName => new AgentRequest(Deserialize(root, Context.ListVolumesRequest)),
                GetVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.GetVolumeRequest)),
                CreateSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.CreateSharedVolumeRequest)),
                AttachSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.AttachSharedVolumeRequest)),
                FormatSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.FormatSharedVolumeRequest)),
                DetachSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.DetachSharedVolumeRequest)),
                ResizeSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.ResizeSharedVolumeRequest)),
                DeleteSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.DeleteSharedVolumeRequest)),
                GetSharedVolumeRequest.TypeName => new AgentRequest(Deserialize(root, Context.GetSharedVolumeRequest)),
                GetSharedVolumeSizeRequest.TypeName => new AgentRequest(Deserialize(root, Context.GetSharedVolumeSizeRequest)),
                GetSharedNodeStatusRequest.TypeName => new AgentRequest(Deserialize(root, Context.GetSharedNodeStatusRequest)),
                GetSharedClusterRecordRequest.TypeName => new AgentRequest(Deserialize(root, Context.GetSharedClusterRecordRequest)),
                PutSharedClusterRecordRequest.TypeName => new AgentRequest(Deserialize(root, Context.PutSharedClusterRecordRequest)),
                _ => UnknownType(type, "request"),
            };
        }
        catch (JsonException ex)
        {
            return new ProtocolError(ErrorCode.InvalidMessage, $"Invalid '{Shorten(type)}' request: {ex.Message}");
        }
    }

    internal static ResponseDecodeResult DecodeResponse(JsonElement root, string type)
    {
        try
        {
            return type switch
            {
                HandshakeResponse.TypeName => new AgentResponse(Deserialize(root, Context.HandshakeResponse)),
                HandshakeRefusedResponse.TypeName => new AgentResponse(Deserialize(root, Context.HandshakeRefusedResponse)),
                VolumeResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeResponse)),
                VolumeAttachedResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeAttachedResponse)),
                VolumeDetachedResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeDetachedResponse)),
                VolumeDeletedResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeDeletedResponse)),
                CapacityResponse.TypeName => new AgentResponse(Deserialize(root, Context.CapacityResponse)),
                VolumeListResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeListResponse)),
                VolumeInfoResponse.TypeName => new AgentResponse(Deserialize(root, Context.VolumeInfoResponse)),
                SharedVolumeResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedVolumeResponse)),
                SharedVolumeAttachedResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedVolumeAttachedResponse)),
                SharedVolumeFormatResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedVolumeFormatResponse)),
                SharedVolumeInfoResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedVolumeInfoResponse)),
                SharedVolumeSizeResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedVolumeSizeResponse)),
                SharedNodeStatusResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedNodeStatusResponse)),
                SharedClusterRecordResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedClusterRecordResponse)),
                SharedRefusedResponse.TypeName => new AgentResponse(Deserialize(root, Context.SharedRefusedResponse)),
                PongResponse.TypeName => new AgentResponse(Deserialize(root, Context.PongResponse)),
                UnauthorizedResponse.TypeName => new AgentResponse(Deserialize(root, Context.UnauthorizedResponse)),
                ErrorResponse.TypeName => new AgentResponse(Deserialize(root, Context.ErrorResponse)),
                _ => UnknownType(type, "response"),
            };
        }
        catch (JsonException ex)
        {
            return new ProtocolError(ErrorCode.InvalidMessage, $"Invalid '{Shorten(type)}' response: {ex.Message}");
        }
    }

    /// <summary>Parses exactly one JSON object and extracts its <c>type</c>. Returns an error, or null on success.</summary>
    internal static ProtocolError? ParseObject(ReadOnlySpan<byte> utf8Json, out JsonElement root, out string? type)
    {
        root = default;
        type = null;
        try
        {
            var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions { MaxDepth = MaxDepth });
            root = JsonElement.ParseValue(ref reader);
            if (reader.Read())
            {
                return new ProtocolError(ErrorCode.InvalidJson, "Unexpected data after the JSON value.");
            }
        }
        catch (JsonException ex)
        {
            return new ProtocolError(ErrorCode.InvalidJson, $"Message is not valid JSON: {ex.Message}");
        }

        return ReadType(root, out type);
    }

    internal static ProtocolError? ReadType(JsonElement root, out string? type)
    {
        type = null;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return new ProtocolError(ErrorCode.InvalidMessage, "Message must be a JSON object.");
        }

        if (!root.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
        {
            return new ProtocolError(ErrorCode.MissingType, "Message has no string 'type' property.");
        }

        type = typeElement.GetString()!;
        return null;
    }

    private static T Deserialize<T>(JsonElement root, JsonTypeInfo<T> typeInfo) =>
        root.Deserialize(typeInfo) ?? throw new JsonException("Message deserialised to null.");

    private static ProtocolError UnknownType(string type, string kind) =>
        new(ErrorCode.UnknownType, $"Unknown {kind} type '{Shorten(type)}'.");

    private static string Shorten(string type) =>
        type.Length > MaxEchoedTypeLength ? type[..MaxEchoedTypeLength] + "..." : type;
}
