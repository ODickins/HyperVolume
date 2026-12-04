using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVolume.Agent.Hosting;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The disclosure rule for replies to a VM (CLAUDE.md, Security invariants): vsock isn't namespaced, so anything a node VM
/// receives is readable by any process on it. A reply never carries a host filesystem path: not the VHDX root, a pool
/// folder, a drive-letter path or a CSV mount, nor the host's FQDN. Every reply the handler fixtures produce goes through
/// <see cref="Check"/> (their request helpers and <see cref="AuthTestFixture.SendAsync"/> call it), so a test that
/// exercises a new reply or error checks it too.
/// </summary>
public static partial class WireDisclosure
{
    private static readonly Lazy<string> Fqdn = new(() => new HostIdentity().HostFqdn);

    [GeneratedRegex(@"[A-Za-z]:\\")]
    private static partial Regex DriveLetterPath();

    /// <summary>Asserts the encoded reply discloses no host path under <paramref name="root"/> (or anywhere), then returns it.</summary>
    public static AgentResponse Check(AgentResponse reply, string root)
    {
        AssertClean(ProtocolCodec.Encode(reply), root);
        return reply;
    }

    public static async Task<AgentResponse> Check(Task<AgentResponse> reply, string root)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return Check(await reply, root);
    }

    /// <summary>Every string in the JSON (values and property names), decoded, against the forbidden patterns.</summary>
    public static void AssertClean(byte[] json, string root)
    {
        using var document = JsonDocument.Parse(json);
        var text = System.Text.Encoding.UTF8.GetString(json);
        foreach (var value in Strings(document.RootElement))
        {
            var because = $"a reply to a VM must not disclose host paths or the FQDN: {text}";
            Assert.False(value.Contains(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase), $"VHDX root in {because}");
            Assert.False(DriveLetterPath().IsMatch(value), $"drive-letter path in {because}");
            Assert.False(value.Contains(@"\ClusterStorage", StringComparison.OrdinalIgnoreCase), $"CSV mount in {because}");
            Assert.False(value.Contains("/ClusterStorage", StringComparison.OrdinalIgnoreCase), $"CSV mount in {because}");

            // The short host name is allowed (handshake hostName, lease owners); the FQDN only where it differs from it.
            if (Fqdn.Value.Contains('.', StringComparison.Ordinal))
            {
                Assert.False(value.Contains(Fqdn.Value, StringComparison.OrdinalIgnoreCase), $"host FQDN in {because}");
            }
        }
    }

    private static IEnumerable<string> Strings(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                yield return element.GetString()!;
                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    yield return property.Name;
                    foreach (var nested in Strings(property.Value))
                    {
                        yield return nested;
                    }
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    foreach (var nested in Strings(item))
                    {
                        yield return nested;
                    }
                }

                break;
        }
    }
}
