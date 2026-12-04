using System.Text;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Tests;

/// <summary>cluster.json: Pools, Leases, Reconciler, Capacity + schemaVersion, validated with the same rules the agent applies.</summary>
public class ClusterSettingsLoaderTests
{
    /// <summary>Adds <c>schemaVersion: 1</c> unless the JSON sets it.</summary>
    private static ClusterSettingsLoadResult Load(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject;
        if (node is not null && !node.ContainsKey(ClusterSettings.SchemaVersionKey))
        {
            node[ClusterSettings.SchemaVersionKey] = 1;
        }

        return ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(node?.ToJsonString() ?? json));
    }

    private static IReadOnlyList<string> Errors(string json) => Assert.IsType<ClusterSettingsInvalid>(Load(json).Value).Errors;

    private static IReadOnlyList<string> RawErrors(string text) =>
        Assert.IsType<ClusterSettingsInvalid>(ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(text)).Value).Errors;
    [Fact]
    public void LeasesAndReconciler_Bind()
    {
        var settings = Assert.IsType<ClusterSettingsLoaded>(Load("""
            {
              "Leases": { "TtlSeconds": 300, "RenewIntervalSeconds": 60 },
              "Reconciler": { "IntervalSeconds": 20, "AllowedVmNamePatterns": [ "k8s-*", "node-?" ] }
            }
            """).Value).Settings;

        Assert.Equal(300, settings.Leases.TtlSeconds);
        Assert.Equal(60, settings.Leases.RenewIntervalSeconds);
        Assert.Equal(20, settings.Reconciler.IntervalSeconds);
        Assert.Equal(["k8s-*", "node-?"], settings.Reconciler.EffectiveAllowedVmNamePatterns);
    }

    [Fact]
    public void LeasesAndReconciler_Defaults()
    {
        var settings = Assert.IsType<ClusterSettingsLoaded>(Load("{}").Value).Settings;

        Assert.Equal(120, settings.Leases.TtlSeconds);
        Assert.Equal(30, settings.Leases.RenewIntervalSeconds);
        Assert.Equal(10, settings.Reconciler.IntervalSeconds);
        Assert.Equal(["*"], settings.Reconciler.EffectiveAllowedVmNamePatterns);
    }

    [Theory]
    [InlineData("""{ "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 41 } }""", "RenewIntervalSeconds")]
    [InlineData("""{ "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 0 } }""", "RenewIntervalSeconds")]
    [InlineData("""{ "Leases": { "TtlSeconds": 10 } }""", "TtlSeconds")]
    [InlineData("""{ "Reconciler": { "IntervalSeconds": 31 } }""", "IntervalSeconds")]
    [InlineData("""{ "Reconciler": { "IntervalSeconds": 0 } }""", "IntervalSeconds")]
    [InlineData("""{ "Reconciler": { "AllowedVmNamePatterns": [ "" ] } }""", "AllowedVmNamePatterns")]
    public void InvalidLeaseOrReconcilerSettings_AreReported(string json, string mentioned)
    {
        Assert.Contains(Errors(json), e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    [Fact]
    public void EmptyAllowedVmNamePatterns_AllowsNoVm()
    {
        var settings = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "Reconciler": { "AllowedVmNamePatterns": [] } }""").Value).Settings;

        Assert.Empty(settings.Reconciler.EffectiveAllowedVmNamePatterns);
    }

    [Fact]
    public void Pools_Bind()
    {
        var pools = Assert.IsType<ClusterSettingsLoaded>(Load("""
            {
              "Pools": {
                "Default": { "Enabled": false, "QuotaGB": 100 },
                "AllowImplicit": false,
                "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-k3s-*" ] }, { "Name": "dev" } ]
              }
            }
            """).Value).Settings.Pools;

        Assert.False(pools.Default.Enabled);
        Assert.Equal(100, pools.Default.QuotaGB);
        Assert.False(pools.AllowImplicit);
        Assert.Equal(2, pools.EffectiveOverrides.Count);
        Assert.Equal(2000, pools.EffectiveOverrides[0].QuotaGB);
        Assert.Equal(["prod-k3s-*"], pools.EffectiveOverrides[0].VmNamePatterns!);
        Assert.Null(pools.EffectiveOverrides[1].QuotaGB);
    }

    [Fact]
    public void Pools_DefaultsAndNullQuota()
    {
        var pools = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "Pools": { "Default": { "Enabled": true, "QuotaGB": null }, "Overrides": [] } }""").Value).Settings.Pools;
        var defaults = Assert.IsType<ClusterSettingsLoaded>(Load("{}").Value).Settings.Pools;

        Assert.Null(pools.Default.QuotaGB);
        Assert.Empty(pools.EffectiveOverrides);
        Assert.True(defaults.Default.Enabled);
        Assert.Null(defaults.Default.QuotaGB);
        Assert.True(defaults.AllowImplicit);
        Assert.Empty(defaults.EffectiveOverrides);
    }

    [Theory]
    [InlineData("\"con\"", "'con'", "reserved Windows device name")]
    [InlineData("\"nul\"", "'nul'", "reserved Windows device name")]
    [InlineData("\"___\"", "'___'", "empty")]
    [InlineData("\"a_b\"", "'a_b'", "'_'")]
    [InlineData("\"-bad\"", "'-bad'", "'-'")]
    [InlineData("\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", "'aaaaaaaa", "64 characters")]
    [InlineData("null", "(missing)", "no pool name")]
    public void InvalidOverrideName_IsFatal_AndNamesIndexValueAndReason(string nameJson, string originalShown, string reason)
    {
        var errors = Errors($$"""{ "Pools": { "Overrides": [ { "Name": "fine", "VmNamePatterns": ["a-*"] }, { "Name": {{nameJson}} } ] } }""");

        var error = Assert.Single(errors);
        Assert.Contains("Pools:Overrides[1]:Name", error, StringComparison.Ordinal);
        Assert.Contains(originalShown, error, StringComparison.Ordinal);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }

    [Fact]
    public void MissingOverrideName_IsFatal()
    {
        var error = Assert.Single(Errors("""{ "Pools": { "Overrides": [ { "QuotaGB": 5 } ] } }"""));

        Assert.Contains("Pools:Overrides[0]:Name (missing)", error, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidNameAndDuplicatePair_AreReportedTogether()
    {
        var errors = Errors("""
            { "Pools": { "Overrides": [
                { "Name": "Prod-K3s" },
                { "Name": "con" },
                { "Name": "__prod-k3s" },
                { "Name": "dev" }
            ] } }
            """);

        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, e => e.Contains("Pools:Overrides[1]:Name 'con'", StringComparison.Ordinal) && e.Contains("reserved", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Pools:Overrides[0]:Name 'Prod-K3s'", StringComparison.Ordinal)
                                     && e.Contains("Pools:Overrides[2]:Name '__prod-k3s'", StringComparison.Ordinal)
                                     && e.Contains("'prod-k3s'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Prod-K3s")]
    [InlineData("_prod-k3s")]
    public void OverrideNamesThatNormaliseCleanly_AreAccepted(string name)
    {
        Assert.IsType<ClusterSettingsLoaded>(Load($$"""{ "Pools": { "Overrides": [ { "Name": "{{name}}" } ] } }""").Value);
    }

    [Theory]
    [InlineData("""{ "Pools": { "Default": { "QuotaGB": 0 } } }""", "Pools:Default:QuotaGB")]
    [InlineData("""{ "Pools": { "Overrides": [ { "Name": "a", "QuotaGB": -1 } ] } }""", "Pools:Overrides[0]:QuotaGB")]
    [InlineData("""{ "Pools": { "Overrides": [ { "Name": "a", "VmNamePatterns": [ "" ] } ] } }""", "Pools:Overrides[0]:VmNamePatterns")]
    public void InvalidPoolValues_AreReported(string json, string mentioned)
    {
        Assert.Contains(Errors(json), e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    [Fact]
    public void RenewIntervalOfExactlyAThird_IsValid()
    {
        Assert.IsType<ClusterSettingsLoaded>(Load("""{ "Leases": { "TtlSeconds": 90, "RenewIntervalSeconds": 30 } }""").Value);
    }


    [Theory]
    [InlineData("")]
    [InlineData("{ \"schemaVersion\": 1, \"Pools\": { \"Default\": ")]
    [InlineData("\u0000\u0001garbage")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{ \"schemaVersion\": 0 }")]
    [InlineData("{ \"schemaVersion\": \"one\" }")]
    public void TruncatedGarbageOrMissingSchemaVersion_IsInvalid(string text)
    {
        Assert.NotEmpty(RawErrors(text));
    }

    [Fact]
    public void UnknownKeys_AreIgnored_AndReported()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "Future": { "x": 1 }, "Pools": { "Shiny": true }, "Leases": { "TtlSeconds": 300, "RenewIntervalSeconds": 60 } }""").Value);

        Assert.Equal(300, loaded.Settings.Leases.TtlSeconds);
        Assert.Contains(loaded.UnknownKeys, k => k.StartsWith("Future", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(loaded.UnknownKeys, k => k.Equals("Pools:Shiny", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(loaded.Data.Keys, k => k.StartsWith("Future", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HigherSchemaVersion_IsAccepted_AndFlagged()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(Load("""{ "schemaVersion": 7, "Capacity": { "ReservePercent": 20 } }""").Value);

        Assert.True(loaded.IsNewerSchema);
        Assert.Equal(20, loaded.Settings.Capacity.ReservePercent);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(50, true)]
    [InlineData(51, false)]
    public void ReservePercent_IsValidated(int percent, bool valid)
    {
        var result = Load($$"""{ "Capacity": { "ReservePercent": {{percent}} } }""");

        Assert.Equal(valid, result.Value is ClusterSettingsLoaded);
    }

    [Fact]
    public void DefaultDocument_IsValid_AndMatchesDefaults()
    {
        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(ClusterSettingsLoader.DefaultDocument())).Value);
        var defaults = ClusterSettings.Defaults();

        Assert.Equal(ClusterSettings.CurrentSchemaVersion, loaded.Settings.SchemaVersion);
        Assert.Equal(defaults.Leases.TtlSeconds, loaded.Settings.Leases.TtlSeconds);
        Assert.Equal(defaults.Capacity.ReservePercent, loaded.Settings.Capacity.ReservePercent);
        Assert.True(loaded.Settings.Pools.Default.Enabled);
        Assert.Equal(["*"], loaded.Settings.Reconciler.EffectiveAllowedVmNamePatterns);
    }

    [Fact]
    public void Hash_IsSha256OfTheBytes()
    {
        var bytes = Encoding.UTF8.GetBytes(ClusterSettingsLoader.DefaultDocument());
        var loaded = Assert.IsType<ClusterSettingsLoaded>(ClusterSettingsLoader.FromJson("cluster.json", bytes).Value);

        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), loaded.Hash);
    }
}
