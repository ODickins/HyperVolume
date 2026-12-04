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
    public void AllErrorsAreReportedTogether()
    {
        Assert.Equal(2, Errors("""{ "Agent": { "Port": 0, "RootPollIntervalSeconds": 0 } }""").Count);
    }

    [Fact]
    public void ClusterConfigPollSeconds_DefaultsTo30_AndIsValidated()
    {
        Assert.Equal(30, Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings.Agent.ClusterConfigPollSeconds);
        Assert.Equal(5, Assert.IsType<SettingsLoaded>(Load("""{ "Agent": { "ClusterConfigPollSeconds": 5 } }""").Value).Settings.Agent.ClusterConfigPollSeconds);
        Assert.Contains(Errors("""{ "Agent": { "ClusterConfigPollSeconds": 0 } }"""), e => e.Contains("Agent:ClusterConfigPollSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public void MaxConnectionsPerVm_DefaultsTo16_AndIsValidated()
    {
        // R2-001: the per-VM connection cap is configurable, within the host-wide limit.
        Assert.Equal(16, Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings.Agent.MaxConnectionsPerVm);
        Assert.Equal(4, Assert.IsType<SettingsLoaded>(Load("""{ "Agent": { "MaxConnectionsPerVm": 4 } }""").Value).Settings.Agent.MaxConnectionsPerVm);
        Assert.Contains(Errors("""{ "Agent": { "MaxConnectionsPerVm": 0 } }"""), e => e.Contains("Agent:MaxConnectionsPerVm", StringComparison.Ordinal));
        Assert.Contains(Errors("""{ "Agent": { "MaxConnectionsPerVm": 129 } }"""), e => e.Contains("Agent:MaxConnectionsPerVm", StringComparison.Ordinal));
    }

    [Fact]
    public void HyperVTimeoutSeconds_DefaultsTo30_AndIsValidated_5To300()
    {
        Assert.Equal(30, Assert.IsType<SettingsLoaded>(Load("{}").Value).Settings.Agent.HyperVTimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(60), Assert.IsType<SettingsLoaded>(Load("""{ "Agent": { "HyperVTimeoutSeconds": 60 } }""").Value).Settings.Agent.HyperVTimeout);
        Assert.Contains(Errors("""{ "Agent": { "HyperVTimeoutSeconds": 4 } }"""), e => e.Contains("Agent:HyperVTimeoutSeconds must be between 5 and 300", StringComparison.Ordinal));
        Assert.Contains(Errors("""{ "Agent": { "HyperVTimeoutSeconds": 301 } }"""), e => e.Contains("Agent:HyperVTimeoutSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public void LegacyClusterSections_AreNoted_NotValidated_AndBecomeASeedDocument()
    {
        var loaded = Assert.IsType<SettingsLoaded>(Load("""
            {
              "Agent": { "Port": 5000 },
              "Pools": { "Overrides": [ { "Name": "prod-k3s", "QuotaGB": 2000, "VmNamePatterns": [ "prod-*" ] } ] },
              "Leases": { "TtlSeconds": 5 }
            }
            """).Value);

        Assert.Equal(["Pools", "Leases"], loaded.Legacy.Names);
        var seed = ClusterSettingsLoader.FromJson("cluster.json", Encoding.UTF8.GetBytes(loaded.Legacy.Json!));
        // Seeding validates like any cluster.json: the bad TTL is reported, never applied.
        Assert.Contains(Assert.IsType<ClusterSettingsInvalid>(seed.Value).Errors, e => e.Contains("TtlSeconds", StringComparison.Ordinal));
    }

    [Fact]
    public void NoClusterSections_MeansNoLegacy()
    {
        Assert.False(Assert.IsType<SettingsLoaded>(Load("""{ "Agent": { "Port": 5000 } }""").Value).Legacy.Any);
    }
}
