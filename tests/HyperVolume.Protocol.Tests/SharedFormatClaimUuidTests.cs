using System.Text;
using HyperVolume.Protocol;

namespace HyperVolume.Protocol.Tests;

/// <summary>
/// The claim's optional <c>uuid</c>/<c>previousUuid</c> (added for the claimant's recovery, plan 07 D7): written only
/// when present, so every encoding without them is unchanged.
/// </summary>
public sealed class SharedFormatClaimUuidTests
{
    private static readonly DateTimeOffset Expires = new(2026, 12, 6, 12, 20, 0, TimeSpan.Zero);

    private static string RoundTrip(AgentResponse response)
    {
        var json = Encoding.UTF8.GetString(ProtocolCodec.Encode(response));
        var decoded = Assert.IsType<AgentResponse>(ProtocolCodec.DecodeResponse(Encoding.UTF8.GetBytes(json)).Value);
        Assert.Equal(response.Value, decoded.Value);
        return json;
    }

    [Fact]
    public void WithoutUuids_TheEncodingIsUnchanged()
    {
        Assert.Equal(
            """{"type":"sharedVolumeFormat","protocolVersion":1,"formatted":false,"claim":{"generation":2,"expiresUtc":"2026-12-06T12:20:00+00:00","ours":false}}""",
            RoundTrip(new SharedVolumeFormatResponse { Formatted = false, Claim = new SharedFormatClaim(2, Expires, Ours: false) }));
    }

    [Fact]
    public void WithUuids_TheyAreWrittenAndRead()
    {
        Assert.Equal(
            """{"type":"sharedVolumeFormat","protocolVersion":1,"formatted":false,"claim":{"generation":3,"expiresUtc":"2026-12-06T12:20:00+00:00","ours":true,"uuid":"0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c","previousUuid":"1c6f6d2b7e4f4f3c8b9d8e7f6a5b4c3d"}}""",
            RoundTrip(new SharedVolumeFormatResponse
            {
                Formatted = false,
                Claim = new SharedFormatClaim(3, Expires, Ours: true, "0b5e5c1a6d3f4e2b9a8c7d6e5f4a3b2c", "1c6f6d2b7e4f4f3c8b9d8e7f6a5b4c3d"),
            }));
    }
}
