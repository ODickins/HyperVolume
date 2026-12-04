using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Cli;

/// <summary>
/// Rules the admin commands share: the help forms, and (<c>auth</c>, <c>volume</c>) the VHDX root from agent.json and
/// <c>--pool</c>.
/// </summary>
public static class CommandLine
{
    /// <summary>The arguments that ask for usage, at the top level and as a command's first argument (any case).</summary>
    public static IReadOnlyList<string> HelpForms { get; } = ["help", "--help", "-h", "/?"];

    /// <summary>True when <paramref name="argument"/> is one of <see cref="HelpForms"/>.</summary>
    public static bool IsHelp(string? argument) =>
        argument is not null && HelpForms.Any(form => string.Equals(form, argument, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A command with verbs asks for its usage: a help form as its first argument (<c>pool --help</c>, <c>pool help</c>),
    /// or <c>--help</c>, <c>-h</c> or <c>/?</c> straight after the verb (<c>pool add --help</c>). Only that position, and
    /// not the bare word <c>help</c> there, which can be a value (a pool named <c>help</c>); anywhere later it stays a
    /// literal value (<c>pool set --description --help</c>).
    /// </summary>
    public static bool AsksForHelp(IReadOnlyList<string> args) =>
        args.Count > 0 && (IsHelp(args[0]) || (args.Count > 1 && !string.Equals(args[1], "help", StringComparison.OrdinalIgnoreCase) && IsHelp(args[1])));

    /// <summary>
    /// Runs a command; an unexpected exception is written in full (<c>ex.ToString()</c>, red) to
    /// <paramref name="error"/>, which <c>Program.cs</c> makes the escaping stderr <see cref="CliWriter"/>, so not even
    /// an exception message can drive the console. Exit 1 then.
    /// </summary>
    public static async Task<int> RunGuardedAsync(Func<Task<int>> command, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(error);
        try
        {
            return await command().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error.ErrorLine(ex.ToString());
            return ExitUnexpected;
        }
    }

    /// <summary>The exit code after an unexpected exception (as the commands' own failures).</summary>
    public const int ExitUnexpected = 1;

    /// <summary>What <c>_default</c> (and <c>default</c>) normalise to: refused, see <see cref="ResolvePool"/>.</summary>
    private const string DefaultPoolAlias = "default";

    /// <summary>
    /// The VHDX root from the local agent.json, if it is configured and available (marker present and readable).
    /// Otherwise writes why to <paramref name="error"/> and returns null.
    /// </summary>
    public static string? RequireRoot(string settingsPath, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);
        string root;
        switch (SettingsLoader.Load(settingsPath).Value)
        {
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured }:
                root = configured;
                break;
            case SettingsLoaded loaded:
                error.ErrorLine($"No VHDX root is configured in '{loaded.Path}'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.");
                return null;
            case SettingsInvalid invalid:
                error.ErrorLine($"Settings file '{invalid.Path}' is invalid: {string.Join(" ", invalid.Errors)}");
                return null;
            default:
                return null;
        }

        switch (StorageIds.Read(root).Value)
        {
            case StorageIdReady or StorageIdMissing:
                return root;
            case MarkerUnreadable unreadable:
                error.ErrorLine($"The VHDX root '{root}' is unavailable: its marker is unreadable ({unreadable.Reason}).");
                return null;
            default:
                error.ErrorLine($"The VHDX root '{root}' is unavailable: '{VhdRootMarker.PathFor(root)}' does not exist (offline or not configured).");
                return null;
        }
    }

    /// <summary>
    /// The pool folder a <paramref name="flag"/> value names: omitted = the default pool (<c>_default</c>), else
    /// <see cref="PoolNames.Normalise"/>. A value starting with <c>_</c> or normalising to <c>default</c> is refused: it
    /// would address the ordinary pool <c>default</c>, not the default pool. Null (reason written to
    /// <paramref name="error"/>) = a usage error.
    /// </summary>
    public static string? ResolvePool(string? value, string flag, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(error);
        switch (value is null ? new ValidPoolName(PoolNames.DefaultFolder) : PoolNames.Normalise(value).Value)
        {
            case ValidPoolName valid when value is not null && (value.Trim().StartsWith('_') || valid.Name == DefaultPoolAlias):
                // '_default' is the default pool's folder, but as a pool name it normalises to the ordinary pool 'default':
                // never let either spelling silently address a different pool than the admin meant.
                error.ErrorLine("Refused:", $"'{value}' would address the ordinary pool '{valid.Name}', not the default pool.");
                error.InfoLine($"The default pool ({PoolNames.DefaultFolder}) is selected by omitting {flag}. Pool names can't start with '_' or be 'default'.");
                return null;
            case ValidPoolName valid:
                return valid.Name;
            case InvalidPoolName invalid:
                error.ErrorLine($"'{value}' is not a valid pool name: {invalid.Reason}.");
                return null;
            default:
                return null;
        }
    }
}
