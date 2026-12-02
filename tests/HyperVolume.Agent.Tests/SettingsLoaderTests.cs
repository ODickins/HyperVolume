using System.Text;
using HyperVolume.Agent.Configuration;
using Serilog;
using Serilog.Events;

namespace HyperVolume.Agent.Tests;

public class SettingsLoaderTests
{
    private static SettingsLoadResult Load(string json) => SettingsLoader.FromJson("agent.json", Encoding.UTF8.GetBytes(json));

    private static IReadOnlyList<string> Errors(string json) => Assert.IsType<SettingsInvalid>(Load(json).Value).Errors;

    [Fact]
    public void FullFile_Binds()
    {
        var loaded = Assert.IsType<SettingsLoaded>(Load("""
            {
              "Agent": { "VhdRoot": "C:\\ClusterStorage\\Volume1\\hypervolume", "Port": 5000, "RootPollIntervalSeconds": 30 },
              "Logging": { "Directory": "D:\\logs", "MinimumLevel": "Debug", "RollingInterval": "Hour", "FileSizeLimitMB": 10, "RetainedFileCount": 3 }
            }
            """).Value);

        var agent = loaded.Settings.Agent;
        var logging = loaded.Settings.Logging;
        Assert.Equal(@"C:\ClusterStorage\Volume1\hypervolume", agent.VhdRoot);
        Assert.Equal(5000, agent.Port);
        Assert.Equal(30, agent.RootPollIntervalSeconds);
        Assert.Equal(@"D:\logs", logging.Directory);
        Assert.Equal(LogEventLevel.Debug, logging.MinimumLevel);
        Assert.Equal(RollingInterval.Hour, logging.RollingInterval);
        Assert.Equal(10, logging.FileSizeLimitMB);
        Assert.Equal(3, logging.RetainedFileCount);
    }

    [Fact]
    public void EmptyObject_UsesDefaults()
    {
        var settings = Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings;

        Assert.Equal("", settings.Agent.VhdRoot);
        Assert.Null(settings.Agent.VhdRootOrNull);
        Assert.Equal(54810, settings.Agent.Port);
        Assert.Equal(15, settings.Agent.RootPollIntervalSeconds);
        Assert.EndsWith(@"HyperVolume\logs", settings.Logging.Directory, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(50, settings.Logging.FileSizeLimitMB);
        Assert.Equal(14, settings.Logging.RetainedFileCount);
    }

    [Fact]
    public void ExtraSectionsAndKeys_AreIgnored()
    {
        Assert.IsType<SettingsLoaded>(Load("""{ "Agent": { "Future": 1 }, "Csi": { "x": true } }""").Value);
    }

    [Fact]
    public void MissingFile_IsDefaultsAndNotAnError()
    {
        using var temp = new TempDirectory();

        var loaded = Assert.IsType<SettingsLoaded>(SettingsLoader.Load(temp.Combine("agent.json")).Value);

        Assert.False(loaded.FileExists);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[1,2]")]
    public void MalformedJson_IsInvalid(string json)
    {
        Assert.NotEmpty(Errors(json));
    }

    [Theory]
    [InlineData("""{ "Agent": { "Port": "abc" } }""", "Port")]
    [InlineData("""{ "Agent": { "Port": 0 } }""", "Agent:Port")]
    [InlineData("""{ "Agent": { "VhdRoot": "relative\\path" } }""", "Agent:VhdRoot")]
    [InlineData("""{ "Agent": { "RootPollIntervalSeconds": 0 } }""", "RootPollIntervalSeconds")]
    [InlineData("""{ "Logging": { "Directory": "" } }""", "Logging:Directory")]
    [InlineData("""{ "Logging": { "MinimumLevel": "Loud" } }""", "MinimumLevel")]
    [InlineData("""{ "Logging": { "MinimumLevel": "99" } }""", "MinimumLevel")]
    [InlineData("""{ "Logging": { "RollingInterval": "Fortnight" } }""", "RollingInterval")]
    [InlineData("""{ "Logging": { "FileSizeLimitMB": 0 } }""", "FileSizeLimitMB")]
    [InlineData("""{ "Logging": { "RetainedFileCount": 0 } }""", "RetainedFileCount")]
    public void InvalidValues_AreReported(string json, string mentioned)
    {
        Assert.Contains(Errors(json), e => e.Contains(mentioned, StringComparison.Ordinal));
    }

    [Fact]
    public void LeasesAndReconciler_Bind()
    {
        var settings = Assert.IsType<SettingsLoaded>(Load("""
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
        var settings = Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings;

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
        var settings = Assert.IsType<SettingsLoaded>(Load("""{ "Reconciler": { "AllowedVmNamePatterns": [] } }""").Value).Settings;

        Assert.Empty(settings.Reconciler.EffectiveAllowedVmNamePatterns);
    }

    [Fact]
    public void Pools_Bind()
    {
        var pools = Assert.IsType<SettingsLoaded>(Load("""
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
        var pools = Assert.IsType<SettingsLoaded>(Load("""{ "Pools": { "Default": { "Enabled": true, "QuotaGB": null }, "Overrides": [] } }""").Value).Settings.Pools;
        var defaults = Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings.Pools;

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
        Assert.IsType<SettingsLoaded>(Load($$"""{ "Pools": { "Overrides": [ { "Name": "{{name}}" } ] } }""").Value);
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
        Assert.IsType<SettingsLoaded>(Load("""{ "Leases": { "TtlSeconds": 90, "RenewIntervalSeconds": 30 } }""").Value);
    }

    [Fact]
    public void AllErrorsAreReportedTogether()
    {
        Assert.Equal(2, Errors("""{ "Agent": { "Port": 0, "RootPollIntervalSeconds": 0 } }""").Count);
    }
}
