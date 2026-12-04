using System.Text;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Support;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>Decision 5's masked JSON copies (amendment 8: whole name segments, schema properties only).</summary>
public sealed class SupportMaskingTests
{
    private static MaskedJson Mask(string json) => Assert.IsType<MaskedJson>(SupportMasking.MaskJson(Encoding.UTF8.GetBytes(json)).Value);

    [Theory]
    [InlineData("key")]
    [InlineData("Key")]
    [InlineData("authKey")]
    [InlineData("AuthKey")]
    [InlineData("previousAuthKey")]
    [InlineData("apiKey")]
    [InlineData("API_KEY")]
    [InlineData("apikey")]
    [InlineData("secret")]
    [InlineData("clientSecret")]
    [InlineData("Password")]
    [InlineData("db_password")]
    [InlineData("passwd")]
    [InlineData("token")]
    [InlineData("AccessToken")]
    [InlineData("SASToken")]
    [InlineData("sas")]
    [InlineData("credential")]
    [InlineData("Credentials")]
    [InlineData("ConnectionString")]
    [InlineData("connection_string")]
    [InlineData("connectionstring")]
    [InlineData("storage-keys")]
    [InlineData("authkey")]
    [InlineData("privatekey")]
    [InlineData("PRIVATEKEY")]
    [InlineData("client_secretvalue")]
    [InlineData("Authorization")]
    [InlineData("pwd")]
    [InlineData("dbPwd")]
    [InlineData("Passphrase")]
    [InlineData("bearerToken")]
    [InlineData("Cookie")]
    [InlineData("SecretKey")]
    [InlineData("secretkey")]
    [InlineData("ApiToken")]
    [InlineData("apitoken")]
    [InlineData("monkey")] // a single-case run of words: a secret word inside counts (over-masking is the safe side)
    public void SecretNames_AreMasked(string name) => Assert.True(SupportMasking.IsSecretName(name), name);

    [Theory]
    [InlineData("storageId")]
    [InlineData("appliedConfigHash")]
    [InlineData("schemaVersion")]
    [InlineData("Monkey")]
    [InlineData("Keystone")]
    [InlineData("Tokenizer")]
    [InlineData("Passage")]
    [InlineData("VhdRoot")]
    [InlineData("MinimumLevel")]
    [InlineData("Sources")]
    [InlineData("Hosts")]
    [InlineData("hostName")]
    [InlineData("Description")]
    [InlineData("VmNamePatterns")]
    public void OtherNames_AreKept(string name) => Assert.False(SupportMasking.IsSecretName(name), name);

    [Fact]
    public void Segments_SplitOnCaseAcronymsSeparatorsAndDigits() =>
        Assert.Equal(["sas", "token", "for", "pool", "2", "x"], SupportMasking.Segments("SASTokenFor_pool2-x"));

    [Fact]
    public void Strings_BecomeMasked_OtherTypesNull_NestedAndInArrays_PathsRecorded()
    {
        var masked = Mask("""
            {
              "Agent": { "VhdRoot": "C:\\x", "Port": 54810, "ApiKey": "abc", "Token": 12, "Secret": { "a": 1 }, "Password": null },
              "list": [ { "password": "p" }, { "name": "n" } ],
              "storageId": "keep"
            }
            """);
        var json = JsonNode.Parse(masked.Text)!;
        Assert.Equal(SupportMasking.Masked, json["Agent"]!["ApiKey"]!.GetValue<string>());
        Assert.Null(json["Agent"]!["Token"]);
        Assert.Null(json["Agent"]!["Secret"]);
        Assert.Equal(@"C:\x", json["Agent"]!["VhdRoot"]!.GetValue<string>());
        Assert.Equal(54810, json["Agent"]!["Port"]!.GetValue<int>());
        Assert.Equal(SupportMasking.Masked, json["list"]![0]!["password"]!.GetValue<string>());
        Assert.Equal("n", json["list"]![1]!["name"]!.GetValue<string>());
        Assert.Equal("keep", json["storageId"]!.GetValue<string>());
        Assert.Equal(["Agent.ApiKey", "Agent.Token", "Agent.Secret", "list[0].password"], masked.MaskedPaths);
        Assert.DoesNotContain("abc", masked.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void LogLevelDictionaryKeys_Survive_EvenWhenTheyLookLikeSecretNames()
    {
        // Plan 04: Sources keys are source prefixes; Hosts keys are host names. Data, not property names.
        var masked = Mask("""
            {
              "schemaVersion": 1,
              "LogLevels": {
                "MinimumLevel": "Debug",
                "Sources": { "HyperVolume.Agent.Auth.PoolKeyStore": "Verbose", "Token": "Debug" },
                "Hosts": { "key-host": { "MinimumLevel": "Verbose", "Sources": { "Secret.Thing": "Debug" } } }
              }
            }
            """);
        var json = JsonNode.Parse(masked.Text)!;
        Assert.Equal("Verbose", json["LogLevels"]!["Sources"]!["HyperVolume.Agent.Auth.PoolKeyStore"]!.GetValue<string>());
        Assert.Equal("Debug", json["LogLevels"]!["Sources"]!["Token"]!.GetValue<string>());
        Assert.Equal("Verbose", json["LogLevels"]!["Hosts"]!["key-host"]!["MinimumLevel"]!.GetValue<string>());
        Assert.Equal("Debug", json["LogLevels"]!["Hosts"]!["key-host"]!["Sources"]!["Secret.Thing"]!.GetValue<string>());
        Assert.Empty(masked.MaskedPaths);
    }

    [Fact]
    public void TheDefaultClusterJson_HasNothingToMask()
    {
        var masked = Mask(ClusterSettingsLoader.DefaultDocument());
        Assert.Empty(masked.MaskedPaths);
    }

    [Fact]
    public void Comments_AreDropped_ButTheOriginalHashIsKept()
    {
        var content = Encoding.UTF8.GetBytes("{ // a comment\n \"a\": 1, /* more */ }");
        var masked = Assert.IsType<MaskedJson>(SupportMasking.MaskJson(content).Value);
        Assert.True(masked.HadComments);
        Assert.DoesNotContain("comment", masked.Text, StringComparison.Ordinal);
        Assert.Equal(ClusterSettingsLoader.HashOf(content), masked.SourceSha256);
    }

    [Theory]
    [InlineData("{ \"authKey\": \"0f3c2a9e-1b4d")]
    [InlineData("not json at all: 0f3c2a9e-1b4d-4c5e")]
    [InlineData("{ \"a\": 1, \"a\": 2 }")]
    public void InvalidJson_IsNotCopied_OnlyItsSizeHashAndPosition(string text)
    {
        var content = Encoding.UTF8.GetBytes(text);
        var bad = Assert.IsType<UnmaskableJson>(SupportMasking.MaskJson(content).Value);
        Assert.Equal(content.Length, bad.SizeBytes);
        Assert.Equal(ClusterSettingsLoader.HashOf(content), bad.SourceSha256);
    }

    [Fact]
    public void Bom_IsAccepted()
    {
        var content = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("{\"a\":1}")).ToArray();
        Assert.IsType<MaskedJson>(SupportMasking.MaskJson(content).Value);
    }
}
