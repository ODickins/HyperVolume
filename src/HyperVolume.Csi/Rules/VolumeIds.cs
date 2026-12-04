using System.Security.Cryptography;
using System.Text;

namespace HyperVolume.Csi.Rules;

/// <summary>
/// The agent's volume-name rules (CLAUDE.md "Volume names"; the agent's <c>VolumeNames.Validate</c>), mirrored exactly:
/// the agent assembly is Windows-only, so the CSI can't reference it. <c>AgentNameRulesTests</c> compiles the agent's own
/// source files into the test project and checks both agree.
/// </summary>
public static class AgentNames
{
    public const int MaxLength = 128;

    private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    /// <summary>1-128 chars of <c>[a-z0-9.-]</c>, starting and ending with <c>[a-z0-9]</c>, no <c>..</c>, not a Windows device name.</summary>
    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!IsAllowed(c))
            {
                return false;
            }
        }

        if (!IsAlphanumeric(name[0]) || !IsAlphanumeric(name[^1]) || name.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        // Windows ignores everything after the first dot: con, con.x and com3.tar.gz are all device names.
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return !WindowsDeviceNames.Contains(dot < 0 ? name : name[..dot]);
    }

    private static bool IsAllowed(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-';

    private static bool IsAlphanumeric(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}

/// <summary>A well-formed CSI volume ID: <c>&lt;storageId&gt;/&lt;name&gt;</c>.</summary>
public sealed record ParsedVolumeId(string StorageId, string Name)
{
    public string VolumeId => VolumeIds.Format(StorageId, Name);
}

/// <summary>Not a volume ID this driver could have issued (design §5 says what each RPC does with one).</summary>
public sealed record MalformedVolumeId(string Reason);

public union VolumeIdParseResult(ParsedVolumeId, MalformedVolumeId);

/// <summary>Design §6: agent volume names derived from CO names, and volume IDs.</summary>
public static class VolumeIds
{
    /// <summary>CSI's limit for string fields such as <c>volume_id</c> (bytes; every valid ID is ASCII).</summary>
    public const int MaxIdBytes = 128;

    /// <summary>A storage ID is a lowercase UUID with dashes.</summary>
    public const int StorageIdLength = 36;

    /// <summary>What <c>&lt;storageId&gt;/</c> leaves of <see cref="MaxIdBytes"/>: 91.</summary>
    public const int MaxNameLength = MaxIdBytes - StorageIdLength - 1;

    public const string HashedNamePrefix = "v-";

    public const int HashedNameHexChars = 32;

    /// <summary>
    /// The agent name for a CO volume name (CreateVolume's <c>name</c>): the name itself if it's a valid agent name of at
    /// most <see cref="MaxNameLength"/> characters (the default <c>pvc-&lt;uid&gt;</c> is), else <c>v-</c> + the first 32
    /// hex digits of SHA-256 over its UTF-8 bytes. Deterministic, so CreateVolume retries map to the same volume. The
    /// caller rejects an empty name first (CSI: <c>InvalidArgument</c>); protobuf strings are always valid UTF-8.
    /// </summary>
    public static string AgentNameFor(string coName)
    {
        ArgumentException.ThrowIfNullOrEmpty(coName);
        if (coName.Length <= MaxNameLength && AgentNames.IsValid(coName))
        {
            return coName;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(coName));
        return HashedNamePrefix + Convert.ToHexStringLower(hash)[..HashedNameHexChars];
    }

    /// <summary><c>&lt;storageId&gt;/&lt;name&gt;</c>; both parts must already be canonical (a programming error otherwise).</summary>
    public static string Format(string storageId, string name)
    {
        if (!IsCanonicalStorageId(storageId))
        {
            throw new ArgumentException("The storage ID must be a lowercase UUID with dashes.", nameof(storageId));
        }

        if (name.Length > MaxNameLength || !AgentNames.IsValid(name))
        {
            throw new ArgumentException($"The name must be a valid agent name of at most {MaxNameLength} characters.", nameof(name));
        }

        return storageId + "/" + name;
    }

    /// <summary>
    /// Strict: exactly <c>&lt;36-char lowercase UUID&gt;/&lt;valid agent name of ≤ 91 chars&gt;</c>, at most 128 bytes, nothing
    /// else (no uppercase UUID, no braces, no second slash, no surrounding whitespace).
    /// </summary>
    public static VolumeIdParseResult Parse(string? volumeId)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new MalformedVolumeId("the volume ID is empty");
        }

        if (volumeId.Length > MaxIdBytes)
        {
            return new MalformedVolumeId($"the volume ID is longer than {MaxIdBytes} characters");
        }

        var slash = volumeId.IndexOf('/', StringComparison.Ordinal);
        if (slash != StorageIdLength)
        {
            return new MalformedVolumeId("the volume ID isn't <storageId>/<name>");
        }

        var storageId = volumeId[..slash];
        if (!IsCanonicalStorageId(storageId))
        {
            return new MalformedVolumeId("the volume ID's storage ID isn't a lowercase UUID");
        }

        var name = volumeId[(slash + 1)..];
        if (!AgentNames.IsValid(name))
        {
            return new MalformedVolumeId("the volume ID's name isn't a valid volume name");
        }

        return new ParsedVolumeId(storageId, name);
    }

    /// <summary>A lowercase UUID with dashes (<c>Guid</c> format "D"), as the agent reports it.</summary>
    public static bool IsCanonicalStorageId(string? storageId) =>
        storageId is { Length: StorageIdLength }
        && Guid.TryParseExact(storageId, "D", out _)
        && !storageId.Any(c => c is >= 'A' and <= 'F');
}
