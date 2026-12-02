using System.Text.Json;
using System.Text.Json.Serialization;

namespace HyperVolume.Protocol;

/// <summary>
/// A pool's secret key as sent on the wire (top-level <c>authKey</c>). <see cref="ToString"/> never prints the value, so
/// a request record that is logged or formatted can't leak it; read <see cref="Value"/> only to compare it.
/// </summary>
[JsonConverter(typeof(AuthKeyJsonConverter))]
public sealed record AuthKey(string Value)
{
    public override string ToString() => "AuthKey { [redacted] }";
}

/// <summary>Reads and writes <see cref="AuthKey"/> as a plain JSON string.</summary>
public sealed class AuthKeyJsonConverter : JsonConverter<AuthKey>
{
    public override AuthKey Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? new AuthKey(reader.GetString()!)
            : throw new JsonException("'authKey' must be a string.");

    public override void Write(Utf8JsonWriter writer, AuthKey value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);
}

/// <summary>A request that must carry its pool's key (every request except <see cref="PingRequest"/>).</summary>
public interface IAuthenticatedRequest
{
    AuthKey? AuthKey { get; }
}

/// <summary>
/// Connectivity check that needs no key (e.g. from <c>socat</c>). The reply, <see cref="PongResponse"/>, carries no host,
/// pool or VM details.
/// </summary>
public sealed record PingRequest
{
    public const string TypeName = "ping";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;
}

/// <summary>Reply to <see cref="PingRequest"/>.</summary>
public sealed record PongResponse
{
    public const string TypeName = "pong";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required string AgentVersion { get; init; }

    /// <summary>Always true: every other request needs the caller's pool key.</summary>
    public bool AuthRequired { get; init; } = true;
}

/// <summary>Why a request was not authorised.</summary>
public enum UnauthorizedReason
{
    /// <summary>The request has no <c>authKey</c>.</summary>
    [JsonStringEnumMemberName("missingKey")]
    MissingKey,

    /// <summary>The <c>authKey</c> isn't the key (or the previous key during its grace period) of the caller's pool.</summary>
    [JsonStringEnumMemberName("invalidKey")]
    InvalidKey,

    /// <summary>Too many failed authorisations from this VM recently; requests without the right key are refused for a while (the right key is still accepted).</summary>
    [JsonStringEnumMemberName("rateLimited")]
    RateLimited,
}

/// <summary>Reply to a request without the right pool key. Never says which pool, or which part of the key, was wrong.</summary>
public sealed record UnauthorizedResponse
{
    public const string TypeName = "unauthorized";

    [JsonPropertyOrder(-10)]
    public string Type => TypeName;

    [JsonPropertyOrder(-9)]
    public int ProtocolVersion { get; init; } = ProtocolInfo.Version;

    public required UnauthorizedReason Reason { get; init; }

    public required string Message { get; init; }

    /// <summary>
    /// With <see cref="UnauthorizedReason.RateLimited"/> only: what this request itself failed with
    /// (<see cref="UnauthorizedReason.MissingKey"/> or <see cref="UnauthorizedReason.InvalidKey"/>), so a CSI pod with a
    /// stale key on a VM throttled by another process's failures can still tell it has the wrong key. Omitted otherwise.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnauthorizedReason? Cause { get; init; }
}
