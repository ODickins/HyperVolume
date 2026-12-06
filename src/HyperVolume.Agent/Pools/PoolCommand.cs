using System.Globalization;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Logging.Abstractions;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Pools;

/// <summary>Everything <see cref="PoolCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="IsElevated">True when running as an Administrator (elevated).</param>
/// <param name="HyperV">This host's VMs and disk sizes (read-only calls only: usage, and a VM's Notes for <c>resolve</c>).</param>
/// <param name="Acl">Checks key files' and <c>_keys</c>' ACLs for <c>list</c>.</param>
/// <param name="Log">Audit log (the agent's log file).</param>
/// <param name="UserName">Who runs the command (for the audit log); defaults to the current process's user.</param>
public sealed record PoolCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider TimeProvider,
    Func<bool> IsElevated,
    IHyperVHost HyperV,
    IPoolKeyAclVerifier Acl,
    ILogger Log,
    TextWriter Output,
    TextWriter Error,
    string? UserName = null)
{
    public string User => UserName ?? $@"{Environment.UserDomainName}\{Environment.UserName}";

    /// <summary>How long to wait for <c>_config\cluster.json.lock</c> (tests shorten it).</summary>
    public TimeSpan ConfigLockTimeout { get; init; } = ClusterConfigEditor.LockTimeout;

    /// <summary>How long to wait for a pool's <c>_quota.lock</c> (tests shorten it).</summary>
    public TimeSpan QuotaLockTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Writes cluster.json (tests replace it to make a save fail).</summary>
    internal Func<string, JsonObject, CancellationToken, Task<ClusterConfigSaveResult>> SaveConfig { get; init; } = ClusterConfigEditor.SaveAsync;
}

/// <summary>
/// <c>HyperVolume.Agent.exe pool list|add|remove|add-pattern|remove-pattern|set|resolve|default|allow-implicit</c>:
/// manages the <c>Pools</c> section of the shared <c>&lt;VhdRoot&gt;\_config\cluster.json</c> instead of hand-editing it.
/// Every change goes through <see cref="ClusterConfigEditor"/>: one editor at a time cluster-wide
/// (<c>_config\cluster.json.lock</c>), a file with comments refused, the result validated with the agent's own rules
/// before anything is written, and an atomic replace. A change that tightens a pool's quota, per-volume cap or volume
/// count is checked against the pool's current contents under the pool's <c>_quota.lock</c> (held until the file is
/// written, so no create or resize can slip in between), and refused if the pool already exceeds it unless
/// <c>--force</c>. Agents use a pool's new limits for the very next create or resize (they re-read cluster.json under
/// that lock); everything else applies within <c>Agent:ClusterConfigPollSeconds</c>.
/// The pool name is positional; the default pool is named by omitting it (<c>pool set</c>) or by <c>pool default</c>,
/// never <c>_default</c> (as for <c>auth --pool</c>). Needs elevation and an available VHDX root. Exit 0 ok, 1 failure
/// or refusal, 2 usage.
/// </summary>
public static class PoolCommand
{
    public const string Name = "pool";
    public const string List = "list";
    public const string Add = "add";
    public const string Remove = "remove";
    public const string AddPattern = "add-pattern";
    public const string RemovePattern = "remove-pattern";
    public const string Set = "set";
    public const string Resolve = "resolve";
    public const string Default = "default";
    public const string AllowImplicit = "allow-implicit";

    public const string QuotaFlag = "--quota";
    public const string MaxVolumeFlag = "--max-volume";
    public const string MaxVolumesFlag = "--max-volumes";
    public const string PatternFlag = "--pattern";
    public const string PositionFlag = "--position";
    public const string DescriptionFlag = "--description";
    public const string ClearDescriptionFlag = "--clear-description";
    public const string SuspendFlag = "--suspend";
    public const string ResumeFlag = "--resume";
    public const string ForceFlag = "--force";
    public const string DeleteKeyFlag = "--delete-key";
    public const string VmFlag = "--vm";
    public const string NotesFlag = "--notes";
    public const string EnableFlag = "--enable";
    public const string DisableFlag = "--disable";

    /// <summary>
    /// A value for <c>--quota</c>, <c>--max-volume</c> or <c>--max-volumes</c> that clears it. Not for
    /// <c>--description</c>, whose value is always literal (<c>--clear-description</c>, or an empty value, clears it).
    /// </summary>
    public const string None = "none";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    private const string PoolNameLabel = "the pool name";

    /// <summary>A setting given on the command line (<see cref="Value"/> may be null: cleared).</summary>
    private sealed record Change<T>(T Value);

    private sealed record LimitChanges(
        Change<long?>? Quota = null,
        Change<long?>? MaxVolume = null,
        Change<int?>? MaxVolumes = null,
        bool? Suspended = null,
        Change<string?>? Description = null)
    {
        public bool Any => Quota is not null || MaxVolume is not null || MaxVolumes is not null || Suspended is not null || Description is not null;
    }

    private sealed record Options(
        string Verb,
        string? Pool = null,
        string? Pattern = null,
        int? Position = null,
        LimitChanges? Limits = null,
        IReadOnlyList<string>? Patterns = null,
        bool Force = false,
        bool DeleteKey = false,
        string? Vm = null,
        string? Notes = null,
        bool? Enable = null);

    /// <summary>
    /// What an edit did to the document: <see cref="Summary"/> styled for the console, its text (<see cref="CliSpan.TextOf"/>)
    /// for the audit log, so the two can't drift and the audit file never holds SGR codes. <see cref="AfterSave"/> runs
    /// only once the new file is written (still under the locks): work that must not happen if the save fails, such as
    /// deleting a removed pool's key. It returns the exit code.
    /// </summary>
    private sealed record Edited(IReadOnlyList<CliSpan> Summary, Func<int>? AfterSave = null);

    /// <summary>Nothing to write; <see cref="After"/> (if any) still runs, under the locks, and gives the exit code.</summary>
    private sealed record Unchanged(IReadOnlyList<CliSpan> Message, Func<int>? After = null);

    private sealed record Refused(int ExitCode);

    private union EditOutcome(Edited, Unchanged, Refused);

    /// <param name="args">Arguments after <c>pool</c>.</param>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, PoolCommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(context);
        var error = context.Error;
        if (CommandLine.AsksForHelp(args))
        {
            WriteUsage(context.Output);
            return ExitSuccess;
        }

        var (options, problem) = Parse(args);
        if (options is null)
        {
            if (problem is not null)
            {
                error.ErrorLine(problem);
            }

            WriteUsage(error);
            return ExitUsage;
        }

        string? pool = null;
        if (options.Pool is not null)
        {
            pool = CommandLine.ResolvePool(options.Pool, PoolNameLabel, error);
            if (pool is null)
            {
                return ExitUsage;
            }
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("The pool commands must run elevated (as an Administrator).");
            return ExitFailure;
        }

        if (CommandLine.RequireRoot(context.SettingsPath, error) is not { } root)
        {
            return ExitFailure;
        }

        return options.Verb switch
        {
            List => await RunListAsync(root, context, cancellationToken).ConfigureAwait(false),
            Resolve => await RunResolveAsync(root, options.Vm!, options.Notes, context, cancellationToken).ConfigureAwait(false),
            Add => await EditAsync(root, options, context, (doc, holds) => AddPoolAsync(root, doc, pool!, options, context, holds, cancellationToken), cancellationToken).ConfigureAwait(false),
            Remove => await EditAsync(root, options, context, (doc, holds) => RemovePoolAsync(root, doc, pool!, options.DeleteKey, context, holds, cancellationToken), cancellationToken).ConfigureAwait(false),
            AddPattern => await EditAsync(root, options, context, (doc, _) => Task.FromResult(AddPatternTo(doc, pool!, options.Pattern!, options.Position, context)), cancellationToken).ConfigureAwait(false),
            RemovePattern => await EditAsync(root, options, context, (doc, _) => Task.FromResult(RemovePatternFrom(doc, pool!, options.Pattern!, context)), cancellationToken).ConfigureAwait(false),
            Set => await EditAsync(root, options, context, (doc, holds) => SetLimitsAsync(root, doc, pool ?? PoolNames.DefaultFolder, options.Limits!, options.Force, context, holds, cancellationToken), cancellationToken).ConfigureAwait(false),
            Default => await EditAsync(root, options, context, (doc, _) => Task.FromResult(SetDefaultEnabled(doc, options.Enable!.Value, context)), cancellationToken).ConfigureAwait(false),
            _ => await EditAsync(root, options, context, (doc, _) => Task.FromResult(SetAllowImplicit(doc, options.Enable!.Value, context)), cancellationToken).ConfigureAwait(false),
        };
    }

    // ---- Editing ----

    /// <summary>
    /// Lock, load, edit, validate, write, then release every hold the edit took (a pool's <c>_quota.lock</c>), so the
    /// agents' next create or resize in that pool reads the new file.
    /// </summary>
    private static async Task<int> EditAsync(string root, Options options, PoolCommandContext context, Func<ClusterConfigEditable, List<IDisposable>, Task<EditOutcome>> edit, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        IDisposable configLock;
        switch ((await ClusterConfigEditor.AcquireLockAsync(root, context.ConfigLockTimeout, cancellationToken).ConfigureAwait(false)).Value)
        {
            case ClusterConfigLockHeld held:
                configLock = held.Handle;
                break;
            case ClusterConfigLockBusy busy:
                error.ErrorLine($"cluster.json is busy: {busy.Reason}");
                return ExitFailure;
            case ClusterConfigLockFailed failed:
                error.ErrorLine("Failed:", $"the cluster.json edit lock can't be taken: {failed.Reason}");
                return ExitFailure;
            default:
                return ExitFailure;
        }

        using var lockHandle = configLock;
        ClusterConfigEditable document;
        switch (ClusterConfigEditor.Load(root).Value)
        {
            case ClusterConfigEditable editable:
                document = editable;
                break;
            case ClusterConfigNotEditable notEditable:
                error.ErrorLine("Refused:", notEditable.Reason);
                return ExitFailure;
            default:
                return ExitFailure;
        }

        var holds = new List<IDisposable>();
        try
        {
            switch ((await edit(document, holds).ConfigureAwait(false)).Value)
            {
                case Unchanged unchanged:
                    output.Line([.. unchanged.Message]);
                    return unchanged.After?.Invoke() ?? ExitSuccess;
                case Refused refused:
                    return refused.ExitCode;
                case Edited edited:
                    switch ((await context.SaveConfig(document.Path, document.Root, cancellationToken).ConfigureAwait(false)).Value)
                    {
                        case ClusterConfigSaved:
                            context.Log.Information("Pool command '{Verb}' changed {Path} on {Host} (user {User}): {Change}",
                                options.Verb, document.Path, context.HostName, context.User, CliSpan.TextOf(edited.Summary));
                            output.Line([.. edited.Summary]);
                            output.WriteLine($"Saved {document.Path}. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.");
                            return edited.AfterSave?.Invoke() ?? ExitSuccess;
                        case ClusterConfigSaveRefused invalid:
                            error.ErrorLine("Refused:", "the change would make cluster.json invalid; nothing was written:");
                            foreach (var message in invalid.Errors)
                            {
                                error.Line(CliSpan.Plain("  "), CliSpan.ErrorText(message));
                            }

                            return ExitFailure;
                        case ClusterConfigSaveFailed failed:
                            error.ErrorLine("Failed:", failed.Reason);
                            return ExitFailure;
                    }

                    return ExitFailure;
                default:
                    return ExitFailure;
            }
        }
        finally
        {
            foreach (var hold in holds)
            {
                hold.Dispose();
            }
        }
    }

    private static async Task<EditOutcome> AddPoolAsync(string root, ClusterConfigEditable document, string pool, Options options, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        var error = context.Error;
        if (Overrides(document, error, create: true) is not { } overrides)
        {
            return new Refused(ExitFailure);
        }

        if (FindOverride(overrides, pool) is not null)
        {
            error.ErrorLine("Refused:", $"pool '{pool}' is already configured. Change it with 'pool {Set} {pool} …' or 'pool {AddPattern} {pool} <pattern>'.");
            return new Refused(ExitFailure);
        }

        var limits = options.Limits ?? new LimitChanges();
        var after = new PoolInfo(pool, IsDefault: false, limits.Quota?.Value, limits.MaxVolume?.Value, limits.MaxVolumes?.Value, limits.Suspended ?? false);
        // An implicit pool's folder may already hold volumes: the new limits must fit them like any tightening.
        var implicitBefore = new PoolInfo(pool, IsDefault: false, QuotaGB: null);
        if (!await FitsCurrentContentsAsync(root, implicitBefore, after, options.Force, context, holds, cancellationToken).ConfigureAwait(false))
        {
            return new Refused(ExitFailure);
        }

        var entry = new JsonObject { ["Name"] = pool };
        if (limits.Quota is not null)
        {
            entry["QuotaGB"] = limits.Quota.Value;
        }

        if (limits.MaxVolume is not null)
        {
            entry["MaxVolumeGB"] = limits.MaxVolume.Value;
        }

        if (limits.MaxVolumes is not null)
        {
            entry["MaxVolumes"] = limits.MaxVolumes.Value;
        }

        if (limits.Suspended is true)
        {
            entry["Suspended"] = true;
        }

        if (limits.Description?.Value is { } description)
        {
            entry["Description"] = description;
        }

        var patterns = options.Patterns ?? [];
        var earlier = document.Settings.Pools.EffectiveOverrides.ToList();
        foreach (var pattern in patterns)
        {
            WarnAboutPattern(pattern, pool, earlier, document.Settings.Reconciler, context.Error);
        }

        entry["VmNamePatterns"] = new JsonArray([.. patterns.Select(p => (JsonNode?)p)]);
        overrides.Add(entry);
        if (patterns.Count == 0)
        {
            context.Output.InfoLine($"Note: pool '{pool}' has no VM name patterns: VMs join it only with the Notes tag '{PoolTags.Key}{pool}' (add patterns with 'pool {AddPattern}').");
        }

        return new Edited(
        [
            CliSpan.Success("Added pool"), CliSpan.Plain(" '"), CliSpan.Value(pool), CliSpan.Plain("' ("), .. LimitSpans(after),
            .. patterns.Count > 0 ? (CliSpan[])[CliSpan.Plain("; patterns "), CliSpan.Value(string.Join(", ", patterns))] : [],
            CliSpan.Plain(")."),
        ]);
    }

    private static async Task<EditOutcome> RemovePoolAsync(string root, ClusterConfigEditable document, string pool, bool deleteKey, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        var error = context.Error;
        var poolPath = VolumeFiles.PoolPath(root, pool);
        var keyPath = PoolKeyFiles.PathFor(poolPath);
        var overrides = Overrides(document, error, create: false);
        if (overrides is null || FindOverride(overrides, pool) is not { } index)
        {
            // A retry after a key delete that failed once the pool was already removed. Only for a pool whose key
            // HyperVolume created (its _keys\<pool>.lock exists): never a name that was simply never configured.
            if (deleteKey && File.Exists(keyPath) && File.Exists(PoolKeyFiles.LockPathFor(poolPath)))
            {
                if (Directory.Exists(poolPath) ? !await PoolIsEmptyAsync(poolPath, pool, context, holds, cancellationToken).ConfigureAwait(false) : !SharedPoolIsEmpty(poolPath, pool, context))
                {
                    return new Refused(ExitFailure);
                }

                await WarnAboutTaggedVmsAsync(pool, context, cancellationToken).ConfigureAwait(false);
                return new Unchanged([CliSpan.Info($"Pool '{pool}' isn't in Pools:Overrides (already removed); deleting its key file.")], () => DeleteKey(poolPath, pool, keyPath, context));
            }

            error.ErrorLine("Refused:", $"'{pool}' is not a configured pool (it isn't in Pools:Overrides), so there is nothing to remove.");
            return new Refused(ExitFailure);
        }

        if (Directory.Exists(poolPath) ? !await PoolIsEmptyAsync(poolPath, pool, context, holds, cancellationToken).ConfigureAwait(false) : !SharedPoolIsEmpty(poolPath, pool, context))
        {
            return new Refused(ExitFailure);
        }

        overrides.RemoveAt(index);
        var summary = new List<CliSpan> { CliSpan.Success("Removed pool"), CliSpan.Plain(" '"), CliSpan.Value(pool), CliSpan.Plain("' from Pools:Overrides.") };
        Func<int>? afterSave = null;
        if (deleteKey)
        {
            // Only once the new cluster.json is written: deleting first and then failing to save would leave a configured
            // pool with no key, and the agents would refuse every node of it.
            await WarnAboutTaggedVmsAsync(pool, context, cancellationToken).ConfigureAwait(false);
            afterSave = () => DeleteKey(poolPath, pool, keyPath, context);
        }
        else if (File.Exists(keyPath))
        {
            summary.Add(CliSpan.Info($" Its folder and key file stay (delete the key with {DeleteKeyFlag})."));
        }

        if (document.Settings.Pools.AllowImplicit)
        {
            context.Output.InfoLine($"Note: Pools:AllowImplicit is true, so a VM tagged '{PoolTags.Key}{pool}' still joins '{pool}' as an implicit pool (no limits).");
        }
        else
        {
            context.Output.InfoLine($"Note: a VM tagged '{PoolTags.Key}{pool}' is now refused (Pools:AllowImplicit is false); VMs matched only by its patterns fall through to later pools or the default pool.");
        }

        return new Edited(summary, afterSave);
    }

    /// <summary>
    /// Best effort: warns (never refuses) when a VM on this host has a Notes tag naming the pool. With
    /// <c>AllowImplicit</c> such a VM keeps using the pool as an implicit pool, so deleting its key would refuse it until
    /// <c>auth init</c> and a new Secret. Only this host's VMs can be seen; Hyper-V unreachable → silently skipped.
    /// </summary>
    private static async Task WarnAboutTaggedVmsAsync(string pool, PoolCommandContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<VirtualMachine> machines;
        try
        {
            if ((await context.HyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value is not VirtualMachineList list)
            {
                return;
            }

            machines = list.Machines;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }

        var tagged = machines
            .Where(vm => PoolTags.Find(vm.Notes).Any(tag => PoolNames.Normalise(tag).Value is ValidPoolName valid && valid.Name == pool))
            .Select(vm => vm.Name)
            .ToList();
        if (tagged.Count > 0)
        {
            context.Error.Line(
                CliSpan.Warning("WARNING:"),
                CliSpan.Plain(" "),
                CliSpan.WarningText($"VM(s) on this host carry the tag '{PoolTags.Key}{pool}': "),
                CliSpan.Untrusted(string.Join(", ", tagged), CliStyle.WarningText),
                CliSpan.WarningText(". "
                    + $"While Pools:AllowImplicit is true they keep using '{pool}' as an implicit pool, and without its key they are refused until 'auth init --pool {pool}' and their cluster's Secret is updated. "
                    + "Retag them first if they belong elsewhere. (VMs on other hosts aren't checked.)"));
        }
    }

    /// <summary>
    /// True when the pool folder holds no volume, counted under the pool's <c>_quota.lock</c> (kept in
    /// <paramref name="holds"/> until the file is written), so no create can add one in between. Writes why not.
    /// </summary>
    private static async Task<bool> PoolIsEmptyAsync(string poolPath, string pool, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        if (!await LockQuotaAsync(poolPath, pool, context, holds, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        switch (PoolCapacity.CountVolumes(poolPath))
        {
            case null:
                context.Error.ErrorLine("Refused:", $"the volumes in '{poolPath}' can't be counted right now; retry.");
                return false;
            case > 0 and var count:
                context.Error.ErrorLine("Refused:", $"pool '{pool}' still holds {count} volume(s) in '{poolPath}'.");
                context.Error.InfoLine("Delete their PVCs (or move the workloads) first; a pool is removed only when it's empty. Its folder is never deleted by this command.");
                return false;
        }

        return SharedPoolIsEmpty(poolPath, pool, context);
    }

    /// <summary>
    /// Plan 07: shared (OCFS2) volumes and the heartbeat volume count too, whether or not the exclusive pool folder exists.
    /// No <c>_shared\&lt;pool&gt;</c> → true, exactly as before. Writes why not.
    /// </summary>
    private static bool SharedPoolIsEmpty(string poolPath, string pool, PoolCommandContext context)
    {
        if (Shared.SharedVolumeFiles.PoolInUse(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(poolPath)) ?? poolPath, pool) is { } shared)
        {
            context.Error.ErrorLine("Refused:", $"pool '{pool}' still has shared volumes ({shared}).");
            context.Error.InfoLine("Delete its OCFS2 PVCs, let every node leave, then 'shared delete-o2hb' removes the heartbeat volume; a pool is removed only when it's empty.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// <c>remove --delete-key</c>, after the save: the key file and its leftover temps, under the key's own lock
    /// (<see cref="PoolKeyFiles.Delete"/>). A failure here leaves the pool removed and the key in place: reported clearly.
    /// </summary>
    private static int DeleteKey(string poolPath, string pool, string keyPath, PoolCommandContext context)
    {
        switch (PoolKeyFiles.Delete(poolPath).Value)
        {
            case PoolKeyDeleted { Existed: true } deleted:
                context.Log.Warning("Deleted the key file of pool {Pool} ('pool remove --delete-key' on {Host}, user {User})", pool, context.HostName, context.User);
                context.Output.Line(
                    CliSpan.Success($"Deleted its key file '{keyPath}'{(deleted.TempsRemoved > 0 ? $" and {deleted.TempsRemoved} leftover temp file(s)" : "")}."),
                    CliSpan.Info(" If the pool is used again, run '"),
                    CliSpan.Command($"auth init{(pool == PoolNames.DefaultFolder ? "" : $" --pool {pool}")}"),
                    CliSpan.Info("' for a new key."));
                return ExitSuccess;
            case PoolKeyDeleted:
                context.Output.InfoLine($"It had no key file ('{keyPath}'), so there was no key to delete.");
                return ExitSuccess;
            case PoolKeyBusy busy:
                WriteDeleteKeyFailed(context.Error, pool, $"{busy.Reason}. Retry the same command ('");
                return ExitFailure;
            case PoolKeyWriteFailed failed:
                WriteDeleteKeyFailed(context.Error, pool, $"{failed.Reason}. Fix the cause, then retry the same command ('");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    /// <summary><c>FAILED: …</c> after a removal whose key file couldn't be deleted, with the command to retry.</summary>
    private static void WriteDeleteKeyFailed(TextWriter error, string pool, string reasonAndAdvice) => error.Line(
        CliSpan.Error("FAILED:"),
        CliSpan.Plain(" "),
        CliSpan.ErrorText($"the pool was removed from cluster.json, but its key file was NOT deleted: {reasonAndAdvice}"),
        CliSpan.Command($"pool {Remove} {pool} {DeleteKeyFlag}"),
        CliSpan.ErrorText("'); don't delete the file by hand."));

    private static EditOutcome AddPatternTo(ClusterConfigEditable document, string pool, string pattern, int? position, PoolCommandContext context)
    {
        var error = context.Error;
        if (Overrides(document, error, create: false) is not { } overrides || FindOverride(overrides, pool) is not { } index)
        {
            error.ErrorLine("Refused:", $"pool '{pool}' isn't configured; add it first with 'pool {Add} {pool} {PatternFlag} {pattern}'.");
            return new Refused(ExitFailure);
        }

        var entry = (JsonObject)overrides[index]!;
        if (PatternsOf(entry, error) is not { } patterns)
        {
            return new Refused(ExitFailure);
        }

        if (patterns.Any(p => string.Equals(p?.GetValue<string>().Trim(), pattern, StringComparison.OrdinalIgnoreCase)))
        {
            return new Unchanged([CliSpan.Info($"Pool '{pool}' already has the pattern '{pattern}'; nothing changed.")]);
        }

        if (position is { } at && at > patterns.Count + 1)
        {
            error.ErrorLine("Refused:", $"{PositionFlag} {at} is past the end; pool '{pool}' has {patterns.Count} pattern(s), so use 1 to {patterns.Count + 1}.");
            return new Refused(ExitUsage);
        }

        var earlier = document.Settings.Pools.EffectiveOverrides.Take(index).ToList();
        WarnAboutPattern(pattern, pool, earlier, document.Settings.Reconciler, error);
        patterns.Insert(position is { } p1 ? p1 - 1 : patterns.Count, pattern);
        return new Edited(
        [
            CliSpan.Success("Added pattern"), CliSpan.Plain(" '"), CliSpan.Value(pattern), CliSpan.Plain("' to pool '"), CliSpan.Value(pool),
            CliSpan.Plain("' (patterns now: "), CliSpan.Untrusted(string.Join(", ", patterns.Select(p => p?.GetValue<string>())), CliStyle.Value), CliSpan.Plain(")."),
        ]);
    }

    private static EditOutcome RemovePatternFrom(ClusterConfigEditable document, string pool, string pattern, PoolCommandContext context)
    {
        var error = context.Error;
        if (Overrides(document, error, create: false) is not { } overrides || FindOverride(overrides, pool) is not { } index)
        {
            error.ErrorLine("Refused:", $"pool '{pool}' isn't configured.");
            return new Refused(ExitFailure);
        }

        if (PatternsOf((JsonObject)overrides[index]!, error) is not { } patterns)
        {
            return new Refused(ExitFailure);
        }

        var found = patterns.FirstOrDefault(p => string.Equals(p?.GetValue<string>().Trim(), pattern, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            error.ErrorLine("Refused:", $"pool '{pool}' has no pattern '{pattern}' (it has: {(patterns.Count == 0 ? "none" : string.Join(", ", patterns.Select(p => p?.GetValue<string>())))}).");
            return new Refused(ExitFailure);
        }

        patterns.Remove(found);
        if (patterns.Count == 0)
        {
            context.Output.InfoLine($"Note: pool '{pool}' has no patterns left: VMs join it only with the Notes tag '{PoolTags.Key}{pool}'.");
        }

        return new Edited([CliSpan.Success("Removed pattern"), CliSpan.Plain(" '"), CliSpan.Value(pattern), CliSpan.Plain("' from pool '"), CliSpan.Value(pool), CliSpan.Plain("'.")]);
    }

    private static async Task<EditOutcome> SetLimitsAsync(string root, ClusterConfigEditable document, string pool, LimitChanges changes, bool force, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        var error = context.Error;
        JsonObject section;
        PoolInfo before;
        if (pool == PoolNames.DefaultFolder)
        {
            if (DefaultSection(document, error) is not { } defaultSection)
            {
                return new Refused(ExitFailure);
            }

            section = defaultSection;
            before = PoolInfo.DefaultFrom(document.Settings.Pools.Default);
        }
        else
        {
            if (Overrides(document, error, create: false) is not { } overrides || FindOverride(overrides, pool) is not { } index)
            {
                error.ErrorLine("Refused:", $"pool '{pool}' isn't configured; add it with 'pool {Add} {pool} …' (omit the name to change the default pool).");
                return new Refused(ExitFailure);
            }

            section = (JsonObject)overrides[index]!;
            before = PoolCatalog.Describe(document.Settings.Pools, pool);
        }

        var after = before with
        {
            QuotaGB = changes.Quota is { } q ? q.Value : before.QuotaGB,
            MaxVolumeGB = changes.MaxVolume is { } mv ? mv.Value : before.MaxVolumeGB,
            MaxVolumes = changes.MaxVolumes is { } mvs ? mvs.Value : before.MaxVolumes,
            Suspended = changes.Suspended ?? before.Suspended,
        };
        var beforeDescription = pool == PoolNames.DefaultFolder
            ? document.Settings.Pools.Default.Description
            : document.Settings.Pools.EffectiveOverrides.First(o => PoolNames.Normalise(o?.Name).Value is ValidPoolName v && v.Name == pool).Description;
        var description = changes.Description is { } d ? d.Value : beforeDescription;
        if (after == before && description == beforeDescription)
        {
            return new Unchanged([CliSpan.Info("Pool '"), CliSpan.Value(pool), CliSpan.Info("' already has these settings ("), .. LimitSpans(before), CliSpan.Info("); nothing changed.")]);
        }

        if (!await FitsCurrentContentsAsync(root, before, after, force, context, holds, cancellationToken).ConfigureAwait(false))
        {
            return new Refused(ExitFailure);
        }

        if (changes.Quota is not null)
        {
            ClusterConfigEditor.Set(section, "QuotaGB", changes.Quota.Value);
        }

        if (changes.MaxVolume is not null)
        {
            ClusterConfigEditor.Set(section, "MaxVolumeGB", changes.MaxVolume.Value);
        }

        if (changes.MaxVolumes is not null)
        {
            ClusterConfigEditor.Set(section, "MaxVolumes", changes.MaxVolumes.Value);
        }

        if (changes.Suspended is { } suspended)
        {
            ClusterConfigEditor.Set(section, "Suspended", suspended);
        }

        if (changes.Description is not null)
        {
            ClusterConfigEditor.Set(section, "Description", changes.Description.Value);
        }

        if (changes.Suspended is true && !before.Suspended)
        {
            context.Output.Line(
                CliSpan.WarningText($"Pool '{pool}' is suspended: new volumes and expansions are refused (poolSuspended); attach, detach and delete still work."),
                CliSpan.Info(" Resume with '"),
                CliSpan.Command($"pool {Set}{NameArgument(pool)} {ResumeFlag}"),
                CliSpan.Info("'."));
        }

        CliSpan[] describedDescription = description == beforeDescription ? []
            : description is null ? [CliSpan.Plain("; description "), CliSpan.Setting("cleared")]
            : [CliSpan.Plain("; description '"), CliSpan.Untrusted(description, CliStyle.Value), CliSpan.Plain("'")];
        return new Edited([CliSpan.Plain("Pool '"), CliSpan.Value(pool), CliSpan.Plain("': "), .. LimitSpans(before), CliSpan.Plain(" -> "), .. LimitSpans(after), .. describedDescription, CliSpan.Plain(".")]);
    }

    private static EditOutcome SetDefaultEnabled(ClusterConfigEditable document, bool enabled, PoolCommandContext context)
    {
        if (DefaultSection(document, context.Error) is not { } section)
        {
            return new Refused(ExitFailure);
        }

        if (document.Settings.Pools.Default.Enabled == enabled)
        {
            return new Unchanged([CliSpan.Info("The default pool is already "), DefaultState(enabled), CliSpan.Info("; nothing changed.")]);
        }

        ClusterConfigEditor.Set(section, nameof(DefaultPoolOptions.Enabled), enabled);
        if (!enabled)
        {
            context.Output.InfoLine("Note: VMs with no pool tag and no matching pattern are now refused (noPool), including any that use the default pool today: their disks stay attached, but new requests fail.");
        }

        return new Edited([CliSpan.Success("Default pool "), DefaultState(enabled), CliSpan.Success(".")]);
    }

    private static EditOutcome SetAllowImplicit(ClusterConfigEditable document, bool allow, PoolCommandContext context)
    {
        if (Pools(document, context.Error) is not { } pools)
        {
            return new Refused(ExitFailure);
        }

        if (document.Settings.Pools.AllowImplicit == allow)
        {
            return new Unchanged([CliSpan.Info("Pools:AllowImplicit is already "), CliSpan.Setting(Bool(allow)), CliSpan.Info("; nothing changed.")]);
        }

        ClusterConfigEditor.Set(pools, nameof(PoolsOptions.AllowImplicit), allow);
        if (!allow)
        {
            context.Output.InfoLine($"Note: a VM whose '{PoolTags.Key}<name>' tag names a pool not in Pools:Overrides is now refused (poolNotAllowed).");
        }

        return new Edited([CliSpan.Success("Pools:AllowImplicit set to "), CliSpan.Setting(Bool(allow)), CliSpan.Success(".")]);
    }

    /// <summary>
    /// Whether <paramref name="after"/>'s limits fit what the pool holds now, where they are tighter than
    /// <paramref name="before"/>'s. Any limit change (quota, cap, count, suspension) on a pool with a folder takes the
    /// pool's <c>_quota.lock</c>, which stays held (in <paramref name="holds"/>) until cluster.json is written; only a
    /// tighter limit is measured. A pool without a folder holds nothing. Over a limit:
    /// refused, or with <paramref name="force"/> a warning each. Writes its reasons; false = refuse.
    /// </summary>
    private static async Task<bool> FitsCurrentContentsAsync(string root, PoolInfo before, PoolInfo after, bool force, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        var tighterQuota = Tighter(before.QuotaGB, after.QuotaGB);
        var tighterCap = Tighter(before.MaxVolumeGB, after.MaxVolumeGB);
        var tighterCount = Tighter(before.MaxVolumes, after.MaxVolumes);
        var poolPath = VolumeFiles.PoolPath(root, after.Name);
        var limitsChange = before with { Name = after.Name, IsDefault = after.IsDefault } != after;
        if (!limitsChange || !Directory.Exists(poolPath))
        {
            return true;
        }

        // Every change to a limit (a suspension or a raise too) is written under the pool's quota lock, which every
        // create and resize holds while it reads cluster.json: none is half-way between the old and the new limits.
        if (!await LockQuotaAsync(poolPath, after.Name, context, holds, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (!(tighterQuota || tighterCap || tighterCount))
        {
            return true;
        }

        var problems = new List<string>();
        if (tighterQuota || tighterCap)
        {
            switch ((await PoolCapacity.MeasureUsageAsync(poolPath, new VirtualDiskSizeCache(context.HyperV), cancellationToken).ConfigureAwait(false)).Value)
            {
                case PoolUsageNow usage:
                    if (tighterQuota && usage.VirtualBytes > after.QuotaGB!.Value * PoolQuota.BytesPerGB)
                    {
                        problems.Add($"pool '{after.Name}' already holds {GiB(usage.VirtualBytes)} of virtual size in {usage.VolumeCount} volume(s), more than the new quota of {after.QuotaGB} GiB");
                    }

                    if (tighterCap && usage.LargestVirtualBytes > after.MaxVolumeGB!.Value * PoolQuota.BytesPerGB)
                    {
                        problems.Add($"pool '{after.Name}' has a volume of {GiB(usage.LargestVirtualBytes)}, larger than the new per-volume cap of {after.MaxVolumeGB} GiB");
                    }

                    if (tighterCount && usage.VolumeCount > after.MaxVolumes!.Value)
                    {
                        problems.Add($"pool '{after.Name}' already has {usage.VolumeCount} volumes, more than the new limit of {after.MaxVolumes}");
                    }

                    break;
                case PoolUsageUnknown unknown:
                    problems.Add($"pool '{after.Name}' usage can't be measured ({unknown.Reason}), so the new limits can't be checked");
                    break;
            }
        }
        else
        {
            switch (PoolCapacity.CountVolumes(poolPath))
            {
                case null:
                    problems.Add($"the volumes in '{poolPath}' can't be counted, so the new limit can't be checked");
                    break;
                case { } count when count > after.MaxVolumes!.Value:
                    problems.Add($"pool '{after.Name}' already has {count} volumes, more than the new limit of {after.MaxVolumes}");
                    break;
            }
        }

        if (problems.Count == 0)
        {
            return true;
        }

        foreach (var problem in problems)
        {
            if (force)
            {
                context.Error.WarningLine($"{problem}.");
            }
            else
            {
                context.Error.ErrorLine("Refused:", $"{problem}.");
            }
        }

        if (!force)
        {
            context.Error.InfoLine($"Existing volumes are never shrunk or deleted. Free space in the pool first, or add {ForceFlag} to set the limit anyway: it then refuses only new creates and expansions.");
            return false;
        }

        context.Log.Warning("Pool command set limits for pool {Pool} below its current contents with --force on {Host} (user {User}): {Problems}",
            after.Name, context.HostName, context.User, string.Join("; ", problems));
        return true;
    }

    /// <summary>Takes the pool's <c>_quota.lock</c> into <paramref name="holds"/>; false (reason written) when it stays busy.</summary>
    private static async Task<bool> LockQuotaAsync(string poolPath, string pool, PoolCommandContext context, List<IDisposable> holds, CancellationToken cancellationToken)
    {
        var quotaLock = new PoolQuotaLock(NullLogger<PoolQuotaLock>.Instance) { Timeout = context.QuotaLockTimeout };
        PoolQuotaLockResult result;
        try
        {
            result = await quotaLock.AcquireAsync(poolPath, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            result = new PoolQuotaLockBusy(ex.Message);
        }

        switch (result.Value)
        {
            case PoolQuotaLockHeld held:
                holds.Add(held.Handle);
                return true;
            case PoolQuotaLockBusy busy:
                context.Error.ErrorLine("Refused:", $"pool '{pool}' is busy ({busy.Reason}): an agent is creating or resizing a volume in it. Retry in a moment.");
                return false;
            default:
                return false;
        }
    }

    // ---- Read-only verbs ----

    private static async Task<int> RunListAsync(string root, PoolCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        var path = ClusterConfigManager.SharedPath(root);
        if (LoadSettings(path, error) is not { } loaded)
        {
            return ExitFailure;
        }

        var pools = loaded.Settings.Pools;
        var now = context.TimeProvider.GetUtcNow();
        var allowed = loaded.Settings.Reconciler.EffectiveAllowedVmNamePatterns;
        output.KeyValue("Settings:", path, CliStyle.Path, ListHeaderPad);
        output.Line(
            CliSpan.Label("Implicit:"), CliSpan.Plain("   Pools:AllowImplicit "), CliSpan.Setting(Bool(pools.AllowImplicit)),
            CliSpan.Plain($" ({(pools.AllowImplicit ? "a tag naming an unconfigured pool creates it, with no limits" : "only configured pools and the default pool")})"));
        output.Line(
            CliSpan.Label("VM filter:"), CliSpan.Plain("  Reconciler:AllowedVmNamePatterns "),
            allowed.Count == 0 ? CliSpan.WarningText("(none: no VM allowed)") : CliSpan.Untrusted(string.Join(", ", allowed), CliStyle.Value));
        output.Line(CliSpan.Label("Key folder:"), CliSpan.Plain(" "), AuthCommand.DescribeKeysFolderAcl(VolumeFiles.KeysFolderPath(root), context.Acl));

        var sizes = new VirtualDiskSizeCache(context.HyperV);
        output.WriteLine();
        output.Line(
            CliSpan.Heading(PoolNames.DefaultFolder), CliSpan.Plain("  (default pool: VMs with no tag and no matching pattern; "),
            pools.Default.Enabled ? CliSpan.Setting("enabled") : CliSpan.WarningText("DISABLED: such VMs are refused"), CliSpan.Plain(")"));
        await WritePoolAsync(root, PoolInfo.DefaultFrom(pools.Default), pools.Default.Description, null, sizes, now, context, cancellationToken).ConfigureAwait(false);

        var configured = new HashSet<string>(StringComparer.Ordinal) { PoolNames.DefaultFolder };
        var overrides = pools.EffectiveOverrides;
        for (var i = 0; i < overrides.Count; i++)
        {
            if (overrides[i] is not { } entry || PoolNames.Normalise(entry.Name).Value is not ValidPoolName valid)
            {
                continue;
            }

            configured.Add(valid.Name);
            output.WriteLine();
            output.Line(CliSpan.Heading(valid.Name), CliSpan.Plain($"  (configured: Pools:Overrides[{i}])"));
            await WritePoolAsync(root, PoolInfo.Override(valid.Name, entry), entry.Description, entry.VmNamePatterns ?? [], sizes, now, context, cancellationToken).ConfigureAwait(false);
        }

        var onDisk = Directory.EnumerateDirectories(root)
            .Select(d => VolumeFiles.PoolFolderOrNull(Path.GetFileName(d)))
            .OfType<string>()
            .Where(p => !configured.Contains(p))
            .Order(StringComparer.Ordinal);
        foreach (var folder in onDisk)
        {
            output.WriteLine();
            output.Line(
            [
                CliSpan.Heading(folder), CliSpan.Plain("  (implicit: a folder on disk, not in cluster.json; "), CliSpan.Setting("no limits"),
                .. pools.AllowImplicit ? (CliSpan[])[] : [CliSpan.Plain("; "), CliSpan.WarningText("Pools:AllowImplicit is false, so its VMs are refused")],
                CliSpan.Plain(")"),
            ]);
            await WritePoolAsync(root, new PoolInfo(folder, IsDefault: false, QuotaGB: null), null, null, sizes, now, context, cancellationToken).ConfigureAwait(false);
        }

        return ExitSuccess;
    }

    private static async Task WritePoolAsync(string root, PoolInfo pool, string? description, IReadOnlyList<string>? patterns, VirtualDiskSizeCache sizes, DateTimeOffset now, PoolCommandContext context, CancellationToken cancellationToken)
    {
        var output = context.Output;
        var poolPath = VolumeFiles.PoolPath(root, pool.Name);
        CliSpan usage;
        if (!Directory.Exists(poolPath))
        {
            usage = CliSpan.Plain("no folder yet (no volumes)");
        }
        else
        {
            usage = (await PoolCapacity.MeasureUsageAsync(poolPath, sizes, cancellationToken).ConfigureAwait(false)).Value switch
            {
                PoolUsageNow now2 => CliSpan.Value($"{GiB(now2.VirtualBytes)} of virtual size in {now2.VolumeCount} volume(s)"
                    + (now2.VolumeCount > 0 ? $", largest {GiB(now2.LargestVirtualBytes)}; files {GiB(now2.FileBytes)} on disk" : "")),
                PoolUsageUnknown unknown => CliSpan.WarningText($"unknown ({unknown.Reason})"),
                _ => CliSpan.WarningText("unknown"),
            };
        }

        Field(output, "limits:", LimitSpans(pool));
        Field(output, "used:", [usage]);
        Field(output, "patterns:",
        [
            patterns is null ? CliSpan.Setting(pool.IsDefault ? "(the default pool has none)" : "(none: implicit pool)")
            : patterns.Count == 0 ? CliSpan.Setting("(none: joined only by the Notes tag)")
            : CliSpan.Untrusted(string.Join(", ", patterns.Select((p, i) => $"{i + 1}. {p}")), CliStyle.Value),
        ]);
        Field(output, "key:", AuthCommand.DescribeKey(poolPath, now, context.Acl));
        if (!string.IsNullOrEmpty(description))
        {
            Field(output, "description:", [CliSpan.Untrusted(description, CliStyle.Value)]);
        }
    }

    /// <summary>One <c>pool list</c> field of a pool: <c>  label:</c> padded so every value starts in the same column.</summary>
    private static void Field(TextWriter output, string label, IReadOnlyList<CliSpan> value) =>
        output.Line([CliSpan.Plain("  "), CliSpan.Label(label), CliSpan.Plain(new string(' ', Math.Max(1, FieldPad - label.Length))), .. value]);

    private static async Task<int> RunResolveAsync(string root, string vm, string? notes, PoolCommandContext context, CancellationToken cancellationToken)
    {
        var (output, error) = (context.Output, context.Error);
        var path = ClusterConfigManager.SharedPath(root);
        if (LoadSettings(path, error) is not { } loaded)
        {
            return ExitFailure;
        }

        if (notes is null)
        {
            switch ((await context.HyperV.GetVirtualMachinesAsync(cancellationToken).ConfigureAwait(false)).Value)
            {
                case VirtualMachineList list when list.Machines.FirstOrDefault(m => string.Equals(m.Name, vm, StringComparison.OrdinalIgnoreCase)) is { } machine:
                    notes = machine.Notes ?? "";
                    output.Line(CliSpan.Plain("Using the Notes of VM '"), CliSpan.Untrusted(machine.Name, CliStyle.Value), CliSpan.Plain("' on this host."));
                    break;
                case VirtualMachineList:
                    notes = "";
                    output.InfoLine($"VM '{vm}' isn't on this host; assuming no Notes (pass {NotesFlag} to give them).");
                    break;
                case HyperVError hyperVError:
                    error.ErrorLine($"Hyper-V can't list this host's VMs ({hyperVError.Message}); pass {NotesFlag} to resolve without it.");
                    return ExitFailure;
            }
        }

        var catalog = PoolCatalog.For(loaded.Settings.Pools, loaded.Settings.Reconciler);
        switch (catalog.Assign(vm, notes).Value)
        {
            case PoolAssigned assigned:
                var why = assigned.Source switch
                {
                    PoolSource.Tag => $"its Notes tag '{PoolTags.Key}…'",
                    PoolSource.Pattern => "the first Pools:Overrides pattern that matches its name",
                    _ => "no tag and no matching pattern (the default pool)",
                };
                output.Line(
                [
                    CliSpan.Plain("VM '"), CliSpan.Untrusted(vm, CliStyle.Value), CliSpan.Plain("' -> pool '"), CliSpan.Value(assigned.Pool.Name),
                    CliSpan.Plain($"', by {why}. "), CliSpan.Label("Limits:"), CliSpan.Plain(" "), .. LimitSpans(assigned.Pool), CliSpan.Plain("."),
                ]);
                return ExitSuccess;
            case PoolRefused refused:
                output.Line(
                    CliSpan.Plain("VM '"), CliSpan.Untrusted(vm, CliStyle.Value), CliSpan.Plain("' "), CliSpan.ErrorText($"is refused ({refused.Reason})"),
                    CliSpan.Plain(": "), CliSpan.Untrusted(refused.Message));
                return ExitSuccess;
            default:
                return ExitFailure;
        }
    }

    /// <summary>cluster.json validated with the agent's rules (read-only verbs), or null with every problem written.</summary>
    private static ClusterSettingsLoaded? LoadSettings(string path, TextWriter error)
    {
        switch (ClusterSettingsLoader.Load(path).Value)
        {
            case ClusterSettingsLoaded loaded:
                return loaded;
            case ClusterSettingsInvalid invalid:
                error.ErrorLine($"'{path}' can't be used: {string.Join(" ", invalid.Errors)}");
                return null;
            default:
                return null;
        }
    }

    // ---- Pattern warnings ----

    /// <summary>
    /// Warns (never refuses) when VMs <paramref name="pattern"/> matches would be decided elsewhere: an earlier pool's
    /// pattern that matches some of the same names (the first matching pool wins; exact: <see cref="VmNamePatterns.Intersect"/>),
    /// or <c>Reconciler:AllowedVmNamePatterns</c> refusing them before any pool is chosen.
    /// </summary>
    internal static void WarnAboutPattern(string pattern, string pool, IReadOnlyList<PoolOverrideOptions?> earlier, ReconcilerOptions reconciler, TextWriter error)
    {
        foreach (var entry in earlier)
        {
            if (entry is null || PoolNames.Normalise(entry.Name).Value is not ValidPoolName other || other.Name == pool)
            {
                continue;
            }

            foreach (var existing in entry.VmNamePatterns ?? [])
            {
                if (VmNamePatterns.Intersect(existing, pattern))
                {
                    var all = VmNamePatterns.Covers(existing, pattern);
                    error.WarningLine($"pool '{other.Name}' comes earlier in Pools:Overrides and its pattern '{existing}' matches {(all ? "all" : "some")} of the VM names '{pattern}' matches: "
                        + $"those VMs join '{other.Name}' (the first matching pool wins), unless they carry a '{PoolTags.Key}' tag.");
                }
            }
        }

        var allowed = reconciler.EffectiveAllowedVmNamePatterns;
        if (VmNamePatterns.IsLiteral(pattern) ? !new VmNamePatterns(allowed).IsAllowed(pattern.Trim()) : !allowed.Any(a => VmNamePatterns.Intersect(a, pattern)))
        {
            error.WarningLine($"no VM name '{pattern}' matches is allowed by Reconciler:AllowedVmNamePatterns ({(allowed.Count == 0 ? "none" : string.Join(", ", allowed))}): such VMs are refused before any pool is chosen.");
        }
    }

    // ---- JSON helpers ----

    private static JsonObject? Pools(ClusterConfigEditable document, TextWriter error)
    {
        var pools = ClusterConfigEditor.GetOrAddObject(document.Root, PoolsOptions.SectionName, out var problem);
        if (problem is not null)
        {
            error.ErrorLine("Refused:", problem);
        }

        return pools;
    }

    private static JsonObject? DefaultSection(ClusterConfigEditable document, TextWriter error)
    {
        if (Pools(document, error) is not { } pools)
        {
            return null;
        }

        var section = ClusterConfigEditor.GetOrAddObject(pools, nameof(PoolsOptions.Default), out var problem);
        if (problem is not null)
        {
            error.ErrorLine("Refused:", problem);
        }

        return section;
    }

    private static JsonArray? Overrides(ClusterConfigEditable document, TextWriter error, bool create)
    {
        if (Pools(document, error) is not { } pools)
        {
            return null;
        }

        switch (ClusterConfigEditor.Get(pools, nameof(PoolsOptions.Overrides), out _, out var problem))
        {
            case JsonArray array:
                return array;
            case null when problem is not null:
                error.ErrorLine("Refused:", problem);
                return null;
            case null when create:
                var added = new JsonArray();
                ClusterConfigEditor.Set(pools, nameof(PoolsOptions.Overrides), added);
                return added;
            case null:
                return null;
            default:
                error.ErrorLine("Refused:", "Pools:Overrides is not a JSON array; fix it by hand.");
                return null;
        }
    }

    /// <summary>Index of the override whose Name normalises to <paramref name="pool"/>.</summary>
    private static int? FindOverride(JsonArray overrides, string pool)
    {
        for (var i = 0; i < overrides.Count; i++)
        {
            if (overrides[i] is JsonObject entry
                && ClusterConfigEditor.Get(entry, nameof(PoolOverrideOptions.Name), out _, out _) is JsonValue name
                && name.TryGetValue<string>(out var text)
                && PoolNames.Normalise(text).Value is ValidPoolName valid
                && valid.Name == pool)
            {
                return i;
            }
        }

        return null;
    }

    private static JsonArray? PatternsOf(JsonObject entry, TextWriter error)
    {
        switch (ClusterConfigEditor.Get(entry, nameof(PoolOverrideOptions.VmNamePatterns), out _, out var problem))
        {
            case JsonArray array when array.All(p => p is JsonValue v && v.TryGetValue<string>(out _)):
                return array;
            case null when problem is not null:
                error.ErrorLine("Refused:", problem);
                return null;
            case null:
                var added = new JsonArray();
                ClusterConfigEditor.Set(entry, nameof(PoolOverrideOptions.VmNamePatterns), added);
                return added;
            default:
                error.ErrorLine("Refused:", "the pool's VmNamePatterns is not an array of strings; fix it by hand.");
                return null;
        }
    }

    // ---- Formatting ----

    /// <summary>Where the values of <c>pool list</c>'s header lines (<c>Settings:</c>, <c>Implicit:</c>, …) start.</summary>
    private const int ListHeaderPad = 12;

    /// <summary>Where the values of a pool's fields in <c>pool list</c> start, after the two-space indent.</summary>
    private const int FieldPad = 13;

    private static bool Tighter(long? before, long? after) => after is { } a && (before is not { } b || a < b);

    private static bool Tighter(int? before, int? after) => after is { } a && (before is not { } b || a < b);

    /// <summary>
    /// A pool's limits for the console: each setting's name plain, its value styled by state: a set value
    /// <see cref="CliStyle.Value"/>, an open one (<c>unlimited</c>, <c>no cap</c>, <c>no limit</c>, <c>not suspended</c>)
    /// <see cref="CliStyle.Setting"/>, a restricting one (<c>SUSPENDED</c>) <see cref="CliStyle.WarningText"/>.
    /// </summary>
    internal static IReadOnlyList<CliSpan> LimitSpans(PoolInfo pool) =>
    [
        CliSpan.Plain("quota "), pool.QuotaGB is { } q ? CliSpan.Value($"{q} GiB") : CliSpan.Setting("unlimited"),
        CliSpan.Plain(", max volume "), pool.MaxVolumeGB is { } m ? CliSpan.Value($"{m} GiB") : CliSpan.Setting("no cap"),
        CliSpan.Plain(", max volumes "), pool.MaxVolumes is { } n ? CliSpan.Value(n.ToString(CultureInfo.InvariantCulture)) : CliSpan.Setting("no limit"),
        CliSpan.Plain(", "), pool.Suspended ? CliSpan.WarningText("SUSPENDED") : CliSpan.Setting("not suspended"),
    ];

    /// <summary><see cref="LimitSpans"/> as plain text (logs, audit): the spans' text joined, so the two can't drift.</summary>
    internal static string DescribeLimits(PoolInfo pool) => CliSpan.TextOf(LimitSpans(pool));

    private static CliSpan DefaultState(bool enabled) => enabled ? CliSpan.Setting("enabled") : CliSpan.WarningText("disabled");

    private static string GiB(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)PoolQuota.BytesPerGB:0.00} GiB");

    private static string Bool(bool value) => value ? "true" : "false";

    private static string NameArgument(string pool) => pool == PoolNames.DefaultFolder ? "" : $" {pool}";

    // ---- Parsing ----

    private static (Options? Options, string? Problem) Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return (null, null);
        }

        var verb = args[0].ToLowerInvariant();
        var rest = args.Skip(1).ToList();
        return verb switch
        {
            List => rest.Count == 0 ? (new Options(List), null) : (null, $"'pool {List}' takes no arguments."),
            Add => ParseAdd(rest),
            Remove => ParseRemove(rest),
            AddPattern => ParsePatternVerb(AddPattern, rest, allowPosition: true),
            RemovePattern => ParsePatternVerb(RemovePattern, rest, allowPosition: false),
            Set => ParseSet(rest),
            Resolve => ParseResolve(rest),
            Default => rest switch
            {
                [var flag] when Is(flag, EnableFlag) => (new Options(Default, Enable: true), null),
                [var flag] when Is(flag, DisableFlag) => (new Options(Default, Enable: false), null),
                _ => (null, $"'pool {Default}' needs {EnableFlag} or {DisableFlag}."),
            },
            AllowImplicit => rest switch
            {
                [var value] when Is(value, "true") => (new Options(AllowImplicit, Enable: true), null),
                [var value] when Is(value, "false") => (new Options(AllowImplicit, Enable: false), null),
                _ => (null, $"'pool {AllowImplicit}' needs true or false."),
            },
            _ => (null, $"Unknown verb '{args[0]}'."),
        };
    }

    private static (Options?, string?) ParseAdd(List<string> rest)
    {
        if (rest.Count == 0 || rest[0].StartsWith("--", StringComparison.Ordinal))
        {
            return (null, $"'pool {Add}' needs a pool name.");
        }

        var patterns = new List<string>();
        var limits = new LimitChanges();
        var force = false;
        for (var i = 1; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (Is(arg, PatternFlag))
            {
                if (Value(rest, ref i, PatternFlag, out var pattern) is { } missing)
                {
                    return (null, missing);
                }

                if (string.IsNullOrWhiteSpace(pattern))
                {
                    return (null, $"{PatternFlag} can't be empty.");
                }

                patterns.Add(pattern.Trim());
            }
            else if (Is(arg, ForceFlag))
            {
                force = true;
            }
            else if (Is(arg, SuspendFlag))
            {
                limits = limits with { Suspended = true };
            }
            else
            {
                var (updated, problem) = ParseLimit(rest, ref i, limits, allowNone: false);
                if (problem is not null)
                {
                    return (null, problem);
                }

                limits = updated;
            }
        }

        return (new Options(Add, Pool: rest[0], Limits: limits, Patterns: patterns, Force: force), null);
    }

    private static (Options?, string?) ParseRemove(List<string> rest) => rest switch
    {
        [var pool] when !pool.StartsWith("--", StringComparison.Ordinal) => (new Options(Remove, Pool: pool), null),
        [var pool, var flag] when !pool.StartsWith("--", StringComparison.Ordinal) && Is(flag, DeleteKeyFlag) => (new Options(Remove, Pool: pool, DeleteKey: true), null),
        _ => (null, $"'pool {Remove}' needs a pool name (and optionally {DeleteKeyFlag}); the default pool can't be removed (use 'pool {Default} {DisableFlag}')."),
    };

    private static (Options?, string?) ParsePatternVerb(string verb, List<string> rest, bool allowPosition)
    {
        if (rest.Count < 2 || rest[0].StartsWith("--", StringComparison.Ordinal) || rest[1].StartsWith("--", StringComparison.Ordinal))
        {
            return (null, $"'pool {verb}' needs a pool name and a pattern (the default pool has no patterns).");
        }

        if (string.IsNullOrWhiteSpace(rest[1]))
        {
            return (null, "The pattern can't be empty.");
        }

        int? position = null;
        for (var i = 2; i < rest.Count; i++)
        {
            if (allowPosition && Is(rest[i], PositionFlag) && position is null)
            {
                if (Value(rest, ref i, PositionFlag, out var text) is { } missing)
                {
                    return (null, missing);
                }

                if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var at) || at < 1)
                {
                    return (null, $"{PositionFlag} must be a whole number from 1 (first).");
                }

                position = at;
            }
            else
            {
                return (null, $"Unknown option '{rest[i]}' for 'pool {verb}'.");
            }
        }

        return (new Options(verb, Pool: rest[0], Pattern: rest[1].Trim(), Position: position), null);
    }

    private static (Options?, string?) ParseSet(List<string> rest)
    {
        var start = 0;
        string? pool = null;
        if (rest.Count > 0 && !rest[0].StartsWith("--", StringComparison.Ordinal))
        {
            pool = rest[0];
            start = 1;
        }

        var limits = new LimitChanges();
        var force = false;
        for (var i = start; i < rest.Count; i++)
        {
            var arg = rest[i];
            if (Is(arg, ForceFlag))
            {
                force = true;
            }
            else if (Is(arg, ClearDescriptionFlag))
            {
                if (limits.Description is not null)
                {
                    return (null, $"{DescriptionFlag}/{ClearDescriptionFlag} is given twice.");
                }

                limits = limits with { Description = new Change<string?>(null) };
            }
            else if (Is(arg, SuspendFlag) || Is(arg, ResumeFlag))
            {
                var suspend = Is(arg, SuspendFlag);
                if (limits.Suspended is { } already && already != suspend)
                {
                    return (null, $"{SuspendFlag} and {ResumeFlag} can't be combined.");
                }

                limits = limits with { Suspended = suspend };
            }
            else
            {
                var (updated, problem) = ParseLimit(rest, ref i, limits, allowNone: true);
                if (problem is not null)
                {
                    return (null, problem);
                }

                limits = updated;
            }
        }

        return limits.Any
            ? (new Options(Set, Pool: pool, Limits: limits, Force: force), null)
            : (null, $"'pool {Set}' needs at least one of {QuotaFlag}, {MaxVolumeFlag}, {MaxVolumesFlag}, {SuspendFlag}, {ResumeFlag}, {DescriptionFlag}, {ClearDescriptionFlag}.");
    }

    private static (Options?, string?) ParseResolve(List<string> rest)
    {
        string? vm = null;
        string? notes = null;
        for (var i = 0; i < rest.Count; i++)
        {
            if (Is(rest[i], VmFlag) && vm is null)
            {
                if (Value(rest, ref i, VmFlag, out var value) is { } missing)
                {
                    return (null, missing);
                }

                vm = value;
            }
            else if (Is(rest[i], NotesFlag) && notes is null)
            {
                if (Value(rest, ref i, NotesFlag, out var value) is { } missing)
                {
                    return (null, missing);
                }

                notes = value;
            }
            else
            {
                return (null, $"Unknown option '{rest[i]}' for 'pool {Resolve}'.");
            }
        }

        return string.IsNullOrWhiteSpace(vm) ? (null, $"'pool {Resolve}' needs {VmFlag} <name>.") : (new Options(Resolve, Vm: vm.Trim(), Notes: notes), null);
    }

    /// <summary>One of <c>--quota</c>, <c>--max-volume</c>, <c>--max-volumes</c>, <c>--description</c> at <paramref name="i"/>.</summary>
    private static (LimitChanges Limits, string? Problem) ParseLimit(List<string> args, ref int i, LimitChanges limits, bool allowNone)
    {
        var flag = args[i];
        if (Is(flag, QuotaFlag) || Is(flag, MaxVolumeFlag) || Is(flag, MaxVolumesFlag) || Is(flag, DescriptionFlag))
        {
            var name = flag.ToLowerInvariant();
            if (Value(args, ref i, name, out var value) is { } missing)
            {
                return (limits, missing);
            }

            if (name == DescriptionFlag)
            {
                // Literal, "none" included; an empty value clears it like --clear-description.
                return limits.Description is not null
                    ? (limits, $"{DescriptionFlag}/{ClearDescriptionFlag} is given twice.")
                    : (limits with { Description = new Change<string?>(value.Length == 0 ? null : value) }, null);
            }

            var none = Is(value, None);
            if (none && !allowNone)
            {
                return (limits, $"{name} {None} is only for 'pool {Set}' (a new pool has no limit unless one is given).");
            }

            long? number = null;
            if (!none)
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
                {
                    return (limits, $"{name} must be a whole number from 1{(allowNone ? $", or '{None}'" : "")}.");
                }

                number = parsed;
            }

            return name switch
            {
                QuotaFlag when limits.Quota is null => (limits with { Quota = new Change<long?>(number) }, null),
                MaxVolumeFlag when limits.MaxVolume is null => (limits with { MaxVolume = new Change<long?>(number) }, null),
                MaxVolumesFlag when limits.MaxVolumes is null && number is null or <= int.MaxValue => (limits with { MaxVolumes = new Change<int?>((int?)number) }, null),
                MaxVolumesFlag when limits.MaxVolumes is null => (limits, $"{name} is too large."),
                _ => (limits, $"{name} is given twice."),
            };
        }

        return (limits, $"Unknown option '{flag}'.");
    }

    private static string? Value(List<string> args, ref int i, string flag, out string value)
    {
        if (i + 1 >= args.Count)
        {
            value = "";
            return $"{flag} needs a value.";
        }

        value = args[++i];
        return null;
    }

    private static bool Is(string arg, string expected) => string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase);

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage (edits <VhdRoot>\\_config\\cluster.json for every host; omit the pool name for the default pool, never '_default'):");
        writer.UsageLine("  HyperVolume.Agent.exe pool list                                   Pools, limits, usage, patterns, key state.");
        writer.UsageLine($"  HyperVolume.Agent.exe pool add <name> [{QuotaFlag} <GB>] [{PatternFlag} <p>]... [{MaxVolumeFlag} <GB>] [{MaxVolumesFlag} <n>]");
        writer.UsageLine($"                                  [{SuspendFlag}] [{DescriptionFlag} <text>] [{ForceFlag}]");
        writer.UsageLine($"  HyperVolume.Agent.exe pool remove <name> [{DeleteKeyFlag}]             Refused while the pool folder holds volumes.");
        writer.UsageLine($"  HyperVolume.Agent.exe pool add-pattern <name> <pattern> [{PositionFlag} <n>]");
        writer.UsageLine("  HyperVolume.Agent.exe pool remove-pattern <name> <pattern>");
        writer.UsageLine($"  HyperVolume.Agent.exe pool set [<name>] [{QuotaFlag} <GB|{None}>] [{MaxVolumeFlag} <GB|{None}>] [{MaxVolumesFlag} <n|{None}>]");
        writer.UsageLine($"                                  [{SuspendFlag}|{ResumeFlag}] [{DescriptionFlag} <text>|{ClearDescriptionFlag}] [{ForceFlag}]");
        writer.UsageLine($"                                  A lower limit than the pool already uses is refused unless {ForceFlag}.");
        writer.UsageLine($"  HyperVolume.Agent.exe pool resolve {VmFlag} <name> [{NotesFlag} <text>]  Which pool a VM lands in, and why.");
        writer.UsageLine($"  HyperVolume.Agent.exe pool default {EnableFlag}|{DisableFlag}");
        writer.UsageLine("  HyperVolume.Agent.exe pool allow-implicit true|false");
        writer.UsageLine("Sizes are GiB of virtual (maximum) disk size. cluster.json must have no comments (the commands rewrite it).");
    }
}
