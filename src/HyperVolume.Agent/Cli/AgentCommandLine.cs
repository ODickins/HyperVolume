using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Defender;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Cli;

/// <summary>Start the agent (<c>run</c>, or no arguments under the Service Control Manager).</summary>
public sealed record RunAgent;

/// <summary>An admin command: <paramref name="Name"/> is its <c>XxxCommand.Name</c>; <paramref name="Rest"/> the arguments after it.</summary>
public sealed record RunCommand(string Name, string[] Rest);

/// <summary>Print the help summary to stdout and exit 0 (no arguments interactively, or a help form).</summary>
public sealed record ShowHelp;

/// <summary>Print <paramref name="Message"/> and the help summary to stderr and exit 2.</summary>
public sealed record UsageError(string Message);

/// <summary>
/// Open the interactive console (<c>shell</c>): a <c>hypervolume&gt;</c> prompt that runs the admin commands.
/// <paramref name="Elevate"/>: reopen it as administrator first (UAC), as the Start menu shortcut asks.
/// </summary>
public sealed record StartShell(bool Elevate);

public union AgentInvocation(RunAgent, RunCommand, ShowHelp, UsageError, StartShell);

/// <summary>
/// The exe's top level: which command the arguments name. Nothing falls through to starting the agent: only
/// <c>run</c> starts it, or no arguments when the Service Control Manager started the process (a registration without
/// arguments). Run interactively with no arguments, the exe prints <see cref="WriteHelp"/>.
/// </summary>
public static class AgentCommandLine
{
    /// <summary>Starts the agent; the MSI registers the service with this argument.</summary>
    public const string RunVerb = "run";

    /// <summary>Opens the interactive console; the Start menu shortcut runs it with <see cref="ElevateFlag"/>.</summary>
    public const string ShellVerb = "shell";

    /// <summary><c>shell</c>'s only option: reopen the console as administrator when it isn't already.</summary>
    public const string ElevateFlag = "--elevate";

    public const int ExitSuccess = 0;
    public const int ExitUsage = 2;

    /// <summary>Column the help summary's descriptions start at.</summary>
    private const int DescriptionColumn = 21;

    private const string NoElevation = " (no elevation needed)";

    /// <summary>Every admin command, by its <c>Name</c> constant.</summary>
    public static IReadOnlyList<string> Commands { get; } =
    [
        ConfigureCommand.Name,
        ConfigValidateCommand.Name,
        StorageCommand.Name,
        DefenderCommand.Name,
        AuthCommand.Name,
        PoolCommand.Name,
        VolumeCommand.Name,
        LogsCommand.Name,
        SupportCommand.Name,
    ];

    /// <param name="args">The process's arguments.</param>
    /// <param name="isWindowsService">True when the Service Control Manager started the process.</param>
    public static AgentInvocation Parse(string[] args, bool isWindowsService)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
        {
            return isWindowsService ? new RunAgent() : new ShowHelp();
        }

        var verb = args[0];
        if (string.Equals(verb, RunVerb, StringComparison.OrdinalIgnoreCase))
        {
            // 'run --help' shows the summary (it describes run), as the summary tells people to try '<command> --help'.
            return args.Length switch
            {
                1 => new RunAgent(),
                2 when CommandLine.IsHelp(args[1]) => new ShowHelp(),
                _ => new UsageError($"'{RunVerb}' takes no options (got '{args[1]}')."),
            };
        }

        if (string.Equals(verb, ShellVerb, StringComparison.OrdinalIgnoreCase))
        {
            return args.Length switch
            {
                1 => new StartShell(Elevate: false),
                2 when string.Equals(args[1], ElevateFlag, StringComparison.OrdinalIgnoreCase) => new StartShell(Elevate: true),
                2 when CommandLine.IsHelp(args[1]) => new RunCommand(ShellVerb, [args[1]]),
                _ => new UsageError($"'{ShellVerb}' takes only {ElevateFlag} (got '{string.Join(' ', args[1..])}')."),
            };
        }

        if (CommandLine.IsHelp(verb))
        {
            return new ShowHelp();
        }

        return Commands.FirstOrDefault(name => string.Equals(name, verb, StringComparison.OrdinalIgnoreCase)) is { } command
            ? new RunCommand(command, args[1..])
            : new UsageError($"Unknown command '{verb}'.");
    }

    /// <summary>
    /// The top-level help summary: that this program runs as the service, and every command in one line each. Each
    /// command's own usage stays with the command (<c>&lt;command&gt; --help</c>).
    /// </summary>
    public static void WriteHelp(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        var service = AgentInfo.ServiceName;
        writer.WriteLine(CliStyle.Heading, $"HyperVolume Agent {AgentInfo.Version}");
        writer.WriteLine();
        writer.WriteLine($"This program runs as the Windows service '{service}' ({AgentInfo.DisplayName}), installed by the MSI.");
        writer.WriteLine("The service starts automatically; you don't need to run it yourself.");
        writer.Line(CliSpan.Plain("Check it with: "), CliSpan.Command($"Get-Service {service}"));
        writer.WriteLine();
        writer.WriteLine("The commands below manage the agent and its storage; they work alongside the running service.");
        writer.WriteLine($"Most need an elevated (administrator) prompt; those marked{NoElevation} don't.");
        writer.WriteLine();
        writer.Line(CliSpan.Heading("Usage:"), CliSpan.Plain(" "), CliSpan.Command("HyperVolume.Agent.exe <command> [options]"));
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Setup");
        Entry(writer, ConfigureCommand.Name, "Create or change this host's agent.json (VHDX root, port, polling, logging).");
        Entry(writer, $"{ConfigValidateCommand.Name} {ConfigValidateCommand.Validate}", $"Check an agent.json or cluster.json file with the agent's own rules.{NoElevation}");
        Entry(writer, $"{StorageCommand.Name} {StorageCommand.Show}", $"Show the VHDX root's storage ID.{NoElevation}");
        Entry(writer, $"{StorageCommand.Name} {StorageCommand.RegenerateId}", $"Give a copied VHDX root a new storage ID (needs {StorageCommand.ConfirmFlag}).");
        Entry(writer, $"{DefenderCommand.Name} {string.Join(" | ", DefenderCommand.Show, DefenderCommand.Add, DefenderCommand.Remove)}", "Show, add or remove the Microsoft Defender Antivirus exclusion for the VHDX root.");
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Pools");
        Entry(writer, $"{PoolCommand.Name} {PoolCommand.List}", "List pools with their limits, usage, VM patterns and key state.");
        Entry(
            writer,
            $"{PoolCommand.Name} {string.Join(" | ", PoolCommand.Add, PoolCommand.Remove, PoolCommand.Set, PoolCommand.AddPattern, PoolCommand.RemovePattern, PoolCommand.Default, PoolCommand.AllowImplicit)}",
            "Change the pools in the shared cluster.json.");
        Entry(writer, $"{PoolCommand.Name} {PoolCommand.Resolve}", "Show which pool a VM would be assigned to.");
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Keys");
        Entry(writer, $"{AuthCommand.Name} {AuthCommand.Init}", "Create a pool's key if it is missing.");
        Entry(writer, $"{AuthCommand.Name} {AuthCommand.ShowKey}", $"Print a pool's key and how to put it in the {RequestAuthoriser.SecretName} Secret.");
        Entry(writer, $"{AuthCommand.Name} {AuthCommand.RotateKey}", $"Replace a pool's key (needs {AuthCommand.ConfirmFlag}), keeping the old one for a grace period.");
        Entry(writer, $"{AuthCommand.Name} {AuthCommand.List}", "List every pool's key state and key file permissions.");
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Volumes");
        Entry(writer, $"{VolumeCommand.Name} {VolumeCommand.ListVerb}", "List the volumes in a pool (or every pool) with their sizes, leases and this host's VMs (read-only).");
        Entry(writer, $"{VolumeCommand.Name} {VolumeCommand.Show}", "Show a volume's size, lease, attachments and how to free it (read-only).");
        Entry(writer, $"{VolumeCommand.Name} {VolumeCommand.ReleaseLease}", $"Release a volume's lease by hand when its VM or host is gone (needs {VolumeCommand.ConfirmFlag}).");
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Troubleshooting");
        Entry(writer, LogsCommand.Name, $"Page through every log in the agent's log folder, merged by time.{NoElevation}");
        Entry(writer, $"{LogsCommand.Name} {LogFilters.Tail}", $"Follow every log live.{NoElevation}");
        Entry(writer, $"{LogsCommand.Name} {LogFilters.List}", $"Show the log folder and its files.{NoElevation}");
        Entry(writer, $"{LogsCommand.Name} {LogLevelCommand.Verb}", "Show or set the service log level, cluster-wide or per host, applied live.");
        Entry(writer, $"{SupportCommand.Name} {SupportCommand.Snapshot}", "Collect this host's environment, settings (secrets masked) and logs for a support request.");
        Entry(writer, $"{SupportCommand.Name} {string.Join(" | ", SupportCommand.List, SupportCommand.Pack, SupportCommand.Clean)}", "List the snapshots, pack every host's newest into one zip to send, or delete old ones.");
        writer.WriteLine();
        Entry(writer, RunVerb, "Run the agent in this console instead of as the service (for debugging).");
        Continue(writer, $"Stop the service first ('Stop-Service {service}'): only one agent can run on a host.");
        writer.WriteLine();
        Entry(writer, CommandLine.HelpForms[0], $"Show this summary.{NoElevation}");
        writer.WriteLine();

        writer.WriteLine(CliStyle.Heading, "Options");
        Entry(writer, $"{GlobalOptions.NoColourFlag}, {GlobalOptions.NoColorFlag}", "Plain output, no colour (as when NO_COLOR is set). Before the command.");
        writer.WriteLine();
        writer.Line(CliSpan.Plain("For a command's options: "), CliSpan.Command("HyperVolume.Agent.exe <command> --help"));
    }

    /// <summary>
    /// A command (styled as one) and its description (plain: dim is hard to read on the classic blue PowerShell console);
    /// a command too long for the column gets the description on the next line.
    /// </summary>
    private static void Entry(TextWriter writer, string command, string description)
    {
        var label = "  " + command;
        if (label.Length < DescriptionColumn - 1)
        {
            writer.Line(CliSpan.Plain("  "), CliSpan.Command(command), CliSpan.Plain(new string(' ', DescriptionColumn - label.Length) + description));
            return;
        }

        writer.Line(CliSpan.Plain("  "), CliSpan.Command(command));
        Continue(writer, description);
    }

    private static void Continue(TextWriter writer, string text) => writer.WriteLine(new string(' ', DescriptionColumn) + text);
}
