using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// The whole output of <c>storage</c>, <c>config validate</c>, <c>configure</c>, the shared VHDX-root errors and the
/// help summary, plain (a bare <see cref="StringWriter"/>) and coloured (stripped of its SGR codes).
/// </summary>
public sealed class SetupCommandGoldenTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string SettingsPath => _temp.Combine("local", "agent.json");

    private void WriteSettings(string? root)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, root is null ? """{ "Agent": { } }""" : $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(root)}} } }""");
    }

    private CliRun Storage(CliMode colour, params string[] args)
    {
        WriteSettings(Root);
        var capture = new CliCapture(colour);
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = StorageCommand.Run(args, SettingsPath, "hv01", new ManualTimeProvider(Now), log, capture.Output, capture.Error);
        return capture.Result(code, _temp.Path, sink);
    }

    private CliRun Validate(CliMode colour, string content, string name = "cluster.json")
    {
        var path = _temp.Combine(name);
        File.WriteAllText(path, content);
        var capture = new CliCapture(colour);
        return capture.Result(ConfigValidateCommand.Run(["validate", path], capture.Output, capture.Error), _temp.Path);
    }

    private CliRun Configure(CliMode colour, params string[] args)
    {
        var capture = new CliCapture(colour);
        return capture.Result(ConfigureCommand.Run(args, _temp.Combine("settings", "agent.json"), capture.Output, capture.Error, secureSettingsDirectory: false), _temp.Path);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void StorageShow_AndRegenerate(CliMode colour)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        Golden.Equal(Storage(colour, "show"), StorageCommand.ExitSuccess, """
            VHDX root:  <temp>/root
            Storage ID: (not assigned yet; the agent assigns one when it next checks the root)
            """, "");

        var id = Assert.IsType<StorageIdReady>(StorageIds.Ensure(Root, "hv07", Now).Value).Marker.StorageId;
        Golden.Equal(Storage(colour, "show"), StorageCommand.ExitSuccess, """
            VHDX root:  <temp>/root
            Storage ID: <id>
            Created:    2026-12-02 12:00:00Z
            Created by: hv07
            """, "", (id.ToString(), "<id>"));

        Golden.Equal(Storage(colour, "regenerate-id"), StorageCommand.ExitUsage, "", """
            Refused: regenerate-id needs --confirm.
            A new storage ID changes the topology of every volume on this root: existing PersistentVolumes bound to the old ID won't schedule.
            Only do this on an intentional copy of a VHDX root, so the two roots stop sharing an ID.
            """);
        var run = Storage(colour, "regenerate-id", "--confirm");
        var newId = Assert.IsType<StorageIdReady>(StorageIds.Read(Root).Value).Marker.StorageId;
        Golden.Equal(run, StorageCommand.ExitSuccess, """
            Storage ID of <temp>/root is now <new-id> (was <old-id>).
            WARNING: existing PersistentVolumes bound to the old storage ID won't schedule.
            Running agents pick up the new ID on their next root check.
            """, "", (id.ToString(), "<old-id>"), (newId.ToString(), "<new-id>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void StorageFailures(CliMode colour)
    {
        Golden.Equal(Storage(colour, "show"), StorageCommand.ExitFailure, "", """
            '<temp>/root/.hypervolume' does not exist (VHDX root offline or not configured).
            """);
        Golden.Equal(Storage(colour, "regenerate-id", "--confirm"), StorageCommand.ExitFailure, "", """
            '<temp>/root/.hypervolume' is unreadable (cannot update '<temp>/root/.hypervolume': Could not find a part of the path '<temp>/root/.hypervolume'.). Nothing changed; fix or replace the marker by hand.
            """);
        Golden.Equal(Storage(colour, "--help"), StorageCommand.ExitSuccess, """
            Usage:
              HyperVolume.Agent.exe storage show                     Print the VHDX root's storage ID, created time and host.
              HyperVolume.Agent.exe storage regenerate-id --confirm  Give the root a new storage ID (only for an intentional copy).
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ConfigValidate(CliMode colour)
    {
        // The default document's bytes (and so its hash) follow the platform's line endings: hash what was written.
        var defaults = ClusterSettingsLoader.DefaultDocument();
        var defaultsHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(defaults)));
        Golden.Equal(Validate(colour, defaults), ConfigValidateCommand.ExitValid, $$"""
            Valid cluster settings: <temp>/cluster.json
              schemaVersion 1, SHA-256 {{defaultsHash}}
            """, "");
        Golden.Equal(Validate(colour, """{ "schemaVersion": 2, "Leases": { "TtlSeconds": 120 }, "Extra": 1 }"""), ConfigValidateCommand.ExitValid, """
            Valid cluster settings: <temp>/cluster.json
              schemaVersion 2, SHA-256 18a36882b23a0da41b07d48f00475f0712b8687ab969f8d1f9c90446d33d294d
              Warning: schemaVersion 2 is newer than this agent's (1); keys it doesn't know are ignored.
              Note: unknown key 'Extra' is ignored.
            """, "");
        Golden.Equal(Validate(colour, """{ "schemaVersion": 1, "Leases": { "TtlSeconds": 5 }, "Pools": { "Overrides": [ { "Name": "con" } ] } }"""),
            ConfigValidateCommand.ExitInvalid, "", """
            Invalid cluster settings: <temp>/cluster.json
              Leases:TtlSeconds must be between 30 and 3600 (got 5).
              Leases:RenewIntervalSeconds must be at least 1 and at most a third of Leases:TtlSeconds (1) (got 30).
              Pools:Overrides[0]:Name 'con' is not a valid pool name: 'con' is a reserved Windows device name.
            """);
        Golden.Equal(Validate(colour, """{ "Agent": { "Port": 54810 }, "Pools": { } }""", "agent.json"), ConfigValidateCommand.ExitValid, """
            Valid local agent settings: <temp>/agent.json
              Note: Pools belong in <VhdRoot>\_config\cluster.json; here they are only used to seed a missing cluster.json.
            """, "");
        Golden.Equal(Validate(colour, """{ "Agent": { "Port": 0 } }""", "agent.json"), ConfigValidateCommand.ExitInvalid, "", """
            Invalid local agent settings: <temp>/agent.json
              Agent:Port must be between 1 and 2147483647 (got 0).
            """);
    }

    [Theory]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ConfigValidate_ControlCharactersQuotedFromTheFile_AreEscapedOnTheConsole(CliMode colour)
    {
        // The one intended change to plain output: through the console's CliWriter (colour or not), file content quoted
        // in a problem can't drive the terminal. A bare StringWriter still gets the raw text (the writer escapes, not the command).
        var path = _temp.Combine("cluster.json");
        File.WriteAllText(path, """{ "schemaVersion": 1, "Leases": { "TtlSeconds": "x\u001b[2J" } }""");
        var capture = new CliCapture(colour);

        Assert.Equal(ConfigValidateCommand.ExitInvalid, ConfigValidateCommand.Run(["validate", path], capture.Output, capture.Error));

        var text = capture.Result(1, _temp.Path).Error;
        Assert.Contains("value 'x\\u001B[2J' at 'Leases:TtlSeconds'", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[2J", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b", Golden.StripSgr(text), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ConfigValidate_UsageAndUnreadable(CliMode colour)
    {
        var capture = new CliCapture(colour);
        Golden.Equal(capture.Result(ConfigValidateCommand.Run(["--help"], capture.Output, capture.Error), _temp.Path), ConfigValidateCommand.ExitValid, """
            Usage: HyperVolume.Agent.exe config validate <path>
              Checks a cluster.json (or a local agent.json) and prints every problem. Exit 0 if valid.
            """, "");
        capture = new CliCapture(colour);
        Golden.Equal(capture.Result(ConfigValidateCommand.Run(["validate", _temp.Combine("nope", "x.json")], capture.Output, capture.Error), _temp.Path), ConfigValidateCommand.ExitInvalid, "", """
            Cannot read '<temp>/nope/x.json': Could not find a part of the path '<temp>/nope/x.json'.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Configure_CreatesUpdatesAndRefuses(CliMode colour)
    {
        Directory.CreateDirectory(_temp.Combine("csv"));
        var root = _temp.Combine("csv", "hypervolume");
        Golden.Equal(Configure(colour, "--vhd-root", root), 0, """
            Created <temp>/settings/agent.json
            """, """
            Warning: VHDX root marker not written. The folder '<temp>/csv/hypervolume' does not exist or is not accessible. Create it on the cluster volume, then run configure again.
            The agent will report the VHDX root as unavailable until the marker exists.
            """);
        Golden.Equal(Configure(colour, "--vhd-root", root, "--create-vhd-root"), 0, """
            No changes to <temp>/settings/agent.json
            Created VHDX root folder <temp>/csv/hypervolume
            Wrote VHDX root marker <temp>/csv/hypervolume/.hypervolume
            """, "");
        Golden.Equal(Configure(colour, "--port", "54811"), 0, """
            Updated <temp>/settings/agent.json
            """, "");
        Golden.Equal(Configure(colour, "--port", "54811"), 0, """
            No changes to <temp>/settings/agent.json
            """, "");
        Golden.Equal(Configure(colour, "--port", "0"), 1, "", """
            The resulting settings would be invalid; '<temp>/settings/agent.json' was not changed:
              Agent:Port must be between 1 and 2147483647 (got 0).
            """);
        Golden.Equal(Configure(colour, "--port"), 2, "", $$"""
            Option '--port' needs a value.
            Usage: HyperVolume.Agent.exe configure [options]

            Creates {{SettingsPaths.DefaultSettingsFile}} with defaults if it is missing,
            otherwise changes only the settings passed. Writes the VHDX root marker if the folder exists.

              --vhd-root <path>                 Absolute folder for VHDX files (on a CSV). Pass "" to clear.
              --port <n>                        Hyper-V socket (vsock) port. The matching service ID must be registered.
              --root-poll-interval <seconds>    How often the VHDX root is checked.
              --cluster-config-poll <seconds>   How often <VhdRoot>\_config\cluster.json is checked for changes.
              --hyperv-timeout <seconds>        The longest one Hyper-V (WMI) call may take, 5-300 (default 30).
              --log-directory <path>            Folder for rolling log files.
              --log-level <level>               The host's base level: Verbose, Debug, Information, Warning, Error or Fatal. 'logs level' sets a cluster-wide one, applied live.
              --create-vhd-root                 Create the VHDX root folder if missing (its parent folder must exist).
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void RootErrors(CliMode colour)
    {
        WriteSettings(null);
        var capture = new CliCapture(colour);
        Assert.Null(CommandLine.RequireRoot(SettingsPath, capture.Error));
        Golden.Equal(capture.Result(1, _temp.Path), 1, "", """
            No VHDX root is configured in '<temp>/local/agent.json'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.
            """);

        WriteSettings(Root);
        capture = new CliCapture(colour);
        Assert.Null(CommandLine.RequireRoot(SettingsPath, capture.Error));
        Golden.Equal(capture.Result(1, _temp.Path), 1, "", """
            The VHDX root '<temp>/root' is unavailable: '<temp>/root/.hypervolume' does not exist (offline or not configured).
            """);

        capture = new CliCapture(colour);
        Assert.Null(CommandLine.ResolvePool("_default", AuthCommand.PoolFlag, capture.Error));
        Assert.Null(CommandLine.ResolvePool("con", AuthCommand.PoolFlag, capture.Error));
        Golden.Equal(capture.Result(1, _temp.Path), 1, "", """
            Refused: '_default' would address the ordinary pool 'default', not the default pool.
            The default pool (_default) is selected by omitting --pool. Pool names can't start with '_' or be 'default'.
            'con' is not a valid pool name: 'con' is a reserved Windows device name.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void HelpSummary(CliMode colour)
    {
        var capture = new CliCapture(colour);
        AgentCommandLine.WriteHelp(capture.Output);
        Golden.Equal(capture.Result(0, _temp.Path), 0, """
            HyperVolume Agent <version>

            This program runs as the Windows service 'HyperVolumeAgent' (HyperVolume Agent), installed by the MSI.
            The service starts automatically; you don't need to run it yourself.
            Check it with: Get-Service HyperVolumeAgent

            The commands below manage the agent and its storage; they work alongside the running service.
            Most need an elevated (administrator) prompt; those marked (no elevation needed) don't.

            Usage: HyperVolume.Agent.exe <command> [options]

            Setup
              configure          Create or change this host's agent.json (VHDX root, port, polling, logging).
              config validate    Check an agent.json or cluster.json file with the agent's own rules. (no elevation needed)
              storage show       Show the VHDX root's storage ID. (no elevation needed)
              storage regenerate-id
                                 Give a copied VHDX root a new storage ID (needs --confirm).
              defender show | add | remove
                                 Show, add or remove the Microsoft Defender Antivirus exclusion for the VHDX root.

            Pools
              pool list          List pools with their limits, usage, VM patterns and key state.
              pool add | remove | set | add-pattern | remove-pattern | default | allow-implicit
                                 Change the pools in the shared cluster.json.
              pool resolve       Show which pool a VM would be assigned to.

            Keys
              auth init          Create a pool's key if it is missing.
              auth show-key      Print a pool's key and how to put it in the hypervolume-auth Secret.
              auth rotate-key    Replace a pool's key (needs --confirm), keeping the old one for a grace period.
              auth list          List every pool's key state and key file permissions.

            Volumes
              volume list        List the volumes in a pool (or every pool) with their sizes, leases and this host's VMs (read-only).
              volume show        Show a volume's size, lease, attachments and how to free it (read-only).
              volume release-lease
                                 Release a volume's lease by hand when its VM or host is gone (needs --confirm).

            Troubleshooting
              logs               Page through every log in the agent's log folder, merged by time. (no elevation needed)
              logs tail          Follow every log live. (no elevation needed)
              logs list          Show the log folder and its files. (no elevation needed)
              logs level         Show or set the service log level, cluster-wide or per host, applied live.
              support snapshot   Collect this host's environment, settings (secrets masked) and logs for a support request.
              support list | pack | clean
                                 List the snapshots, pack every host's newest into one zip to send, or delete old ones.

              run                Run the agent in this console instead of as the service (for debugging).
                                 Stop the service first ('Stop-Service HyperVolumeAgent'): only one agent can run on a host.

              help               Show this summary. (no elevation needed)

            Options
              --no-colour, --no-color
                                 Plain output, no colour (as when NO_COLOR is set). Before the command.

            For a command's options: HyperVolume.Agent.exe <command> --help
            """, "", (Hosting.AgentInfo.Version, "<version>"));
    }


    // ---- Coloured output (asserted on spans) ----

    [Fact]
    public void Coloured_StorageAndConfig()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        var unassigned = Storage(CliMode.Colour, "show");
        var regenerated = Storage(CliMode.Colour, "regenerate-id", "--confirm");
        var valid = Validate(CliMode.Colour, ClusterSettingsLoader.DefaultDocument());
        var invalid = Validate(CliMode.Colour, """{ "schemaVersion": 1, "Leases": { "TtlSeconds": 5 } }""");

        Assert.Contains(Golden.Styled(CliStyle.Setting, "(not assigned yet; the agent assigns one when it next checks the root)"), unassigned.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Setting, "(none)"), regenerated.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Warning, "WARNING:"), regenerated.Output, StringComparison.Ordinal);
        Assert.StartsWith(Golden.Styled(CliStyle.Success, "Valid cluster settings:"), valid.Output, StringComparison.Ordinal);
        Assert.StartsWith(CliWriter.Start(CliStyle.ErrorText) + "Invalid cluster settings: ", invalid.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Coloured_HelpSummary()
    {
        var capture = new CliCapture(CliMode.Colour);
        AgentCommandLine.WriteHelp(capture.Output);
        var help = capture.Result(0, _temp.Path).Output;

        Assert.Contains(Golden.Styled(CliStyle.Heading, "Setup"), help, StringComparison.Ordinal);
        Assert.Contains("  " + Golden.Styled(CliStyle.Command, "configure") + "          Create or change", help, StringComparison.Ordinal);
        Assert.Contains("  " + Golden.Styled(CliStyle.Command, "--no-colour, --no-color") + Environment.NewLine, help, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Command, "Get-Service HyperVolumeAgent"), help, StringComparison.Ordinal);
    }
}
