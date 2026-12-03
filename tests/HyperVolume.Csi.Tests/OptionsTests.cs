extern alias driver;

using driver::HyperVolume.Csi.Configuration;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Tests;

public sealed class OptionsTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly string _keyFile;

    public OptionsTests()
    {
        _keyFile = _folder.File("authKey");
        File.WriteAllText(_keyFile, "not-a-real-key");
    }

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public void NodeMode_WithKeyFile_HasTheDefaults()
    {
        var options = Options.Load("--mode", "node", "--key-file", _keyFile);

        Assert.Equal(CsiMode.Node, options.Mode);
        Assert.Equal("/csi/csi.sock", options.SocketPath);
        Assert.Equal(_keyFile, options.KeyFile);
        Assert.False(options.KeyFileIgnored);
        Assert.Equal(LogLevel.Information, options.LogLevel);
        Assert.Equal(54810u, options.AgentPort);
        Assert.Equal("/var/lib/kubelet", options.KubeletDir);
        Assert.Equal("/var/lib/kubelet/plugins/csi.hypervolume.io", options.PluginDir);
        Assert.Equal(TimeSpan.FromSeconds(110), options.ShutdownTimeout);
        Assert.Equal(2, options.AgentClient.MaxConnections);
        Assert.Equal(TimeSpan.FromSeconds(30), options.AgentClient.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(90), options.AgentClient.VolumeOperationTimeout);
        Assert.Equal(DiskIdentityPolicy.Strict, options.DiskIdentity);
        Assert.Equal(1, options.MaxVolumesHeadroom);
        Assert.Null(options.NodeName);
        Assert.Equal(9811, options.HttpPort);
    }

    [LinuxFact]
    public void NodeName_FromTheOption_ElseTheDownwardApisNodeName()
    {
        Assert.Equal("k8s-node-1", Options.Load(["--mode", "resizer"], new() { ["NODE_NAME"] = "k8s-node-1" }).NodeName);
        Assert.Equal("explicit", Options.Load(["--mode", "resizer", "--node-name", "explicit"], new() { ["NODE_NAME"] = "k8s-node-1" }).NodeName);
        Assert.Equal("prefixed", Options.Load(["--mode", "resizer"], new() { ["HYPERVOLUME_CSI_NODENAME"] = "prefixed", ["NODE_NAME"] = "k8s-node-1" }).NodeName);
        Assert.Null(Options.Load(["--mode", "resizer"], new() { ["NODE_NAME"] = " " }).NodeName);
    }

    [LinuxFact]
    public void AgentClientOptions_AreBound_AndRangeChecked()
    {
        var options = Options.Load(
            "--mode", "node", "--key-file", _keyFile, "--agent-connections", "3", "--agent-timeout=20", "--agent-volume-timeout", "100");

        Assert.Equal(3, options.AgentClient.MaxConnections);
        Assert.Equal(TimeSpan.FromSeconds(20), options.AgentClient.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(100), options.AgentClient.VolumeOperationTimeout);

        var errors = Options.Errors("--mode", "node", "--key-file", _keyFile, "--agent-connections", "4", "--agent-timeout", "0", "--agent-volume-timeout", "120");
        Assert.Equal(3, errors.Count);
        Assert.Contains(errors, e => e.StartsWith("--agent-connections: '4' must be a whole number from 1 to 3", StringComparison.Ordinal));
    }

    [LinuxFact]
    public void EveryOption_IsBound_InBothSyntaxes()
    {
        var options = Options.Load(
            "--mode=node", "--endpoint", "unix:///var/lib/kubelet/plugins/csi.hypervolume.io/csi.sock", $"--key-file={_keyFile}",
            "--log-level", "debug", "--agent-port", "50001", "--kubelet-dir", "/var/lib/k0s/kubelet/", "--plugin-dir=/plugins/hv",
            "--shutdown-timeout", "30", "--disk-identity", "Strict", "--max-volumes-headroom", "0");

        Assert.Equal("/var/lib/kubelet/plugins/csi.hypervolume.io/csi.sock", options.SocketPath);
        Assert.Equal(LogLevel.Debug, options.LogLevel);
        Assert.Equal(50001u, options.AgentPort);
        Assert.Equal("/var/lib/k0s/kubelet", options.KubeletDir);
        Assert.Equal("/plugins/hv", options.PluginDir);
        Assert.Equal(TimeSpan.FromSeconds(30), options.ShutdownTimeout);
        Assert.Equal(DiskIdentityPolicy.Strict, options.DiskIdentity);
        Assert.Equal(0, options.MaxVolumesHeadroom);
        Assert.Equal(DiskIdentityPolicy.Off, Options.Load("--mode", "resizer", "--disk-identity=off").DiskIdentity);
    }

    [LinuxFact]
    public void PluginDir_DefaultsUnderAnOverriddenKubeletDir()
    {
        var options = Options.Load("--mode", "resizer", "--kubelet-dir", "/var/lib/k0s/kubelet");

        Assert.Equal("/var/lib/k0s/kubelet/plugins/csi.hypervolume.io", options.PluginDir);
    }

    [LinuxFact]
    public void ResizerMode_NeedsNoKeyFile()
    {
        var options = Options.Load("--mode", "resizer");

        Assert.Equal(CsiMode.Resizer, options.Mode);
        Assert.Null(options.KeyFile);
        Assert.False(options.KeyFileIgnored);
    }

    [LinuxFact]
    public void ResizerMode_IgnoresAKeyFile_WithoutLookingAtIt()
    {
        var options = Options.Load("--mode", "resizer", "--key-file", "/does/not/exist/authKey");

        Assert.Null(options.KeyFile);
        Assert.True(options.KeyFileIgnored);
    }

    [LinuxFact]
    public void NodeMode_WithoutKeyFile_IsInvalid()
    {
        var error = Assert.Single(Options.Errors("--mode", "node"));
        Assert.Contains("--key-file is required in node mode", error, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void NodeMode_WithAMissingKeyFile_IsInvalid()
    {
        var error = Assert.Single(Options.Errors("--mode", "node", "--key-file", _folder.File("missing")));
        Assert.Contains("does not exist", error, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void NodeMode_WithADirectoryAsKeyFile_IsInvalid()
    {
        var error = Assert.Single(Options.Errors("--mode", "node", "--key-file", _folder.Path));
        Assert.Contains("--key-file", error, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Mode_IsRequired()
    {
        var error = Assert.Single(Options.Errors("--endpoint", "/csi/csi.sock"));
        Assert.Contains("--mode is required", error, StringComparison.Ordinal);
    }

    [LinuxTheory]
    [InlineData("controller")]
    [InlineData("")]
    public void Mode_MustBeNodeOrResizer(string mode)
    {
        Assert.Contains(Options.Errors("--mode", mode), e => e.Contains("--mode", StringComparison.Ordinal));
    }

    [LinuxTheory]
    [InlineData("unix:///csi/csi.sock", "/csi/csi.sock")]
    [InlineData("UNIX:///csi/csi.sock", "/csi/csi.sock")]
    [InlineData("/csi/csi.sock", "/csi/csi.sock")]
    public void Endpoint_AcceptsUnixUrlsAndAbsolutePaths(string endpoint, string socketPath)
    {
        Assert.Equal(socketPath, Options.Load("--mode", "resizer", "--endpoint", endpoint).SocketPath);
    }

    [LinuxTheory]
    [InlineData("tcp://127.0.0.1:10000")]
    [InlineData("unix://csi/csi.sock")]
    [InlineData("csi.sock")]
    [InlineData("/csi/")]
    [InlineData("")]
    public void Endpoint_MustBeAnAbsoluteUnixSocketPath(string endpoint)
    {
        var error = Assert.Single(Options.Errors("--mode", "resizer", "--endpoint", endpoint));
        Assert.StartsWith("--endpoint", error, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void Endpoint_MustLeaveRoomForTheBindSuffix()
    {
        var longest = "/" + new string('s', CsiOptionsLoader.MaxSocketPathBytes - 1);
        Assert.Equal(longest, Options.Load("--mode", "resizer", "--endpoint", longest).SocketPath);
        Assert.Equal(107, longest.Length + UnixSocketTakeover.BindSuffixLength);

        var error = Assert.Single(Options.Errors("--mode", "resizer", "--endpoint", longest + "s"));
        Assert.Contains("longer than", error, StringComparison.Ordinal);
    }

    [LinuxTheory]
    [InlineData("--log-level", "loud")]
    [InlineData("--log-level", "None")]
    [InlineData("--log-level", "2")]
    [InlineData("--agent-port", "0")]
    [InlineData("--agent-port", "-1")]
    [InlineData("--agent-port", "port")]
    [InlineData("--shutdown-timeout", "0")]
    [InlineData("--shutdown-timeout", "3601")]
    [InlineData("--shutdown-timeout", "1.5")]
    [InlineData("--kubelet-dir", "var/lib/kubelet")]
    [InlineData("--plugin-dir", "plugins")]
    [InlineData("--disk-identity", "loose")]
    [InlineData("--max-volumes-headroom", "65")]
    [InlineData("--http-port", "65536")]
    [InlineData("--http-port", "-1")]
    public void BadValues_AreReported(string option, string value)
    {
        var error = Assert.Single(Options.Errors("--mode", "resizer", option, value));
        Assert.StartsWith(option, error, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void UnknownOptions_MissingValues_Duplicates_AndStrayArguments_AreReported()
    {
        var errors = Options.Errors("--mode", "resizer", "--node-id", "x", "stray", "--mode", "node", "--log-level");

        Assert.Equal(4, errors.Count);
        Assert.Contains("Unknown option '--node-id'.", errors);
        Assert.Contains("Unexpected argument 'stray'.", errors);
        Assert.Contains("Option '--mode' is given more than once.", errors);
        Assert.Contains("Option '--log-level' needs a value.", errors);
    }

    [LinuxFact]
    public void EveryProblem_IsReportedAtOnce()
    {
        var errors = Options.Errors("--mode", "node", "--endpoint", "tcp://x", "--agent-port", "0");

        Assert.Equal(3, errors.Count);
    }

    [LinuxFact]
    public void EnvironmentVariables_AreRead_AndTheCommandLineWins()
    {
        var environment = new Dictionary<string, string?>
        {
            ["HYPERVOLUME_CSI_MODE"] = "resizer",
            ["HYPERVOLUME_CSI_AGENTPORT"] = "40000",
            ["HYPERVOLUME_CSI_LOGLEVEL"] = "Warning",
            ["UNRELATED"] = "ignored",
        };

        var options = Options.Load(["--log-level", "Error"], environment);

        Assert.Equal(CsiMode.Resizer, options.Mode);
        Assert.Equal(40000u, options.AgentPort);
        Assert.Equal(LogLevel.Error, options.LogLevel);
    }

    [LinuxFact]
    public void UnknownPrefixedEnvironmentVariables_AreReported()
    {
        var error = Assert.Single(Options.Errors(["--mode", "resizer"], new Dictionary<string, string?> { ["HYPERVOLUME_CSI_NODEID"] = "x" }));
        Assert.Equal("Unknown setting 'NODEID'.", error);
    }

    [LinuxFact]
    public void JsonFile_IsRead_AndTheCommandLineWins()
    {
        var settings = _folder.File("settings.json");
        File.WriteAllText(settings, $$"""{ "Mode": "node", "KeyFile": "{{_keyFile}}", "AgentPort": 41000, "LogLevel": "Trace" }""");

        var options = Options.Load("--config", settings, "--log-level", "Critical");

        Assert.Equal(CsiMode.Node, options.Mode);
        Assert.Equal(_keyFile, options.KeyFile);
        Assert.Equal(41000u, options.AgentPort);
        Assert.Equal(LogLevel.Critical, options.LogLevel);
    }

    [LinuxFact]
    public void JsonFile_Missing_Malformed_OrWithUnknownKeys_IsReported()
    {
        Assert.Contains("does not exist", Assert.Single(Options.Errors("--mode", "resizer", "--config", _folder.File("nope.json"))), StringComparison.Ordinal);

        var malformed = _folder.File("bad.json");
        File.WriteAllText(malformed, "{ not json");
        Assert.Contains("cannot read", Assert.Single(Options.Errors("--mode", "resizer", "--config", malformed)), StringComparison.Ordinal);

        var unknown = _folder.File("unknown.json");
        File.WriteAllText(unknown, """{ "Mode": "resizer", "Endpiont": "/csi/csi.sock" }""");
        Assert.Equal("Unknown setting 'Endpiont'.", Assert.Single(Options.Errors("--config", unknown)));
    }

    [LinuxFact]
    public async Task RunAsync_WithInvalidSettings_ExitsWith1()
    {
        Assert.Equal(1, await CsiApp.RunAsync(["--mode", "node", "--endpoint", "tcp://x"]));
    }

    [LinuxTheory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task RunAsync_WithHelp_PrintsUsageAndExitsWith0(string help)
    {
        Assert.Equal(0, await CsiApp.RunAsync([help]));
    }
}
