using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Storage;

/// <summary>
/// <c>HyperVolume.Agent.exe storage show</c> and <c>storage regenerate-id --confirm</c>: the VHDX root's storage ID, which
/// lives in the <c>.hypervolume</c> marker beside the data. Uses the VHDX root from the local agent.json.
/// Exit 0 ok, 1 failure, 2 usage (including regenerate-id without <c>--confirm</c>).
/// </summary>
public static class StorageCommand
{
    public const string Name = "storage";
    public const string Show = "show";
    public const string RegenerateId = "regenerate-id";
    public const string ConfirmFlag = "--confirm";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <param name="args">Arguments after <c>storage</c>.</param>
    /// <param name="log">Audit log (the agent's log file); regenerate-id is logged at Warning.</param>
    /// <param name="isElevated">True when running as an Administrator; regenerate-id is refused otherwise (exit 1). Null: not checked (tests).</param>
    public static int Run(
        IReadOnlyList<string> args,
        string settingsPath,
        string hostName,
        TimeProvider timeProvider,
        ILogger log,
        TextWriter output,
        TextWriter error,
        Func<bool>? isElevated = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (CommandLine.AsksForHelp(args))
        {
            WriteUsage(output);
            return ExitSuccess;
        }

        var verb = args.Count > 0 ? args[0] : null;
        var rest = args.Skip(1).ToList();
        var isShow = string.Equals(verb, Show, StringComparison.OrdinalIgnoreCase);
        var isRegenerate = string.Equals(verb, RegenerateId, StringComparison.OrdinalIgnoreCase);
        if (isShow ? rest.Count != 0 : !isRegenerate || rest.Any(a => !string.Equals(a, ConfirmFlag, StringComparison.OrdinalIgnoreCase)))
        {
            WriteUsage(error);
            return ExitUsage;
        }

        if (isRegenerate && rest.Count == 0)
        {
            error.ErrorLine("Refused:", $"regenerate-id needs {ConfirmFlag}.");
            error.InfoLine("A new storage ID changes the topology of every volume on this root: existing PersistentVolumes bound to the old ID won't schedule.");
            error.InfoLine("Only do this on an intentional copy of a VHDX root, so the two roots stop sharing an ID.");
            return ExitUsage;
        }

        // show is read-only and needs no elevation; regenerate-id rewrites the storage marker.
        if (isRegenerate && isElevated is not null && !isElevated())
        {
            error.ErrorLine("storage regenerate-id must run elevated (as an Administrator).");
            return ExitFailure;
        }

        string root;
        switch (SettingsLoader.Load(settingsPath).Value)
        {
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured }:
                root = configured;
                break;
            case SettingsLoaded loaded:
                error.ErrorLine($"No VHDX root is configured in '{loaded.Path}'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.");
                return ExitFailure;
            case SettingsInvalid invalid:
                error.ErrorLine($"Settings file '{invalid.Path}' is invalid: {string.Join(" ", invalid.Errors)}");
                return ExitFailure;
            default:
                return ExitFailure;
        }

        return isShow ? RunShow(root, output, error) : RunRegenerate(root, hostName, timeProvider, log, output, error);
    }

    private static int RunShow(string root, TextWriter output, TextWriter error)
    {
        switch (StorageIds.Read(root).Value)
        {
            case StorageIdReady { Marker: var marker }:
                output.KeyValue("VHDX root:", root, CliStyle.Path, LabelPad);
                output.KeyValue("Storage ID:", marker.StorageId.ToString(), pad: LabelPad);
                output.KeyValue("Created:", marker.CreatedUtc is { } created ? created.ToUniversalTime().ToString("u") : "(unknown)", pad: LabelPad);
                output.Line(CliSpan.Label("Created by:"), CliSpan.Plain(" "), CliSpan.Untrusted(marker.CreatedByHost ?? "(unknown)", CliStyle.Value));
                return ExitSuccess;
            case StorageIdMissing:
                output.KeyValue("VHDX root:", root, CliStyle.Path, LabelPad);
                output.KeyValue("Storage ID:", "(not assigned yet; the agent assigns one when it next checks the root)", CliStyle.Setting, LabelPad);
                return ExitSuccess;
            case MarkerMissing:
                error.ErrorLine($"'{VhdRootMarker.PathFor(root)}' does not exist (VHDX root offline or not configured).");
                return ExitFailure;
            case MarkerUnreadable unreadable:
                error.ErrorLine($"'{VhdRootMarker.PathFor(root)}' is unreadable: {unreadable.Reason}");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    private static int RunRegenerate(string root, string hostName, TimeProvider timeProvider, ILogger log, TextWriter output, TextWriter error)
    {
        var before = StorageIds.Read(root).Value is StorageIdReady ready ? ready.Marker.StorageId : (Guid?)null;
        switch (StorageIds.Regenerate(root, hostName, timeProvider.GetUtcNow()).Value)
        {
            case StorageIdReady { Marker: var marker }:
                log.Warning(
                    "Storage ID of VHDX root {VhdRoot} regenerated by 'storage regenerate-id' on {Host}: {OldStorageId:l} -> {NewStorageId:l}. PersistentVolumes bound to the old ID won't schedule.",
                    root, hostName, before?.ToString() ?? "(none)", marker.StorageId.ToString());
                output.Line(
                    CliSpan.Success($"Storage ID of {root} is now "), CliSpan.Value(marker.StorageId.ToString()), CliSpan.Success(" (was "),
                    before is { } old ? CliSpan.Value(old.ToString()) : CliSpan.Setting("(none)"), CliSpan.Success(")."));
                output.WarningLine("existing PersistentVolumes bound to the old storage ID won't schedule.");
                output.InfoLine("Running agents pick up the new ID on their next root check.");
                return ExitSuccess;
            case MarkerMissing:
                error.ErrorLine($"'{VhdRootMarker.PathFor(root)}' does not exist (VHDX root offline or not configured). Nothing changed.");
                return ExitFailure;
            case MarkerUnreadable unreadable:
                error.ErrorLine($"'{VhdRootMarker.PathFor(root)}' is unreadable ({unreadable.Reason}). Nothing changed; fix or replace the marker by hand.");
                return ExitFailure;
            case MarkerBusy busy:
                error.ErrorLine($"The marker is in use: {busy.Reason} Nothing changed; try again.");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    /// <summary>Where the values of <c>storage show</c>'s lines start.</summary>
    private const int LabelPad = 12;

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine("  HyperVolume.Agent.exe storage show                     Print the VHDX root's storage ID, created time and host.");
        writer.UsageLine($"  HyperVolume.Agent.exe storage regenerate-id {ConfirmFlag}  Give the root a new storage ID (only for an intentional copy).");
    }
}
