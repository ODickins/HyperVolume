extern alias driver;

using System.Security.Cryptography;
using System.Text;
using driver::HyperVolume.Csi.Rules;
using AgentOracle = HyperVolume.Agent.Volumes.VolumeNames;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>The driver's mirror of the agent's name rules must agree with the agent's own code (compiled in from its source).</summary>
public sealed class AgentNameRulesTests
{
    public static TheoryData<string, bool, string> Cases => new()
    {
        // name, valid, why
        { "pvc-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", true, "the default external-provisioner name" },
        { "a", true, "one character" },
        { "0", true, "a digit" },
        { "a.b-c", true, "dots and dashes inside" },
        { new string('a', 128), true, "128 characters" },
        { new string('a', 129), false, "129 characters" },
        { "", false, "empty" },
        { "Pvc-1", false, "uppercase" },
        { "_pvc", false, "reserved '_' prefix" },
        { "-pvc", false, "starts with '-'" },
        { "pvc-", false, "ends with '-'" },
        { ".pvc", false, "starts with '.'" },
        { "pvc.", false, "ends with '.'" },
        { "a..b", false, "'..'" },
        { "a/b", false, "'/'" },
        { "a b", false, "space" },
        { "a_b", false, "underscore" },
        { "café", false, "non-ASCII" },
        { "pvc\u212A", false, "Kelvin sign (lowercases to an ASCII k)" },
        { "con", false, "Windows device name" },
        { "com3.tar.gz", false, "device name before the first dot" },
        { "lpt9", false, "device name" },
        { "com10", true, "not a device name" },
        { "console", true, "not a device name" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Mirror_MatchesTable_AndTheAgent(string name, bool valid, string why)
    {
        Assert.True(valid == AgentNames.IsValid(name), why);
        Assert.True(AgentOracle.IsValid(name) == AgentNames.IsValid(name), why);
    }

    [Fact]
    public void Mirror_AgreesWithTheAgent_OnEveryShortString()
    {
        // Every string of length 1..3 over an alphabet with every class the rules care about, plus random longer ones.
        const string alphabet = "a0z9.-_A/ é";
        var checkedCount = 0;
        foreach (var name in Strings(alphabet, 3))
        {
            Assert.True(AgentOracle.IsValid(name) == AgentNames.IsValid(name), name);
            checkedCount++;
        }

        var random = new Random(4);
        for (var i = 0; i < 20_000; i++)
        {
            var chars = new char[random.Next(1, 140)];
            for (var j = 0; j < chars.Length; j++)
            {
                chars[j] = "abcxyz0189.-"[random.Next(12)];
            }

            var name = new string(chars);
            Assert.True(AgentOracle.IsValid(name) == AgentNames.IsValid(name), name);
        }

        Assert.True(checkedCount > 1000);
    }

    private static IEnumerable<string> Strings(string alphabet, int maxLength)
    {
        IEnumerable<string> current = [""];
        for (var length = 1; length <= maxLength; length++)
        {
            current = current.SelectMany(prefix => alphabet.Select(c => prefix + c)).ToList();
            foreach (var s in current)
            {
                yield return s;
            }
        }
    }
}

/// <summary>Design §6: CO name → agent name, and the volume ID format.</summary>
public sealed class VolumeIdTests
{
    private const string StorageId = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

    public static TheoryData<string, string, string> NameCases => new()
    {
        // CO name, agent name ("#" = hashed), why
        { "pvc-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "pvc-0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0", "default provisioner name: as is" },
        { "a", "a", "short valid name: as is" },
        { new string('a', 91), new string('a', 91), "91 characters: as is" },
        { new string('a', 92), "#", "92 characters: too long for an ID" },
        { new string('a', 128), "#", "a valid agent name, but too long for an ID" },
        { new string('a', 300), "#", "longer than any agent name" },
        { "PVC-1", "#", "uppercase: never lowercased (two names would meet)" },
        { "pvc_1", "#", "underscore" },
        { "con", "#", "Windows device name" },
        { "a..b", "#", "'..'" },
        { "volume/1", "#", "slash" },
        { "名前", "#", "non-ASCII" },
    };

    [Theory]
    [MemberData(nameof(NameCases))]
    public void AgentNameFor_FollowsTheTable(string coName, string expected, string why)
    {
        var name = VolumeIds.AgentNameFor(coName);

        var want = expected == "#"
            ? "v-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(coName)))[..32]
            : expected;
        Assert.True(want == name, why);
        Assert.True(AgentNames.IsValid(name), why);
        Assert.True(name.Length <= VolumeIds.MaxNameLength, why);
    }

    [Fact]
    public void AgentNameFor_IsDeterministic_Bounded_AndAlwaysValid()
    {
        var random = new Random(6);
        for (var i = 0; i < 5_000; i++)
        {
            var coName = RandomString(random, random.Next(1, 300));
            var name = VolumeIds.AgentNameFor(coName);

            Assert.Equal(name, VolumeIds.AgentNameFor(coName));
            Assert.True(AgentNames.IsValid(name));
            Assert.True(AgentOracle.IsValid(name));
            Assert.InRange(name.Length, 1, VolumeIds.MaxNameLength);

            var id = VolumeIds.Format(StorageId, name);
            Assert.True(Encoding.UTF8.GetByteCount(id) <= VolumeIds.MaxIdBytes);
            var parsed = Assert.IsType<ParsedVolumeId>(VolumeIds.Parse(id).Value);
            Assert.Equal(StorageId, parsed.StorageId);
            Assert.Equal(name, parsed.Name);
            Assert.Equal(id, parsed.VolumeId);
        }
    }

    [Fact]
    public void AgentNameFor_DistinctNames_NeverMeet()
    {
        // Valid short names map to themselves; everything else is hashed. 20 000 names, no two share an agent name.
        var random = new Random(8);
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < 20_000; i++)
        {
            var coName = i % 2 == 0 ? "pvc-" + Guid.NewGuid().ToString("D") : RandomString(random, random.Next(1, 200));
            var name = VolumeIds.AgentNameFor(coName);
            if (seen.TryGetValue(name, out var other))
            {
                Assert.Equal(other, coName);
            }

            seen[name] = coName;
        }

        Assert.NotEqual(VolumeIds.AgentNameFor("PVC-1"), VolumeIds.AgentNameFor("pvc-1"));
    }

    [Fact]
    public void AgentNameFor_RefusesAnEmptyName()
    {
        Assert.Throws<ArgumentException>(() => VolumeIds.AgentNameFor(""));
    }

    public static TheoryData<string?, string> MalformedIds => new()
    {
        // volume ID, why
        { null, "null" },
        { "", "empty" },
        { "pvc-1", "no storage ID" },
        { StorageId, "no name" },
        { StorageId + "/", "empty name" },
        { "/pvc-1", "empty storage ID" },
        { StorageId.ToUpperInvariant() + "/pvc-1", "uppercase storage ID" },
        { "{" + StorageId + "}/pvc-1", "braces" },
        { StorageId.Replace("-", "", StringComparison.Ordinal) + "/pvc-1", "UUID without dashes" },
        { "3f2504e0-4f89-41d3-9a0c-0305e82c330g/pvc-1", "not hex" },
        { StorageId + "/pvc-1/x", "second slash" },
        { StorageId + "/PVC-1", "uppercase name" },
        { StorageId + "/con", "device name" },
        { StorageId + "/" + new string('a', 92), "name of 92 characters (129 bytes)" },
        { " " + StorageId + "/pvc-1", "leading space" },
        { StorageId + "/pvc-1 ", "trailing space" },
        { StorageId + "/pvc-é", "non-ASCII" },
        { "some-volume-id-from-csi-sanity", "csi-sanity's own IDs" },
    };

    [Theory]
    [MemberData(nameof(MalformedIds))]
    public void Parse_RefusesMalformedIds(string? volumeId, string why)
    {
        Assert.True(VolumeIds.Parse(volumeId).Value is MalformedVolumeId, why);
    }

    [Fact]
    public void Parse_AcceptsTheLongestId()
    {
        var id = StorageId + "/" + new string('a', 91);

        Assert.Equal(128, id.Length);
        Assert.Equal(new string('a', 91), Assert.IsType<ParsedVolumeId>(VolumeIds.Parse(id).Value).Name);
    }

    [Fact]
    public void Format_RefusesNonCanonicalParts()
    {
        Assert.Throws<ArgumentException>(() => VolumeIds.Format(StorageId.ToUpperInvariant(), "pvc-1"));
        Assert.Throws<ArgumentException>(() => VolumeIds.Format(StorageId, new string('a', 92)));
        Assert.Throws<ArgumentException>(() => VolumeIds.Format(StorageId, "PVC"));
    }

    private static string RandomString(Random random, int length)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789.-_/ ABCXYZéü名";
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[random.Next(alphabet.Length)];
        }

        return new string(chars);
    }
}
