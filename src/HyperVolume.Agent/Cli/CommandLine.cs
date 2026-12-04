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
                error.WriteLine($"No VHDX root is configured in '{loaded.Path}'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.");
                return null;
            case SettingsInvalid invalid:
                error.WriteLine($"Settings file '{invalid.Path}' is invalid: {string.Join(" ", invalid.Errors)}");
                return null;
            default:
                return null;
        }

        switch (StorageIds.Read(root).Value)
        {
            case StorageIdReady or StorageIdMissing:
                return root;
            case MarkerUnreadable unreadable:
                error.WriteLine($"The VHDX root '{root}' is unavailable: its marker is unreadable ({unreadable.Reason}).");
                return null;
            default:
                error.WriteLine($"The VHDX root '{root}' is unavailable: '{VhdRootMarker.PathFor(root)}' does not exist (offline or not configured).");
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
                error.WriteLine($"Refused: '{value}' would address the ordinary pool '{valid.Name}', not the default pool.");
                error.WriteLine($"The default pool ({PoolNames.DefaultFolder}) is selected by omitting {flag}. Pool names can't start with '_' or be 'default'.");
                return null;
            case ValidPoolName valid:
                return valid.Name;
            case InvalidPoolName invalid:
                error.WriteLine($"'{value}' is not a valid pool name: {invalid.Reason}.");
                return null;
            default:
                return null;
        }
    }
}
