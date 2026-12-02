using System.Text.Json.Nodes;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests;

public sealed class ConfigureCommandTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    private string SettingsPath => _temp.Combine("settings", "agent.json");

    public void Dispose() => _temp.Dispose();

    private int Run(params string[] args) => ConfigureCommand.Run(args, SettingsPath, _out, _err, secureSettingsDirectory: false);

    private JsonObject ReadSettings() => (JsonObject)JsonNode.Parse(File.ReadAllText(SettingsPath))!;

    private string MakeRoot()
    {
        var root = _temp.Combine("csv", "hypervolume");
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void NoFile_NoArgs_CreatesDefaults()
    {
        Assert.Equal(0, Run());

        var json = ReadSettings();
        Assert.Equal("", (string?)json["Agent"]!["VhdRoot"]);
        Assert.Equal(54810, (int)json["Agent"]!["Port"]!);
        Assert.Equal(15, (int)json["Agent"]!["RootPollIntervalSeconds"]!);
        Assert.Equal("Information", (string?)json["Logging"]!["MinimumLevel"]);
        Assert.Equal("Day", (string?)json["Logging"]!["RollingInterval"]);
        Assert.Equal(50, (int)json["Logging"]!["FileSizeLimitMB"]!);
        Assert.Equal(14, (int)json["Logging"]!["RetainedFileCount"]!);
        Assert.Equal(120, (int)json["Leases"]!["TtlSeconds"]!);
        Assert.Equal(30, (int)json["Leases"]!["RenewIntervalSeconds"]!);
        Assert.Equal(10, (int)json["Reconciler"]!["IntervalSeconds"]!);
        Assert.Equal("*", (string?)json["Reconciler"]!["AllowedVmNamePatterns"]![0]);
        Assert.True((bool)json["Pools"]!["Default"]!["Enabled"]!);
        Assert.Null(json["Pools"]!["Default"]!["QuotaGB"]);
        Assert.True((bool)json["Pools"]!["AllowImplicit"]!);
        Assert.Empty(json["Pools"]!["Overrides"]!.AsArray());
        var loaded = Assert.IsType<SettingsLoaded>(SettingsLoader.Load(SettingsPath).Value);
        Assert.Equal(["*"], loaded.Settings.Reconciler.EffectiveAllowedVmNamePatterns);
        Assert.True(loaded.Settings.Pools.Default.Enabled);
        Assert.Empty(loaded.Settings.Pools.EffectiveOverrides);
    }

    [Fact]
    public void InvalidOverrideName_FailsWithSameMessage_AndLeavesFileUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        const string original = """{ "Agent": { "Port": 5000 }, "Pools": { "Overrides": [ { "Name": "con" }, { "Name": "a" }, { "Name": "A" } ] } }""";
        File.WriteAllText(SettingsPath, original);

        Assert.Equal(1, Run("--log-level", "Debug"));

        Assert.Equal(original, File.ReadAllText(SettingsPath));
        var expected = Assert.IsType<SettingsInvalid>(SettingsLoader.Load(SettingsPath).Value).Errors;
        Assert.Equal(2, expected.Count);
        Assert.All(expected, message => Assert.Contains(message, _err.ToString(), StringComparison.Ordinal));
        Assert.Contains("Pools:Overrides[0]:Name 'con'", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidOverrideName_FailsEvenWithNoOptions()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        const string original = """{ "Pools": { "Overrides": [ { "Name": "___" } ] } }""";
        File.WriteAllText(SettingsPath, original);

        Assert.NotEqual(0, Run());

        Assert.Equal(original, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void NoFile_WithVhdRoot_CreatesFileAndMarker()
    {
        var root = MakeRoot();

        Assert.Equal(0, Run("--vhd-root", root));

        Assert.Equal(root, (string?)ReadSettings()["Agent"]!["VhdRoot"]);
        Assert.True(File.Exists(Path.Combine(root, VhdRootMarker.FileName)));
    }

    [Fact]
    public void ExistingFile_UpdatesOnlyPassedKeys_PreservesEverythingElse()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """
            {
              // comment
              "Agent": { "VhdRoot": "C:\\old", "Port": 5000, "Custom": "keep" },
              "Logging": { "MinimumLevel": "Debug" },
              "Csi": { "Something": [1, 2, 3] },
            }
            """);
        var root = MakeRoot();

        Assert.Equal(0, Run("--vhd-root", root));

        var json = ReadSettings();
        Assert.Equal(root, (string?)json["Agent"]!["VhdRoot"]);
        Assert.Equal(5000, (int)json["Agent"]!["Port"]!);
        Assert.Equal("keep", (string?)json["Agent"]!["Custom"]);
        Assert.Equal("Debug", (string?)json["Logging"]!["MinimumLevel"]);
        Assert.Null(json["Logging"]!["RetainedFileCount"]);
        Assert.Equal(3, json["Csi"]!["Something"]!.AsArray().Count);
    }

    [Fact]
    public void ExistingFile_NoArgs_IsNotRewritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        const string original = """{ "Agent": { "Port": 5000 } }""";
        File.WriteAllText(SettingsPath, original);

        Assert.Equal(0, Run());

        Assert.Equal(original, File.ReadAllText(SettingsPath));
        Assert.Contains("No changes", _out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingFile_SameValue_IsNotRewritten()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        const string original = """{"Agent":{"Port":5000}}""";
        File.WriteAllText(SettingsPath, original);

        Assert.Equal(0, Run("--port", "5000"));

        Assert.Equal(original, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void MissingSection_IsAdded()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "Agent": { "Port": 5000 } }""");

        Assert.Equal(0, Run("--log-level", "Warning"));

        Assert.Equal("Warning", (string?)ReadSettings()["Logging"]!["MinimumLevel"]);
    }

    [Fact]
    public void InvalidExistingFile_FailsAndLeavesItUntouched()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        const string broken = "{ this is not json";
        File.WriteAllText(SettingsPath, broken);

        Assert.Equal(1, Run("--port", "5000"));

        Assert.Equal(broken, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void ResultThatWouldBeInvalid_IsRejectedWithoutWriting()
    {
        Assert.Equal(1, Run("--root-poll-interval", "0"));

        Assert.False(File.Exists(SettingsPath));
        Assert.Contains("RootPollIntervalSeconds", _err.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--bogus", "x")]
    [InlineData("--port")]
    [InlineData("--port", "abc")]
    [InlineData("--vhd-root", "relative\\path")]
    public void BadArguments_AreUsageErrors(params string[] args)
    {
        Assert.Equal(2, Run(args));
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact]
    public void Help_PrintsUsage()
    {
        Assert.Equal(0, Run("--help"));
        Assert.Contains("--vhd-root", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains(ConfigureCommand.CreateVhdRootFlag, _out.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\ClusterStorage\Volume1\hypervolume\", @"C:\ClusterStorage\Volume1\hypervolume")]
    [InlineData("C:\\ClusterStorage\\Volume1\\hypervolume\"", @"C:\ClusterStorage\Volume1\hypervolume")]
    [InlineData(@"  C:\a\..\b  ", @"C:\b")]
    [InlineData("", "")]
    public void VhdRoot_IsNormalised(string input, string expected)
    {
        var parsed = ConfigureCommand.ParseVhdRoot(input);

        Assert.Null(parsed.Error);
        Assert.Equal(expected, (string?)parsed.Value);
    }

    // msiexec: --vhd-root "C:\x\" --create-vhd-root arrives as ONE argument (\" escapes the quote).
    [Theory]
    [InlineData("C:\\ClusterStorage\\Volume1\\HyperVolume\" --create-vhd-root")]
    [InlineData(@"C:\a\b<c")]
    [InlineData(@"C:\a\b*")]
    [InlineData(@"C:\a\b?")]
    [InlineData(@"C:\a\b|c")]
    [InlineData(@"C:\a:b")]
    public void VhdRoot_WithCharactersWindowsNeverAllows_IsRejected(string input)
    {
        Assert.NotNull(ConfigureCommand.ParseVhdRoot(input).Error);
        Assert.Equal(2, Run("--vhd-root", input)); // bad option value = usage error
        Assert.False(File.Exists(SettingsPath));
    }

    [Theory]
    [InlineData(@"\\?\C:\ClusterStorage\Volume1\hypervolume")]
    [InlineData(@"\\server\share\hypervolume")]
    public void VhdRoot_PrefixedOrUncPaths_AreAccepted(string input) =>
        Assert.Null(ConfigureCommand.ParseVhdRoot(input).Error);

    [Fact]
    public void MissingVhdRoot_IsNotCreatedWithoutFlag_ButSettingsAreSaved()
    {
        var root = _temp.Combine("csv", "hypervolume");
        Directory.CreateDirectory(_temp.Combine("csv"));

        Assert.Equal(0, Run("--vhd-root", root));

        Assert.False(Directory.Exists(root));
        Assert.Equal(root, (string?)ReadSettings()["Agent"]!["VhdRoot"]);
        Assert.Contains("marker not written", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CreateFlag_CreatesMissingLeafFolderAndMarker()
    {
        var root = _temp.Combine("csv", "hypervolume");
        Directory.CreateDirectory(_temp.Combine("csv"));

        Assert.Equal(0, Run("--vhd-root", root, ConfigureCommand.CreateVhdRootFlag));

        Assert.True(File.Exists(Path.Combine(root, VhdRootMarker.FileName)));
        Assert.Contains("Created VHDX root folder", _out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CreateFlag_DoesNotCreateWhenParentIsMissing()
    {
        var root = _temp.Combine("no-such-volume", "hypervolume");

        Assert.Equal(0, Run("--vhd-root", root, ConfigureCommand.CreateVhdRootFlag));

        Assert.False(Directory.Exists(_temp.Combine("no-such-volume")));
        Assert.Contains("parent folder", _err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingMarker_IsLeftAlone()
    {
        var root = MakeRoot();
        var marker = Path.Combine(root, VhdRootMarker.FileName);
        File.WriteAllText(marker, "original");

        Assert.Equal(0, Run("--vhd-root", root));

        Assert.Equal("original", File.ReadAllText(marker));
    }
}
