extern alias driver;

using System.Text.RegularExpressions;
using Csi.V1;
using driver::HyperVolume.Csi.Agent;
using Grpc.Core;
using HyperVolume.Csi.FakeAgent;
using Microsoft.Extensions.DependencyInjection;

namespace HyperVolume.Csi.Tests;

/// <summary>
/// The agent's "never log a key" rule, for the driver: the agent key (read from the mounted Secret) and CSI
/// <c>secrets</c> maps (fields marked <c>csi_secret</c>) never reach a log. A protobuf message's ToString() prints every
/// field, secrets included, so no request or response object may be logged at all.
/// </summary>
public sealed partial class NeverLogAKeyTests : IDisposable
{
    private const string Secret = "S3CRET-6f1d0c2a9b8e4d7f";

    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task SecretsInRequests_NeverReachTheLog_EvenAtTrace()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "node", "--log-level", "Trace");
        var node = new Node.NodeClient(driver.Channel);
        var controller = new Controller.ControllerClient(driver.Channel);

        var stage = new NodeStageVolumeRequest { VolumeId = "s/pvc-a", StagingTargetPath = "/staging" };
        stage.Secrets.Add("authKey", Secret);
        stage.VolumeContext.Add("note", "never-echoed-7f3");
        var create = new CreateVolumeRequest { Name = "pvc-a" };
        create.Secrets.Add("authKey", Secret);
        create.Parameters.Add("note", "never-echoed-7f3");

        await Assert.ThrowsAsync<RpcException>(() => node.NodeStageVolumeAsync(stage).ResponseAsync);
        await Assert.ThrowsAsync<RpcException>(() => controller.CreateVolumeAsync(create).ResponseAsync);

        var logged = driver.Logs.Everything;
        Assert.Contains("/csi.v1.Node/NodeStageVolume", logged, StringComparison.Ordinal);
        Assert.Contains("/csi.v1.Controller/CreateVolume", logged, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret[..12], logged, StringComparison.Ordinal);
        // Volume IDs may appear in status details (they reach pod events on purpose); the request object never does.
        Assert.DoesNotContain("never-echoed-7f3", logged, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task TheKey_IsNeverLogged_AtStartup()
    {
        var keyFile = _folder.File("authKey");
        await File.WriteAllTextAsync(keyFile, Secret);

        // No agent here (no vsock): the readiness loop reads the key, fails to connect and logs that.
        await using var driver = await RunningDriver.StartAsync(_folder, "node", "--log-level", "Trace", "--key-file", keyFile);
        await AgentHarness.Eventually(() => driver.Logs.Everything.Contains("isn't ready", StringComparison.Ordinal), "the readiness loop's first attempt");

        Assert.DoesNotContain(Secret[..12], driver.Logs.Everything, StringComparison.Ordinal);
    }

    [LinuxTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheKey_IsNeverLogged_TalkingToAnAgent_RightOrWrong(bool accepted)
    {
        var model = new FakeAgentModel(TimeProvider.System);
        model.AddPool("team-a", accepted ? Secret : "the-agent-has-another-key");
        model.AddVm(AgentHarness.VmA, "node-a", "team-a");
        await using var agent = new FakeAgentServer(model, TimeProvider.System, _folder.Path);
        var socket = agent.Listen(AgentHarness.VmA);
        var keyFile = _folder.File("authKey");
        await File.WriteAllTextAsync(keyFile, Secret + "\n");

        await using var driver = await RunningDriver.StartAsync(
            _folder, "node",
            services => services.AddSingleton<IAgentTransport>(new UnixSocketAgentTransport(socket)),
            "--log-level", "Trace", "--key-file", keyFile);
        await AgentHarness.Eventually(() => driver.Logs.Everything.Contains(accepted ? "The agent is ready" : "refused the key", StringComparison.Ordinal), "the readiness loop's first handshake");

        Assert.NotEmpty(agent.Requests);
        Assert.DoesNotContain(Secret[..12], driver.Logs.Everything, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void DriverSource_NeverLogsMessagesOrSecrets()
    {
        var source = Path.Combine(Repo.Root().FullName, "src", "HyperVolume.Csi");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);

        var offending = new List<string>();
        foreach (var file in files)
        {
            var text = string.Join('\n', File.ReadLines(file).Select(l => l.TrimStart().StartsWith("//", StringComparison.Ordinal) ? string.Empty : l));

            // Destructuring anywhere (Serilog-style {@...} renders whole objects), and the protobuf JSON formatter.
            foreach (Match m in Regex.Matches(text, @"\{@|JsonFormatter"))
            {
                offending.Add($"{file}:{Line(text, m.Index)}: {m.Value}");
            }

            // Every logging call's arguments: no request/response objects, no secrets maps, no key material.
            foreach (Match call in LogCall().Matches(text))
            {
                if (Offence(call.Groups["args"].Value) is { } offence)
                {
                    offending.Add($"{file}:{Line(text, call.Index)}: {offence}");
                }
            }
        }

        Assert.Empty(offending);
    }

    [LinuxTheory]
    [InlineData("""logger.LogInformation("Got {Request}", request);""")]
    [InlineData("""logger.LogDebug("Got {Request}", request.ToString());""")]
    [InlineData("""logger.Log(level, "Secrets {S}", request.Secrets);""")]
    [InlineData("""logger.LogWarning("Stage {Request}",\n    context, request);""")]
    [InlineData("""logger.LogInformation("Key {Key}", key);""")]
    [InlineData("""logger.LogInformation("Done {Response}", response);""")]
    [InlineData("""logger.LogError("Bad {Text}", File.ReadAllText(options.KeyFile));""")]
    [InlineData("""logger.LogInformation($"Stage {request}");""")]
    [InlineData("""logger.LogDebug("Token {Token}", token);""")]
    [InlineData("""logger.LogDebug("Token {Token}", _token);""")]
    [InlineData("""logger.LogWarning("Read {Text}", File.ReadAllText(TokenPath));""")]
    [InlineData("""logger.LogDebug("Header {H}", request.Headers.Authorization);""")]
    [InlineData("""logger.LogDebug("Header {H}", bearer);""")]
    public void TheScan_CatchesTheseLines(string line)
    {
        var call = LogCall().Match(line);
        Assert.True(call.Success);
        Assert.NotNull(Offence(call.Groups["args"].Value));
    }

    [LinuxTheory]
    [InlineData("""logger.LogDebug("CSI {Method} OK in {ElapsedMs} ms", context.Method, ElapsedMs(started));""")]
    [InlineData("""logger.LogInformation("Stage {VolumeId}", request.VolumeId);""")]
    [InlineData("""logger.LogInformation("Removed a stale socket at {SocketPath}", options.SocketPath);""")]
    [InlineData("""logger.LogWarning("--key-file is ignored in resizer mode (the \"key\" is never read)");""")]
    [InlineData("""logger.LogWarning("Orphan check skipped: {Reason}", failed.Reason, cancellationToken);""")]
    public void TheScan_AllowsTheseLines(string line)
    {
        var call = LogCall().Match(line);
        Assert.True(call.Success);
        Assert.Null(Offence(call.Groups["args"].Value));
    }

    /// <summary>
    /// Why a logging call's arguments are not allowed, or null. Message templates must be constant (an interpolated
    /// message hides its values from this scan); the text of string literals is not inspected.
    /// </summary>
    private static string? Offence(string arguments)
    {
        if (arguments.Contains("$\"", StringComparison.Ordinal) || arguments.Contains("$@\"", StringComparison.Ordinal))
        {
            return "interpolated log message";
        }

        var code = StringLiteral().Replace(arguments, "\"\"");
        return ForbiddenLogArgument().Match(code) is { Success: true } bad ? $"logs '{bad.Value}'" : null;
    }

    [GeneratedRegex(@"@?""(?:[^""\\]|\\.)*""")]
    private static partial Regex StringLiteral();

    private static int Line(string text, int index) => text.AsSpan(0, index).Count('\n') + 1;

    /// <summary>A logging call up to its closing <c>);</c>, across lines.</summary>
    [GeneratedRegex(@"\bLog(?:Trace|Debug|Information|Warning|Error|Critical)?\s*\((?<args>[^;]*)\)\s*;", RegexOptions.Singleline)]
    private static partial Regex LogCall();

    /// <summary>
    /// A whole request or response (not a member of it: <c>request.VolumeId</c> is fine), any secrets map, any
    /// ToString() of a message, anything key-like, or the Kubernetes service account token (<c>token</c>, <c>_token</c>,
    /// <c>TokenPath</c>, bearer/Authorization; a <c>cancellationToken</c> is fine).
    /// </summary>
    [GeneratedRegex(@"\b(?:request|response)\b(?!\.(?!ToString\b|Secrets\b)\w)|\.Secrets\b|\bsecrets?\b|\b(?:auth)?key\b|KeyFile\b|ReadAll|(?<![a-z])token|\bbearer\b|\bAuthorization\b", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenLogArgument();
}
