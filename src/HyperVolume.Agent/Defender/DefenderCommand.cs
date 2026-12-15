using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Defender;

/// <summary>What <c>defender</c> runs against: Defender itself, the audit log, the console, who and where.</summary>
/// <param name="SettingsPath">agent.json; the VHDX root comes from it and <c>defender.json</c> sits beside it.</param>
/// <param name="IsElevated">True when running as an Administrator; every verb is refused otherwise (exit 1). Null: not checked (tests).</param>
/// <param name="Log">The commands' audit log; <c>add</c> and <c>remove</c> changes are written to it.</param>
public sealed record DefenderCommandContext(
    string SettingsPath,
    string HostName,
    Func<bool>? IsElevated,
    IDefenderClient Defender,
    ILogger Log,
    TextWriter Output,
    TextWriter Error,
    string User);

/// <summary>
/// <c>HyperVolume.Agent.exe defender [show] | add | remove</c>: a Microsoft Defender Antivirus exclusion for the VHDX root
/// (agent.json's <c>Agent:VhdRoot</c>), so real-time and scheduled scans skip the VHDX files, leases, keys and settings on
/// it (Hyper-V's automatic exclusions cover <c>.vhdx</c> in real-time scanning only, and none of HyperVolume's other files).
/// The MSI runs <c>add</c> at install and <c>remove</c> at uninstall, ignoring the exit code; the agent service never
/// changes antivirus settings. With Defender absent or not the active antivirus (passive, EDR block mode, service
/// stopped) every verb says so and exits 0, changing nothing. <c>remove</c> removes only exclusions HyperVolume recorded
/// as added in <c>defender.json</c>. Exit 0 ok (also: nothing to do), 1 failure or refusal, 2 usage.
/// </summary>
public static class DefenderCommand
{
    public const string Name = "defender";
    public const string Show = "show";
    public const string Add = "add";
    public const string Remove = "remove";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <summary>Where the values of <c>show</c>'s lines start.</summary>
    private const int LabelPad = 23;

    private const string Product = "Microsoft Defender Antivirus";

    public static async Task<int> RunAsync(IReadOnlyList<string> args, DefenderCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var (output, error) = (context.Output, context.Error);
        if (CommandLine.AsksForHelp(args))
        {
            WriteUsage(output);
            return ExitSuccess;
        }

        var verb = args.Count == 0 ? Show : args[0];
        var known = new[] { Show, Add, Remove }.FirstOrDefault(v => string.Equals(v, verb, StringComparison.OrdinalIgnoreCase));
        if (known is null || args.Count > 1)
        {
            error.ErrorLine(known is null ? $"Unknown defender verb '{verb}'." : $"'defender {known}' takes no options (got '{string.Join(' ', args.Skip(1))}').");
            WriteUsage(error);
            return ExitUsage;
        }

        // Defender's exclusion list can only be read (and changed) by an administrator.
        if (context.IsElevated is { } isElevated && !isElevated())
        {
            error.ErrorLine($"defender {known} must run elevated (as an Administrator): only administrators can read or change Defender's exclusions.");
            return ExitFailure;
        }

        var recordPath = DefenderRecord.PathFor(context.SettingsPath);
        if (known == Remove)
        {
            // From the record alone: the root may have changed since the exclusion was added, and uninstall must still clean up.
            return await RemoveAsync(context, recordPath, cancellationToken).ConfigureAwait(false);
        }

        // The configured path only: the root needn't be online to be named in an exclusion.
        if (ConfiguredRoot(context.SettingsPath, error) is not { } root)
        {
            return ExitFailure;
        }

        return known == Show
            ? await ShowAsync(context, root, recordPath, cancellationToken).ConfigureAwait(false)
            : await AddAsync(context, root, recordPath, cancellationToken).ConfigureAwait(false);
    }

    private static string? ConfiguredRoot(string settingsPath, TextWriter error)
    {
        switch (SettingsLoader.Load(settingsPath).Value)
        {
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured } when DefenderPaths.Normalise(configured) is { } root:
                return root;
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured }:
                error.ErrorLine($"The VHDX root '{configured}' in agent.json isn't a folder path Defender can exclude.");
                return null;
            case SettingsLoaded loaded:
                error.ErrorLine($"No VHDX root is configured in '{loaded.Path}'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.");
                return null;
            case SettingsInvalid invalid:
                error.ErrorLine($"Settings file '{invalid.Path}' is invalid: {string.Join(" ", invalid.Errors)}");
                return null;
            default:
                return null;
        }
    }

    private static async Task<int> ShowAsync(DefenderCommandContext context, string root, string recordPath, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        switch (DefenderModes.Classify(await context.Defender.GetStatusAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case DefenderNotInstalled:
                WriteNotInstalled(output, root);
                return ExitSuccess;
            case DefenderInactive inactive:
                WriteInactive(output, inactive, root);
                return ExitSuccess;
            case DefenderCallFailed failed:
                error.ErrorLine($"Couldn't read {Product}'s status: {failed.Reason}");
                return ExitFailure;
            case DefenderActive active:
                var preferences = await context.Defender.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
                if (preferences.Value is not DefenderPreferences current)
                {
                    error.ErrorLine($"Couldn't read {Product}'s exclusions: {Reason(preferences)}");
                    return ExitFailure;
                }

                var record = DefenderRecord.Read(recordPath);
                var coverage = DefenderPaths.Coverage(root, current.ExclusionPaths);
                output.Line(CliSpan.Label($"{Product}:"), CliSpan.Plain(" "), CliSpan.Success($"active ({active.Status.RunningMode?.Trim() ?? DefenderModes.Normal})"));
                output.KeyValue("Real-time protection:", OnOff(active.Status.RealTimeProtectionEnabled), CliStyle.Setting, LabelPad);
                output.KeyValue("Automatic exclusions:", current.DisableAutoExclusions switch { true => "off", false => "on", null => "unknown" }, CliStyle.Setting, LabelPad);
                output.KeyValue("VHDX root:", root, CliStyle.Path, LabelPad);
                switch (coverage.Value)
                {
                    case ExcludedExactly:
                        output.KeyValue("Excluded:", "yes", CliStyle.Success, LabelPad);
                        break;
                    case ExcludedByParent parent:
                        output.Line(CliSpan.Label("Excluded:"), CliSpan.Plain(new string(' ', LabelPad - "Excluded:".Length)), CliSpan.Success("yes, by its parent folder "),
                            CliSpan.Untrusted(parent.Entry, CliStyle.Path));
                        break;
                    default:
                        output.KeyValue("Excluded:", "no", CliStyle.WarningText, LabelPad);
                        break;
                }

                switch (record.Value)
                {
                    case DefenderRecordRead read:
                        var ours = read.AddedExclusionPaths.Where(p => DefenderPaths.Same(p, root)).ToList();
                        output.KeyValue("Added by HyperVolume:", ours.Count > 0 ? "yes" : "no", CliStyle.Value, LabelPad);
                        foreach (var other in read.AddedExclusionPaths.Except(ours))
                        {
                            output.InfoLine($"HyperVolume also added an exclusion for '{other}' (an earlier VHDX root); 'defender remove' removes it.");
                        }

                        break;
                    case DefenderRecordUnreadable unreadable:
                        output.KeyValue("Added by HyperVolume:", "unknown", CliStyle.WarningText, LabelPad);
                        output.WarningLine($"'{recordPath}' is unreadable ({unreadable.Reason}).");
                        break;
                }

                if (coverage.Value is NotExcluded)
                {
                    output.Line(CliSpan.Info("Add it with: "), CliSpan.Command($"HyperVolume.Agent.exe {Name} {Add}"));
                }

                return ExitSuccess;
            default:
                return ExitFailure;
        }
    }

    private static async Task<int> AddAsync(DefenderCommandContext context, string root, string recordPath, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        switch (DefenderModes.Classify(await context.Defender.GetStatusAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case DefenderNotInstalled:
                WriteNotInstalled(output, root);
                output.WriteLine("Nothing changed.");
                return ExitSuccess;
            case DefenderInactive inactive:
                WriteInactive(output, inactive, root);
                output.WriteLine("Nothing changed.");
                return ExitSuccess;
            case DefenderCallFailed failed:
                error.ErrorLine($"Couldn't read {Product}'s status: {failed.Reason}");
                return ExitFailure;
        }

        var record = DefenderRecord.Read(recordPath);
        if (record.Value is not DefenderRecordRead recorded)
        {
            error.ErrorLine($"'{recordPath}' is unreadable ({((DefenderRecordUnreadable)record.Value!).Reason}); nothing changed.");
            error.InfoLine("It lists the exclusions HyperVolume added. Fix it, or delete it if HyperVolume added none, and run the command again.");
            return ExitFailure;
        }

        var before = await context.Defender.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
        if (before.Value is not DefenderPreferences current)
        {
            error.ErrorLine($"Couldn't read {Product}'s exclusions: {Reason(before)}");
            return ExitFailure;
        }

        switch (DefenderPaths.Coverage(root, current.ExclusionPaths).Value)
        {
            case ExcludedExactly:
                output.Line(CliSpan.Plain($"{root} is already excluded from {Product} scanning."), CliSpan.Plain(" Nothing changed."));
                return ExitSuccess;
            case ExcludedByParent parent:
                output.Line(CliSpan.Plain($"{root} is already excluded from {Product} scanning, by its parent folder "), CliSpan.Untrusted(parent.Entry, CliStyle.Path),
                    CliSpan.Plain(". Nothing changed."));
                return ExitSuccess;
        }

        var reason = (await context.Defender.AddExclusionAsync(root, cancellationToken).ConfigureAwait(false)).Value switch
        {
            DefenderCallFailed failed => failed.Reason,
            _ => await ReadBackAsync(context.Defender, root, expectPresent: true, cancellationToken).ConfigureAwait(false),
        };
        if (reason is not null)
        {
            context.Log.Warning("Defender command '{Verb:l}' for {Path} on {Host} (user {User}): failed: {Reason}", Add, root, context.HostName, context.User, reason);
            error.ErrorLine("FAILED:", $"{Product} didn't take the exclusion for {root}: {reason}.");
            error.InfoLine("Defender's settings may be managed by Group Policy, Intune, Configuration Manager or Microsoft Defender for Endpoint");
            error.InfoLine("(local exclusions are ignored when local administrator merge is turned off), or tamper protection may block the change.");
            error.InfoLine($"Add the exclusion through whatever manages Defender on this host: {root}");
            return ExitFailure;
        }

        var paths = recorded.AddedExclusionPaths.Where(p => !DefenderPaths.Same(p, root)).Append(root).ToList();
        if (DefenderRecord.Write(recordPath, paths).Value is DefenderRecordSaveFailed saveFailed)
        {
            context.Log.Warning("Defender command '{Verb:l}' for {Path} on {Host} (user {User}): added, but not recorded in {Record}: {Reason}",
                Add, root, context.HostName, context.User, recordPath, saveFailed.Reason);
            output.SuccessLine($"Added a {Product} exclusion for {root}.");
            error.ErrorLine("FAILED:", $"couldn't record it in '{recordPath}' ({saveFailed.Reason}), so 'defender remove' and uninstall won't remove it.");
            error.InfoLine("Remove it by hand when it's no longer needed: Remove-MpPreference -ExclusionPath '<path>'.");
            return ExitFailure;
        }

        context.Log.Information("Defender command '{Verb:l}' for {Path} on {Host} (user {User}): added", Add, root, context.HostName, context.User);
        output.SuccessLine($"Added a {Product} exclusion for {root}.");
        output.InfoLine("Real-time and scheduled scans now skip the VHDX root (its VHDX files, leases, keys and settings).");
        output.InfoLine($"'HyperVolume.Agent.exe {Name} {Remove}' or uninstalling HyperVolume removes it.");
        return ExitSuccess;
    }

    private static async Task<int> RemoveAsync(DefenderCommandContext context, string recordPath, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        var record = DefenderRecord.Read(recordPath);
        if (record.Value is not DefenderRecordRead recorded)
        {
            error.ErrorLine($"'{recordPath}' is unreadable ({((DefenderRecordUnreadable)record.Value!).Reason}); nothing was removed.");
            error.InfoLine("It lists the exclusions HyperVolume added. Check Defender's exclusions (Get-MpPreference) and remove HyperVolume's by hand.");
            return ExitFailure;
        }

        if (recorded.AddedExclusionPaths.Count == 0)
        {
            output.WriteLine($"HyperVolume hasn't added a {Product} exclusion on this host; nothing to remove.");
            return ExitSuccess;
        }

        var listed = string.Join(", ", recorded.AddedExclusionPaths);
        switch (DefenderModes.Classify(await context.Defender.GetStatusAsync(cancellationToken).ConfigureAwait(false)).Value)
        {
            case DefenderNotInstalled:
                output.WriteLine($"{Product} isn't installed on this host; nothing was removed.");
                output.InfoLine($"HyperVolume's record of the exclusion it added is kept: {listed}");
                return ExitSuccess;
            case DefenderInactive inactive:
                output.WriteLine($"{Product} isn't the active antivirus on this host ({inactive.Mode}); nothing was removed.");
                output.InfoLine($"HyperVolume's record of the exclusion it added is kept: {listed}");
                return ExitSuccess;
            case DefenderCallFailed failed:
                error.ErrorLine($"Couldn't read {Product}'s status: {failed.Reason}");
                return ExitFailure;
        }

        var before = await context.Defender.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
        if (before.Value is not DefenderPreferences current)
        {
            error.ErrorLine($"Couldn't read {Product}'s exclusions: {Reason(before)}");
            return ExitFailure;
        }

        var kept = new List<string>();
        var exit = ExitSuccess;
        foreach (var path in recorded.AddedExclusionPaths)
        {
            // Only the entry HyperVolume added, exactly as Defender lists it; never a parent folder or another entry.
            if (current.ExclusionPaths.FirstOrDefault(entry => DefenderPaths.Same(entry, path)) is not { } entry)
            {
                output.WriteLine($"{path} is no longer one of {Product}'s exclusions; dropped from HyperVolume's record.");
                continue;
            }

            var reason = (await context.Defender.RemoveExclusionAsync(entry, cancellationToken).ConfigureAwait(false)).Value switch
            {
                DefenderCallFailed failed => failed.Reason,
                _ => await ReadBackAsync(context.Defender, path, expectPresent: false, cancellationToken).ConfigureAwait(false),
            };
            if (reason is null)
            {
                context.Log.Information("Defender command '{Verb:l}' for {Path} on {Host} (user {User}): removed", Remove, path, context.HostName, context.User);
                output.SuccessLine($"Removed the {Product} exclusion HyperVolume added for {path}.");
                continue;
            }

            context.Log.Warning("Defender command '{Verb:l}' for {Path} on {Host} (user {User}): failed: {Reason}", Remove, path, context.HostName, context.User, reason);
            error.ErrorLine("FAILED:", $"{Product} didn't remove the exclusion for {path}: {reason}.");
            error.InfoLine("Defender's settings may be managed by policy, or tamper protection may block the change; remove it there.");
            kept.Add(path);
            exit = ExitFailure;
        }

        if (DefenderRecord.Write(recordPath, kept).Value is DefenderRecordSaveFailed saveFailed)
        {
            error.ErrorLine("FAILED:", $"couldn't update '{recordPath}' ({saveFailed.Reason}).");
            return ExitFailure;
        }

        return exit;
    }

    /// <summary>Null when Defender's list now has (or, removing, no longer has) the path; otherwise why not.</summary>
    private static async Task<string?> ReadBackAsync(IDefenderClient defender, string path, bool expectPresent, CancellationToken cancellationToken)
    {
        var after = await defender.GetPreferencesAsync(cancellationToken).ConfigureAwait(false);
        if (after.Value is not DefenderPreferences preferences)
        {
            return $"couldn't read the exclusions back ({Reason(after)})";
        }

        var present = preferences.ExclusionPaths.Any(entry => DefenderPaths.Same(entry, path));
        return present == expectPresent
            ? null
            : expectPresent ? "Defender accepted the change, but the exclusion isn't in its list" : "Defender accepted the change, but the exclusion is still in its list";
    }

    private static string Reason(DefenderPreferencesResult result) => result.Value switch
    {
        DefenderMissing missing => missing.Reason,
        DefenderCallFailed failed => failed.Reason,
        _ => "unknown",
    };

    private static string OnOff(bool? value) => value switch { true => "on", false => "off", null => "unknown" };

    private static void WriteNotInstalled(TextWriter output, string root) =>
        output.WriteLine($"{Product} isn't installed on this host. If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: {root}");

    private static void WriteInactive(TextWriter output, DefenderInactive inactive, string root) =>
        output.WriteLine($"{Product} isn't the active antivirus on this host ({inactive.Mode}). If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: {root}");

    public static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage:");
        writer.UsageLine("  HyperVolume.Agent.exe defender [show]  Show Microsoft Defender Antivirus's state and whether the VHDX root is excluded.");
        writer.UsageLine("  HyperVolume.Agent.exe defender add     Exclude the VHDX root from Defender's real-time and scheduled scans.");
        writer.UsageLine("  HyperVolume.Agent.exe defender remove  Remove the exclusions HyperVolume added (never one an administrator added).");
        writer.WriteLine();
        writer.WriteLine("Needs an elevated prompt. The MSI runs 'add' at install (DEFENDEREXCLUSION=0 opts out) and 'remove' at uninstall.");
        writer.WriteLine("Only Microsoft Defender Antivirus is changed: with another antivirus product, exclude the VHDX root there.");
    }
}
