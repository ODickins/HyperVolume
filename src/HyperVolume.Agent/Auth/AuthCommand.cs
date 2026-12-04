using System.Globalization;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Auth;

/// <summary>Everything <see cref="AuthCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="IsElevated">True when running as an Administrator (elevated).</param>
/// <param name="FolderCreator">Creates a pool folder, or <c>_keys</c>, with its restricted ACL.</param>
/// <param name="Acl">Checks a key file's and <c>_keys</c>' ACLs.</param>
/// <param name="Log">Audit log (the agent's log file). Never given a key.</param>
/// <param name="UserName">Who runs the command (for the audit log); defaults to the current process's user.</param>
public sealed record AuthCommandContext(
    string SettingsPath,
    string HostName,
    TimeProvider TimeProvider,
    Func<bool> IsElevated,
    IPoolFolderCreator FolderCreator,
    IPoolKeyAclVerifier Acl,
    ILogger Log,
    TextWriter Output,
    TextWriter Error,
    string? UserName = null)
{
    public string User => UserName ?? $@"{Environment.UserDomainName}\{Environment.UserName}";
}

/// <summary>
/// <c>HyperVolume.Agent.exe auth init|show-key|rotate-key|list</c>: the per-pool keys in
/// <c>&lt;VhdRoot&gt;\_keys\&lt;pool folder&gt;.json</c>.
/// <c>--pool &lt;name&gt;</c> is optional (omitted = the default pool, <c>_default</c>) and goes through pool name
/// normalisation; a value starting with <c>_</c> or normalising to <c>default</c> is refused (it would address an
/// ordinary pool, not the default one). Every verb needs elevation and an available VHDX root (from the local agent.json).
/// Exit 0 ok, 1 failure, 2 usage (including rotate-key without <c>--confirm</c>).
/// </summary>
public static class AuthCommand
{
    public const string Name = "auth";
    public const string Init = "init";
    public const string ShowKey = "show-key";
    public const string RotateKey = "rotate-key";
    public const string List = "list";

    public const string PoolFlag = "--pool";
    public const string ConfirmFlag = "--confirm";
    public const string GraceFlag = "--grace-minutes";
    public const string ForceFlag = "--force";

    public const int DefaultGraceMinutes = 60;
    public const int MaxGraceMinutes = 7 * 24 * 60;

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <summary>
    /// What to do about a key file others can (or could) change, own or read (R3-002): fix the ACL, then rotate with
    /// no grace period, so the old key (possibly planted or exposed) stops working at once instead of staying valid as
    /// the previous key. Used by the agent log and the CLI.
    /// </summary>
    public static string UntrustedKeyAdvice(string pool) =>
        $"Restrict the key file and the {VolumeFiles.KeysFolder} folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth {RotateKey}{PoolArgument(pool)} {ConfirmFlag} {GraceFlag} 0' "
        + $"(add {ForceFlag} if a previous key is still in its grace period) and put the new key into the cluster's {RequestAuthoriser.SecretName} Secret. "
        + "No grace period: the old key may be known to someone else, and a grace period would keep it valid.";

    /// <summary>
    /// <see cref="UntrustedKeyAdvice"/> for the <c>_keys</c> folder itself: every pool's key may have been planted or
    /// read, so every pool's key is rotated with no grace period once the folder is fixed.
    /// </summary>
    public static string UntrustedKeysFolderAdvice(string keysFolder) =>
        $"Restrict {keysFolder} to SYSTEM and Administrators only (owner BUILTIN\\Administrators, inheritance disabled), then run 'HyperVolume.Agent.exe auth {RotateKey} [{PoolFlag} <name>] {ConfirmFlag} {GraceFlag} 0' for every pool "
        + $"(add {ForceFlag} if a previous key is still in its grace period) and put each new key into its cluster's {RequestAuthoriser.SecretName} Secret. "
        + "No grace period: the old keys may be known to someone else, and a grace period would keep them valid.";

    private sealed record Options(string Verb, string? Pool, bool Confirm, int GraceMinutes, bool Force);

    /// <param name="args">Arguments after <c>auth</c>.</param>
    public static int Run(IReadOnlyList<string> args, AuthCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var error = context.Error;
        if (args.Count > 0 && CommandLine.IsHelp(args[0]))
        {
            WriteUsage(context.Output);
            return ExitSuccess;
        }

        if (Parse(args) is not { } options)
        {
            WriteUsage(error);
            return ExitUsage;
        }

        if (options.Verb == RotateKey && !options.Confirm)
        {
            error.ErrorLine("Refused:", $"rotate-key needs {ConfirmFlag}.");
            error.InfoLine("A new key must be put into the pool's Kubernetes Secret before the grace period ends, or that cluster's CSI pods are refused.");
            return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.ErrorLine("The auth commands must run elevated (as an Administrator).");
            return ExitFailure;
        }

        if (RequireRoot(context) is not { } root)
        {
            return ExitFailure;
        }

        if (options.Verb == List)
        {
            return RunList(root, context);
        }

        if (CommandLine.ResolvePool(options.Pool, PoolFlag, error) is not { } pool)
        {
            return ExitUsage;
        }

        var poolPath = VolumeFiles.PoolPath(root, pool);
        return options.Verb switch
        {
            Init => RunInit(pool, root, poolPath, context),
            ShowKey => RunShowKey(pool, poolPath, options.Force, context),
            _ => RunRotate(pool, poolPath, TimeSpan.FromMinutes(options.GraceMinutes), options.Force, context),
        };
    }

    private static int RunInit(string pool, string root, string poolPath, AuthCommandContext context)
    {
        if (!Directory.Exists(poolPath))
        {
            try
            {
                context.FolderCreator.Create(poolPath);
                context.Log.Information("Created pool folder {PoolFolder} for pool {Pool} ('auth init' on {Host})", poolPath, pool, context.HostName);
                context.Output.SuccessLine($"Created pool folder {poolPath}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Error.ErrorLine($"Cannot create the pool folder '{poolPath}': {ex.Message}");
                return ExitFailure;
            }
        }

        switch (PoolKeyFiles.EnsureKeysFolder(root, context.FolderCreator).Value)
        {
            case PoolFolderUnavailable unavailable:
                context.Error.ErrorLine($"Cannot create the key folder: {unavailable.Reason}");
                return ExitFailure;
            case PoolFolderReady { Created: true, Path: var keysFolder }:
                context.Log.Information("Created the key folder {KeysFolder} ('auth init' on {Host})", keysFolder, context.HostName);
                break;
        }

        switch (PoolKeyFiles.Create(poolPath, context.TimeProvider.GetUtcNow()).Value)
        {
            case PoolKeyFound { Created: true, Key: var key }:
                var path = PoolKeyFiles.PathFor(poolPath);
                context.Log.Information("Created the key file {Path} for pool {Pool} ('auth init' on {Host})", path, pool, context.HostName);
                context.Output.Line(CliSpan.Plain("Pool "), CliSpan.Value(pool), CliSpan.Plain(": "), CliSpan.Success("key created"), CliSpan.Plain(" "), CliSpan.Value(Format(key.AuthKeyCreatedUtc)), CliSpan.Plain("."));
                CheckAcl(path, pool, context);
                context.Output.Line(CliSpan.Info("Run '"), CliSpan.Command($"HyperVolume.Agent.exe auth show-key{PoolArgument(pool)}"), CliSpan.Info("' to put it into the cluster's Secret."));
                return ExitSuccess;
            case PoolKeyFound { Key: var key }:
                context.Output.Line(CliSpan.Plain("Pool "), CliSpan.Value(pool), CliSpan.Info($" already has a key (created {Format(key.AuthKeyCreatedUtc)}); nothing changed."));
                return ExitSuccess;
            case PoolKeyUnreadable unreadable:
                context.Error.ErrorLine($"Pool {pool}: the existing key file is unreadable ({unreadable.Reason}). Nothing changed: it is never replaced automatically.");
                WriteUnreadableAdvice(context.Error);
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.ErrorLine($"Pool {pool}: {busy.Reason}. Nothing changed; try again.");
                return ExitFailure;
            case PoolKeyWriteFailed writeFailed:
                context.Error.ErrorLine($"Pool {pool}: the key file could not be written ({writeFailed.Reason}). Nothing changed. Fix the cause (free space, the key folder's permissions) and try again.");
                return ExitFailure;
            default:
                context.Error.ErrorLine($"Pool {pool}: the key folder '{PoolKeyFiles.KeysFolderFor(poolPath)}' is missing.");
                return ExitFailure;
        }
    }

    private static int RunShowKey(string pool, string poolPath, bool force, AuthCommandContext context)
    {
        // R3-007: the same trust check as the agent, on the same handle the key is read through (see PoolKeyStore.Vet).
        switch (PoolKeyFiles.Read(poolPath, context.Acl.Verify).Value)
        {
            case PoolKeyFound { Key: var key, Acl: var acl }:
                var untrusted = acl?.Value switch
                {
                    PoolKeyAclUnsafe @unsafe => $"can be modified or is owned by {string.Join(", ", @unsafe.Principals)}",
                    PoolKeyAclUnknown unknown => $"has an ACL that can't be checked ({unknown.Reason})",
                    null => "has an ACL that wasn't checked",
                    _ => null,
                } ?? UntrustedKeysFolder(poolPath, context);
                if (untrusted is not null && !force)
                {
                    context.Error.ErrorLine("Refused:", $"pool {pool}'s key file {untrusted}. The agent doesn't trust this key (someone could have planted it) and refuses the pool's requests, so putting it into the Secret wouldn't help.");
                    context.Error.WriteLine(UntrustedKeyAdvice(pool));
                    context.Error.InfoLine($"To print it anyway, add {ForceFlag}.");
                    return ExitUsage;
                }

                // R2-009: disclosing a key leaves a trace (pool, host, user; never the key).
                if (untrusted is not null)
                {
                    context.Log.Warning("Key of pool {Pool} shown by 'auth show-key {Force}' on {Host} by {User}, although its key file {Reason} and the agent doesn't trust it",
                        pool, ForceFlag, context.HostName, context.User, untrusted);
                    context.Error.WarningLine($"pool {pool}'s key file {untrusted}. The agent does NOT trust this key and refuses the pool's requests; it may be known to someone else. Don't put it into the Secret: {UntrustedKeyAdvice(pool)}");
                }
                else
                {
                    context.Log.Information("Key of pool {Pool} shown by 'auth show-key' on {Host} by {User}", pool, context.HostName, context.User);
                    if (acl?.Value is PoolKeyAclTooOpen open)
                    {
                        // Used by the agent, but readable by others: it may be known already.
                        context.Error.WarningLine($"pool {pool}'s key file is readable by {string.Join(", ", open.Principals)}, so this key may be known to someone else. {UntrustedKeyAdvice(pool)}");
                    }
                }

                var output = context.Output;
                output.KeyValue("Pool:", pool, pad: KeyValuePad);
                output.KeyValue("Key:", key.AuthKey, CliStyle.Secret, KeyValuePad);
                output.KeyValue("Created:", Format(key.AuthKeyCreatedUtc), pad: KeyValuePad);
                WriteSecretExample(output);
                return ExitSuccess;
            case PoolKeyMissing:
                context.Error.Line(CliSpan.ErrorText($"Pool {pool} has no key yet."), CliSpan.Info(" Run '"), CliSpan.Command($"HyperVolume.Agent.exe auth init{PoolArgument(pool)}"), CliSpan.Info("'."));
                return ExitFailure;
            case PoolKeyUnreadable unreadable:
                context.Error.ErrorLine($"Pool {pool}: the key file is unreadable ({unreadable.Reason}).");
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.ErrorLine($"Pool {pool}: {busy.Reason}. Try again.");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    private static int RunRotate(string pool, string poolPath, TimeSpan grace, bool force, AuthCommandContext context)
    {
        var now = context.TimeProvider.GetUtcNow();
        if (grace > TimeSpan.Zero && (UntrustedReason(PoolKeyFiles.PathFor(poolPath), context) ?? UntrustedKeysFolder(poolPath, context)) is { } untrusted)
        {
            // R3-002: a grace period keeps the current key valid as the previous one. If others could have planted or
            // read it, that would keep a possibly known key working for the whole grace period.
            context.Error.ErrorLine("Refused:", $"pool {pool}'s key file {untrusted}, so its current key may be known to someone else.");
            context.Error.ErrorLine($"Rotating with a grace period would keep that key valid for {grace.TotalMinutes.ToString(CultureInfo.InvariantCulture)} more minutes as the previous key.");
            context.Error.WriteLine(UntrustedKeyAdvice(pool));
            return ExitUsage;
        }

        // Only to report what --force cut short; the guard itself is evaluated under the rotation lock.
        var droppedUntil = force && PoolKeyFiles.Read(poolPath).Value is PoolKeyFound { Key: var before } && before.PreviousInGrace(now)
            ? before.PreviousAuthKeyExpiresUtc
            : null;
        switch (PoolKeyFiles.Rotate(poolPath, now, grace, force).Value)
        {
            case PoolKeyPreviousInGrace inGrace:
                context.Error.ErrorLine("Refused:", $"pool {pool}'s previous key is still accepted until {Format(inGrace.PreviousExpiresUtc)} (grace period of the last rotation).");
                context.Error.InfoLine($"Rotating again now would drop it at once, and nodes whose Secret still has it would be refused. Wait until then, or add {ForceFlag}.");
                return ExitUsage;
            case PoolKeyFound { Key: var key }:
                context.Log.Warning(
                    "Key of pool {Pool} rotated by 'auth rotate-key' on {Host} by {User}; the previous key is accepted until {Expires:u}",
                    pool, context.HostName, context.User, now + grace);
                var output = context.Output;
                if (droppedUntil is { } cutShort)
                {
                    context.Log.Warning(
                        "Rotation of pool {Pool} used {Force}: the key before the previous one, accepted until {Expires:u}, is no longer accepted",
                        pool, ForceFlag, cutShort);
                    output.Line(CliSpan.Warning($"{ForceFlag}:"), CliSpan.Plain(" "), CliSpan.WarningText($"the older key that was in its grace period until {Format(cutShort)} is no longer accepted."));
                }

                output.Line(CliSpan.Plain("Pool "), CliSpan.Value(pool), CliSpan.Plain(": "), CliSpan.Success("new key created"), CliSpan.Plain(" "), CliSpan.Value(Format(key.AuthKeyCreatedUtc)), CliSpan.Plain("."));
                output.InfoLine(grace > TimeSpan.Zero
                    ? $"The previous key is accepted until {Format(now + grace)} ({grace.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes); update the cluster's Secret before then."
                    : "The previous key is no longer accepted; update the cluster's Secret now.");
                output.KeyValue("Key:", key.AuthKey, CliStyle.Secret, KeyValuePad);
                WriteSecretExample(output, replace: true);
                CheckAcl(PoolKeyFiles.PathFor(poolPath), pool, context);
                return ExitSuccess;
            case PoolKeyMissing:
                context.Error.Line(CliSpan.ErrorText($"Pool {pool} has no key to rotate."), CliSpan.Info(" Run '"), CliSpan.Command($"HyperVolume.Agent.exe auth init{PoolArgument(pool)}"), CliSpan.Info("'."));
                return ExitFailure;
            case PoolKeyUnreadable unreadable:
                context.Error.ErrorLine($"Pool {pool}: the existing key file is unreadable ({unreadable.Reason}). Nothing changed.");
                WriteUnreadableAdvice(context.Error);
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.ErrorLine($"Pool {pool}: {busy.Reason}.");
                context.Error.ErrorLine("The key was NOT rotated: the current key file is intact and the current key still works. Try again.");
                return ExitFailure;
            case PoolKeyWriteFailed writeFailed:
                context.Error.ErrorLine($"Pool {pool}: the new key could not be written ({writeFailed.Reason}).");
                context.Error.ErrorLine("The key was NOT rotated: the current key file is intact and the current key still works. Fix the cause (free space, the key folder's permissions) and try again.");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    private static int RunList(string root, AuthCommandContext context)
    {
        var now = context.TimeProvider.GetUtcNow();
        var pools = Directory.EnumerateDirectories(root)
            .Select(d => VolumeFiles.PoolFolderOrNull(Path.GetFileName(d)))
            .OfType<string>()
            .Order(StringComparer.Ordinal)
            .ToList();
        if (pools.Count == 0)
        {
            context.Output.InfoLine("No pool folders yet.");
            return ExitSuccess;
        }

        var keysFolder = DescribeKeysFolderAcl(VolumeFiles.KeysFolderPath(root), context.Acl);
        foreach (var pool in pools)
        {
            var poolPath = VolumeFiles.PoolPath(root, pool);
            var status = DescribeKey(poolPath, now, context.Acl);
            CliSpan[] legacy = File.Exists(Path.Combine(poolPath, VolumeFiles.LegacyPoolKeyFileName))
                ? [CliSpan.Plain("; "), CliSpan.WarningText($"old {VolumeFiles.LegacyPoolKeyFileName} in the pool folder is not used (delete it)")]
                : [];
            context.Output.Line([CliSpan.Value(pool), CliSpan.Plain(new string(' ', Math.Max(0, 24 - pool.Length) + 1)), .. status, CliSpan.Plain("; "), keysFolder, .. legacy]);
        }

        return ExitSuccess;
    }

    /// <summary>
    /// For a key file that really can't be parsed. Never "remove it": a missing key file in a pool in use means a new
    /// key, and every node of that cluster refused until its Secret is updated.
    /// </summary>
    private static void WriteUnreadableAdvice(TextWriter error) =>
        error.InfoLine("Check the agent log, then repair the file or restore it from a backup. Don't delete it: the pool's nodes would be refused until a new key is created and the cluster's Secret updated.");

    /// <summary>
    /// A pool's key for <c>auth list</c> and <c>pool list</c>: creation time, previous key's grace and the key file's ACL
    /// verdict. Never the key, any part of it, or its hash. A missing key is "created on first use" only when the agent
    /// would do that (<see cref="PoolKeyStore.InUse"/> finds no evidence of use); otherwise only <c>auth init</c> creates
    /// it, e.g. after <c>pool remove --delete-key</c>, which leaves the key's <c>.lock</c>.
    /// </summary>
    internal static IReadOnlyList<CliSpan> DescribeKey(string poolPath, DateTimeOffset now, IPoolKeyAclVerifier acl) => PoolKeyFiles.Read(poolPath).Value switch
    {
        PoolKeyFound { Key: var key } =>
        [
            CliSpan.Plain("key created "), CliSpan.Dim(Format(key.AuthKeyCreatedUtc)), CliSpan.Plain("; "),
            .. key.PreviousInGrace(now)
                ? (CliSpan[])[CliSpan.Plain("previous key in grace until "), CliSpan.Dim(Format(key.PreviousAuthKeyExpiresUtc!.Value))]
                : [CliSpan.Plain("no previous key in grace")],
            CliSpan.Plain("; "), DescribeAcl(PoolKeyFiles.PathFor(poolPath), acl),
        ],
        PoolKeyMissing => PoolKeyStore.InUse(poolPath) is { } evidence
            ?
            [
                CliSpan.WarningText($"no key, and the agent won't create one ({evidence}: the pool is in use or has had a key)"), CliSpan.Plain(": run '"),
                CliSpan.Command($"HyperVolume.Agent.exe auth init{PoolArgument(PoolKeyFiles.PoolFolderOf(poolPath))}"), CliSpan.Plain("'"),
            ]
            : [CliSpan.Setting("no key yet"), CliSpan.Plain(" "), CliSpan.Dim("(created on first use, or run 'auth init')")],
        PoolKeyUnreadable unreadable => [CliSpan.ErrorText($"UNREADABLE: {unreadable.Reason}")],
        PoolKeyBusy busy => [CliSpan.WarningText($"busy: {busy.Reason}")],
        PoolKeyWriteFailed writeFailed => [CliSpan.ErrorText($"write failed: {writeFailed.Reason}")],
        _ => [CliSpan.Plain("unknown")],
    };

    private static CliSpan DescribeAcl(string path, IPoolKeyAclVerifier acl) => acl.Verify(path).Value switch
    {
        PoolKeyAclRestricted => CliSpan.Success("ACL ok"),
        PoolKeyAclUnsafe @unsafe => CliSpan.Untrusted($"ACL UNSAFE, key not trusted (requests refused): {string.Join(", ", @unsafe.Principals)}", CliStyle.ErrorText),
        PoolKeyAclTooOpen open => CliSpan.Untrusted($"ACL TOO OPEN: {string.Join(", ", open.Principals)}", CliStyle.WarningText),
        PoolKeyAclUnknown unknown => CliSpan.ErrorText($"ACL unknown, key not trusted (requests refused): {unknown.Reason}"),
        _ => CliSpan.ErrorText("ACL unknown"),
    };

    /// <summary>The <c>_keys</c> folder's verdict for <c>auth list</c> (the same check as the agent's).</summary>
    internal static CliSpan DescribeKeysFolderAcl(string keysFolder, IPoolKeyAclVerifier acl) =>
        !Directory.Exists(keysFolder) ? CliSpan.Setting("no key folder yet") : acl.VerifyKeysFolder(keysFolder).Value switch
        {
            PoolKeyAclRestricted => CliSpan.Success("key folder ACL ok"),
            PoolKeyAclUnsafe @unsafe => CliSpan.Untrusted($"KEY FOLDER ACL UNSAFE, keys not trusted (requests refused): {string.Join(", ", @unsafe.Principals)}", CliStyle.ErrorText),
            PoolKeyAclTooOpen open => CliSpan.Untrusted($"KEY FOLDER ACL TOO OPEN: {string.Join(", ", open.Principals)}", CliStyle.WarningText),
            PoolKeyAclUnknown unknown => CliSpan.ErrorText($"key folder ACL unknown, keys not trusted (requests refused): {unknown.Reason}"),
            _ => CliSpan.ErrorText("key folder ACL unknown"),
        };

    /// <summary>Why the agent wouldn't trust any key in <c>_keys</c> (owned by or writable for others, or its ACL can't be read), or null.</summary>
    private static string? UntrustedKeysFolder(string poolPath, AuthCommandContext context) =>
        context.Acl.VerifyKeysFolder(PoolKeyFiles.KeysFolderFor(poolPath)).Value switch
        {
            PoolKeyAclUnsafe @unsafe => $"is in a key folder that can be modified or is owned by {string.Join(", ", @unsafe.Principals)}",
            PoolKeyAclUnknown unknown => $"is in a key folder whose ACL can't be checked ({unknown.Reason})",
            _ => null,
        };

    /// <summary>Why the key file's current key can't be trusted to be secret (its ACL isn't restricted), or null.</summary>
    private static string? UntrustedReason(string path, AuthCommandContext context) => context.Acl.Verify(path).Value switch
    {
        PoolKeyAclUnsafe @unsafe => $"can be modified or is owned by {string.Join(", ", @unsafe.Principals)}",
        PoolKeyAclTooOpen open => $"is readable by {string.Join(", ", open.Principals)}",
        PoolKeyAclUnknown unknown => $"has an ACL that can't be checked ({unknown.Reason})",
        _ => null,
    };

    private static void CheckAcl(string path, string pool, AuthCommandContext context)
    {
        var keysFolder = Path.GetDirectoryName(path)!;
        switch (context.Acl.VerifyKeysFolder(keysFolder).Value)
        {
            case PoolKeyAclUnsafe @unsafe:
                context.Log.Error("The key folder {KeysFolder} can be modified or is owned by {Principals}; the agent won't trust any key in it.",
                    keysFolder, string.Join(", ", @unsafe.Principals));
                context.Error.ErrorLine("ERROR:", $"{keysFolder} can be modified or is owned by {string.Join(", ", @unsafe.Principals)}; the agent refuses every pool's requests until it is fixed. {UntrustedKeysFolderAdvice(keysFolder)}");
                break;
            case PoolKeyAclTooOpen open:
                context.Log.Error("The key folder {KeysFolder} is accessible by {Principals}; only SYSTEM and Administrators should have access to it.",
                    keysFolder, string.Join(", ", open.Principals));
                context.Error.WarningLine($"{keysFolder} is accessible by {string.Join(", ", open.Principals)}. {UntrustedKeysFolderAdvice(keysFolder)}");
                break;
            case PoolKeyAclUnknown unknown:
                context.Error.ErrorLine($"Could not check the ACL of {keysFolder}: {unknown.Reason}. The agent refuses every pool's requests until it can. {UntrustedKeysFolderAdvice(keysFolder)}");
                break;
        }

        switch (context.Acl.Verify(path).Value)
        {
            case PoolKeyAclUnsafe @unsafe:
                context.Log.Error("The key file {Path} of pool {Pool} can be changed, replaced, re-permissioned or is owned by {Principals}; the agent won't trust it.",
                    path, pool, string.Join(", ", @unsafe.Principals));
                context.Error.ErrorLine("ERROR:", $"{path} can be modified or is owned by {string.Join(", ", @unsafe.Principals)}; the agent refuses this pool's requests until it is fixed. {UntrustedKeyAdvice(pool)}");
                break;
            case PoolKeyAclTooOpen open:
                context.Log.Error("The key file {Path} of pool {Pool} is accessible by {Principals}; only SYSTEM and Administrators should be able to read, change or own it.",
                    path, pool, string.Join(", ", open.Principals));
                context.Error.WarningLine($"{path} is accessible by {string.Join(", ", open.Principals)}. {UntrustedKeyAdvice(pool)}");
                break;
            case PoolKeyAclUnknown unknown:
                context.Error.ErrorLine($"Could not check the ACL of {path}: {unknown.Reason}. The agent refuses this pool's requests until it can. {UntrustedKeyAdvice(pool)}");
                break;
        }
    }

    /// <summary>The configured root, if it exists and has a readable marker; otherwise prints why and returns null.</summary>
    private static string? RequireRoot(AuthCommandContext context) => CommandLine.RequireRoot(context.SettingsPath, context.Error);

    private static Options? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return null;
        }

        var verb = args[0].ToLowerInvariant();
        if (verb is not (Init or ShowKey or RotateKey or List))
        {
            return null;
        }

        string? pool = null;
        var confirm = false;
        var force = false;
        int? grace = null;
        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (verb != List && string.Equals(arg, PoolFlag, StringComparison.OrdinalIgnoreCase) && pool is null && i + 1 < args.Count)
            {
                pool = args[++i];
            }
            else if (verb == RotateKey && string.Equals(arg, ConfirmFlag, StringComparison.OrdinalIgnoreCase))
            {
                confirm = true;
            }
            else if (verb is RotateKey or ShowKey && string.Equals(arg, ForceFlag, StringComparison.OrdinalIgnoreCase))
            {
                force = true;
            }
            else if (verb == RotateKey && string.Equals(arg, GraceFlag, StringComparison.OrdinalIgnoreCase) && grace is null && i + 1 < args.Count
                && int.TryParse(args[++i], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes <= MaxGraceMinutes)
            {
                grace = minutes;
            }
            else
            {
                return null;
            }
        }

        return new Options(verb, pool, confirm, grace ?? DefaultGraceMinutes, force);
    }

    /// <summary>
    /// How to put the key into the cluster's Secret without it ever being on a command line (shell history, the process
    /// list): read it into an owner-only file without echo, create the Secret from the file, delete the file (R2-009).
    /// Never contains the key itself.
    /// </summary>
    private static void WriteSecretExample(TextWriter output, bool replace = false)
    {
        output.WriteLine();
        output.WriteLine(replace
            ? "Update the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:"
            : "Create the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:");
        output.Line(CliSpan.Plain("  "), CliSpan.Heading("1."), CliSpan.Plain(" Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):"));
        output.Line(CliSpan.Plain("       "), CliSpan.Label("bash:"), CliSpan.Plain("       "), CliSpan.Command("(umask 077; read -rs -p 'authKey: ' k; printf %s \"$k\" > authKey; unset k)"));
        output.Line(CliSpan.Plain("       "), CliSpan.Label("PowerShell:"), CliSpan.Plain(" "),
            CliSpan.Command("$k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r \"${env:USERNAME}:F\" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k"));
        var create = $"kubectl create secret generic {RequestAuthoriser.SecretName} -n <namespace> --from-file=authKey=./authKey";
        output.Line(CliSpan.Plain("  "), CliSpan.Heading("2."), CliSpan.Plain(" "), CliSpan.Command(replace ? $"{create} --dry-run=client -o yaml | kubectl apply -f -" : create));
        output.Line(CliSpan.Plain("  "), CliSpan.Heading("3."), CliSpan.Plain(" Delete the file: "), CliSpan.Command("rm authKey"), CliSpan.Plain(" (PowerShell: "), CliSpan.Command("Remove-Item authKey"), CliSpan.Plain(")"));
    }

    /// <summary>Where the values of <c>show-key</c>'s <c>Pool:</c>, <c>Key:</c>, <c>Created:</c> lines start.</summary>
    private const int KeyValuePad = 10;

    private static string PoolArgument(string pool) => pool == PoolNames.DefaultFolder ? "" : $" {PoolFlag} {pool}";

    private static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("u", CultureInfo.InvariantCulture);

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage (--pool is optional; omit it for the default pool, never '--pool _default'):");
        writer.UsageLine("  HyperVolume.Agent.exe auth init [--pool <name>]                 Create the pool folder and its key (in _keys) if missing.");
        writer.UsageLine($"  HyperVolume.Agent.exe auth show-key [--pool <name>] [{ForceFlag}]   Print the pool's key and a kubectl example.");
        writer.UsageLine($"                                                                  Refused if the agent wouldn't trust the key (its ACL), unless {ForceFlag}.");
        writer.UsageLine($"  HyperVolume.Agent.exe auth rotate-key [--pool <name>] {ConfirmFlag} [{GraceFlag} {DefaultGraceMinutes}] [{ForceFlag}]");
        writer.UsageLine("                                                                  New key; the old one is accepted for the grace period.");
        writer.UsageLine($"                                                                  Refused while a previous key is still in grace, unless {ForceFlag}.");
        writer.UsageLine($"                                                                  Refused with a grace period while the key file's ACL isn't");
        writer.UsageLine($"                                                                  restricted: fix it, then use {GraceFlag} 0.");
        writer.UsageLine("  HyperVolume.Agent.exe auth list                                 Pools, key creation, grace periods, ACL check (never keys).");
    }
}
