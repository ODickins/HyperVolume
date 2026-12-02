using System.Globalization;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using ILogger = Serilog.ILogger;

namespace HyperVolume.Agent.Auth;

/// <summary>Everything <see cref="AuthCommand"/> needs from the machine, so tests can supply fakes.</summary>
/// <param name="IsElevated">True when running as an Administrator (elevated).</param>
/// <param name="FolderCreator">Creates a pool folder with its restricted ACL.</param>
/// <param name="Acl">Checks a new key file's ACL.</param>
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
/// <c>HyperVolume.Agent.exe auth init|show-key|rotate-key|list</c>: the per-pool keys in <c>&lt;pool folder&gt;\_pool.json</c>.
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

    /// <summary>What <c>_default</c> (and <c>default</c>) normalise to: refused, see <see cref="Run"/>.</summary>
    private const string DefaultPoolAlias = "default";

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
        $"Restrict the pool folder and the file to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth {RotateKey}{PoolArgument(pool)} {ConfirmFlag} {GraceFlag} 0' "
        + $"(add {ForceFlag} if a previous key is still in its grace period) and put the new key into the cluster's {RequestAuthoriser.SecretName} Secret. "
        + "No grace period: the old key may be known to someone else, and a grace period would keep it valid.";

    private sealed record Options(string Verb, string? Pool, bool Confirm, int GraceMinutes, bool Force);

    /// <param name="args">Arguments after <c>auth</c>.</param>
    public static int Run(IReadOnlyList<string> args, AuthCommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var error = context.Error;
        if (Parse(args) is not { } options)
        {
            WriteUsage(error);
            return ExitUsage;
        }

        if (options.Verb == RotateKey && !options.Confirm)
        {
            error.WriteLine($"Refused: rotate-key needs {ConfirmFlag}.");
            error.WriteLine("A new key must be put into the pool's Kubernetes Secret before the grace period ends, or that cluster's CSI pods are refused.");
            return ExitUsage;
        }

        if (!context.IsElevated())
        {
            error.WriteLine("The auth commands must run elevated (as an Administrator).");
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

        string pool;
        switch (options.Pool is null ? new ValidPoolName(PoolNames.DefaultFolder) : PoolNames.Normalise(options.Pool).Value)
        {
            case ValidPoolName valid when options.Pool is not null && (options.Pool.Trim().StartsWith('_') || valid.Name == DefaultPoolAlias):
                // '_default' is the default pool's folder, but as a pool name it normalises to the ordinary pool 'default':
                // never let either spelling silently address a different pool than the admin meant.
                error.WriteLine($"Refused: '{options.Pool}' would address the ordinary pool '{valid.Name}', not the default pool.");
                error.WriteLine($"The default pool ({PoolNames.DefaultFolder}) is selected by omitting {PoolFlag}. Pool names can't start with '_' or be 'default'.");
                return ExitUsage;
            case ValidPoolName valid:
                pool = valid.Name;
                break;
            case InvalidPoolName invalid:
                error.WriteLine($"'{options.Pool}' is not a valid pool name: {invalid.Reason}.");
                return ExitUsage;
            default:
                return ExitFailure;
        }

        var poolPath = VolumeFiles.PoolPath(root, pool);
        return options.Verb switch
        {
            Init => RunInit(pool, poolPath, context),
            ShowKey => RunShowKey(pool, poolPath, options.Force, context),
            _ => RunRotate(pool, poolPath, TimeSpan.FromMinutes(options.GraceMinutes), options.Force, context),
        };
    }

    private static int RunInit(string pool, string poolPath, AuthCommandContext context)
    {
        if (!Directory.Exists(poolPath))
        {
            try
            {
                context.FolderCreator.Create(poolPath);
                context.Log.Information("Created pool folder {PoolFolder} for pool {Pool} ('auth init' on {Host})", poolPath, pool, context.HostName);
                context.Output.WriteLine($"Created pool folder {poolPath}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context.Error.WriteLine($"Cannot create the pool folder '{poolPath}': {ex.Message}");
                return ExitFailure;
            }
        }

        switch (PoolKeyFiles.Create(poolPath, context.TimeProvider.GetUtcNow()).Value)
        {
            case PoolKeyFound { Created: true, Key: var key }:
                var path = PoolKeyFiles.PathFor(poolPath);
                context.Log.Information("Created the key file {Path} for pool {Pool} ('auth init' on {Host})", path, pool, context.HostName);
                context.Output.WriteLine($"Pool {pool}: key created {Format(key.AuthKeyCreatedUtc)}.");
                CheckAcl(path, pool, context);
                context.Output.WriteLine($"Run 'HyperVolume.Agent.exe auth show-key{PoolArgument(pool)}' to put it into the cluster's Secret.");
                return ExitSuccess;
            case PoolKeyFound { Key: var key }:
                context.Output.WriteLine($"Pool {pool} already has a key (created {Format(key.AuthKeyCreatedUtc)}); nothing changed.");
                return ExitSuccess;
            case PoolKeyUnreadable unreadable:
                context.Error.WriteLine($"Pool {pool}: the existing key file is unreadable ({unreadable.Reason}). Nothing changed: it is never replaced automatically.");
                WriteUnreadableAdvice(context.Error);
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.WriteLine($"Pool {pool}: {busy.Reason}. Nothing changed; try again.");
                return ExitFailure;
            case PoolKeyWriteFailed writeFailed:
                context.Error.WriteLine($"Pool {pool}: the key file could not be written ({writeFailed.Reason}). Nothing changed. Fix the cause (free space, the pool folder's permissions) and try again.");
                return ExitFailure;
            default:
                context.Error.WriteLine($"Pool {pool}: the pool folder '{poolPath}' is missing.");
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
                };
                if (untrusted is not null && !force)
                {
                    context.Error.WriteLine($"Refused: pool {pool}'s key file {untrusted}. The agent doesn't trust this key (someone could have planted it) and refuses the pool's requests, so putting it into the Secret wouldn't help.");
                    context.Error.WriteLine(UntrustedKeyAdvice(pool));
                    context.Error.WriteLine($"To print it anyway, add {ForceFlag}.");
                    return ExitUsage;
                }

                // R2-009: disclosing a key leaves a trace (pool, host, user; never the key).
                if (untrusted is not null)
                {
                    context.Log.Warning("Key of pool {Pool} shown by 'auth show-key {Force}' on {Host} by {User}, although its key file {Reason} and the agent doesn't trust it",
                        pool, ForceFlag, context.HostName, context.User, untrusted);
                    context.Error.WriteLine($"WARNING: pool {pool}'s key file {untrusted}. The agent does NOT trust this key and refuses the pool's requests; it may be known to someone else. Don't put it into the Secret: {UntrustedKeyAdvice(pool)}");
                }
                else
                {
                    context.Log.Information("Key of pool {Pool} shown by 'auth show-key' on {Host} by {User}", pool, context.HostName, context.User);
                    if (acl?.Value is PoolKeyAclTooOpen open)
                    {
                        // Used by the agent, but readable by others: it may be known already.
                        context.Error.WriteLine($"WARNING: pool {pool}'s key file is readable by {string.Join(", ", open.Principals)}, so this key may be known to someone else. {UntrustedKeyAdvice(pool)}");
                    }
                }

                var output = context.Output;
                output.WriteLine($"Pool:     {pool}");
                output.WriteLine($"Key:      {key.AuthKey}");
                output.WriteLine($"Created:  {Format(key.AuthKeyCreatedUtc)}");
                WriteSecretExample(output);
                return ExitSuccess;
            case PoolKeyMissing:
                context.Error.WriteLine($"Pool {pool} has no key yet. Run 'HyperVolume.Agent.exe auth init{PoolArgument(pool)}'.");
                return ExitFailure;
            case PoolKeyUnreadable unreadable:
                context.Error.WriteLine($"Pool {pool}: the key file is unreadable ({unreadable.Reason}).");
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.WriteLine($"Pool {pool}: {busy.Reason}. Try again.");
                return ExitFailure;
            default:
                return ExitFailure;
        }
    }

    private static int RunRotate(string pool, string poolPath, TimeSpan grace, bool force, AuthCommandContext context)
    {
        var now = context.TimeProvider.GetUtcNow();
        if (grace > TimeSpan.Zero && UntrustedReason(PoolKeyFiles.PathFor(poolPath), context) is { } untrusted)
        {
            // R3-002: a grace period keeps the current key valid as the previous one. If others could have planted or
            // read it, that would keep a possibly known key working for the whole grace period.
            context.Error.WriteLine($"Refused: pool {pool}'s key file {untrusted}, so its current key may be known to someone else.");
            context.Error.WriteLine($"Rotating with a grace period would keep that key valid for {grace.TotalMinutes.ToString(CultureInfo.InvariantCulture)} more minutes as the previous key.");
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
                context.Error.WriteLine($"Refused: pool {pool}'s previous key is still accepted until {Format(inGrace.PreviousExpiresUtc)} (grace period of the last rotation).");
                context.Error.WriteLine($"Rotating again now would drop it at once, and nodes whose Secret still has it would be refused. Wait until then, or add {ForceFlag}.");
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
                    output.WriteLine($"{ForceFlag}: the older key that was in its grace period until {Format(cutShort)} is no longer accepted.");
                }

                output.WriteLine($"Pool {pool}: new key created {Format(key.AuthKeyCreatedUtc)}.");
                output.WriteLine(grace > TimeSpan.Zero
                    ? $"The previous key is accepted until {Format(now + grace)} ({grace.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes); update the cluster's Secret before then."
                    : "The previous key is no longer accepted; update the cluster's Secret now.");
                output.WriteLine($"Key:      {key.AuthKey}");
                WriteSecretExample(output, replace: true);
                CheckAcl(PoolKeyFiles.PathFor(poolPath), pool, context);
                return ExitSuccess;
            case PoolKeyMissing:
                context.Error.WriteLine($"Pool {pool} has no key to rotate. Run 'HyperVolume.Agent.exe auth init{PoolArgument(pool)}'.");
                return ExitFailure;
            case PoolKeyUnreadable unreadable:
                context.Error.WriteLine($"Pool {pool}: the existing key file is unreadable ({unreadable.Reason}). Nothing changed.");
                WriteUnreadableAdvice(context.Error);
                return ExitFailure;
            case PoolKeyBusy busy:
                context.Error.WriteLine($"Pool {pool}: {busy.Reason}.");
                context.Error.WriteLine("The key was NOT rotated: the current key file is intact and the current key still works. Try again.");
                return ExitFailure;
            case PoolKeyWriteFailed writeFailed:
                context.Error.WriteLine($"Pool {pool}: the new key could not be written ({writeFailed.Reason}).");
                context.Error.WriteLine("The key was NOT rotated: the current key file is intact and the current key still works. Fix the cause (free space, the pool folder's permissions) and try again.");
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
            context.Output.WriteLine("No pool folders yet.");
            return ExitSuccess;
        }

        foreach (var pool in pools)
        {
            var poolPath = VolumeFiles.PoolPath(root, pool);
            var status = PoolKeyFiles.Read(poolPath).Value switch
            {
                PoolKeyFound { Key: var key } => $"key created {Format(key.AuthKeyCreatedUtc)}; "
                    + (key.PreviousInGrace(now) ? $"previous key in grace until {Format(key.PreviousAuthKeyExpiresUtc!.Value)}" : "no previous key in grace")
                    + "; " + DescribeAcl(PoolKeyFiles.PathFor(poolPath), context),
                PoolKeyMissing => "no key (created on first use, or run 'auth init')",
                PoolKeyUnreadable unreadable => $"UNREADABLE: {unreadable.Reason}",
                PoolKeyBusy busy => $"busy: {busy.Reason}",
                PoolKeyWriteFailed writeFailed => $"write failed: {writeFailed.Reason}",
                _ => "unknown",
            };
            context.Output.WriteLine($"{pool,-24} {status}; {DescribeFolderAcl(poolPath, context)}");
        }

        return ExitSuccess;
    }

    /// <summary>
    /// For a key file that really can't be parsed. Never "remove it": a missing key file in a pool in use means a new
    /// key, and every node of that cluster refused until its Secret is updated.
    /// </summary>
    private static void WriteUnreadableAdvice(TextWriter error) =>
        error.WriteLine("Check the agent log, then repair the file or restore it from a backup. Don't delete it: the pool's nodes would be refused until a new key is created and the cluster's Secret updated.");

    private static string DescribeAcl(string path, AuthCommandContext context) => context.Acl.Verify(path).Value switch
    {
        PoolKeyAclRestricted => "ACL ok",
        PoolKeyAclUnsafe @unsafe => $"ACL UNSAFE, key not trusted (requests refused): {string.Join(", ", @unsafe.Principals)}",
        PoolKeyAclTooOpen open => $"ACL TOO OPEN: {string.Join(", ", open.Principals)}",
        PoolKeyAclUnknown unknown => $"ACL unknown, key not trusted (requests refused): {unknown.Reason}",
        _ => "ACL unknown",
    };

    private static string DescribeFolderAcl(string poolPath, AuthCommandContext context) => context.Acl.VerifyFolder(poolPath).Value switch
    {
        PoolKeyAclRestricted => "folder ACL ok",
        PoolKeyAclTooOpen open => $"FOLDER ACL TOO OPEN (others can create or delete files): {string.Join(", ", open.Principals)}",
        PoolKeyAclUnknown unknown => $"folder ACL unknown: {unknown.Reason}",
        _ => "folder ACL unknown",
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
        switch (context.Acl.Verify(path).Value)
        {
            case PoolKeyAclUnsafe @unsafe:
                context.Log.Error("The key file {Path} of pool {Pool} can be changed, replaced, re-permissioned or is owned by {Principals}; the agent won't trust it.",
                    path, pool, string.Join(", ", @unsafe.Principals));
                context.Error.WriteLine($"ERROR: {path} can be modified or is owned by {string.Join(", ", @unsafe.Principals)}; the agent refuses this pool's requests until it is fixed. {UntrustedKeyAdvice(pool)}");
                break;
            case PoolKeyAclTooOpen open:
                context.Log.Error("The key file {Path} of pool {Pool} is accessible by {Principals}; only SYSTEM and Administrators should be able to read, change or own it.",
                    path, pool, string.Join(", ", open.Principals));
                context.Error.WriteLine($"WARNING: {path} is accessible by {string.Join(", ", open.Principals)}. {UntrustedKeyAdvice(pool)}");
                break;
            case PoolKeyAclUnknown unknown:
                context.Error.WriteLine($"Could not check the ACL of {path}: {unknown.Reason}. The agent refuses this pool's requests until it can. {UntrustedKeyAdvice(pool)}");
                break;
        }
    }

    /// <summary>The configured root, if it exists and has a readable marker; otherwise prints why and returns null.</summary>
    private static string? RequireRoot(AuthCommandContext context)
    {
        string root;
        switch (SettingsLoader.Load(context.SettingsPath).Value)
        {
            case SettingsLoaded { Settings.Agent.VhdRootOrNull: { } configured }:
                root = configured;
                break;
            case SettingsLoaded loaded:
                context.Error.WriteLine($"No VHDX root is configured in '{loaded.Path}'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.");
                return null;
            case SettingsInvalid invalid:
                context.Error.WriteLine($"Settings file '{invalid.Path}' is invalid: {string.Join(" ", invalid.Errors)}");
                return null;
            default:
                return null;
        }

        switch (StorageIds.Read(root).Value)
        {
            case StorageIdReady or StorageIdMissing:
                return root;
            case MarkerUnreadable unreadable:
                context.Error.WriteLine($"The VHDX root '{root}' is unavailable: its marker is unreadable ({unreadable.Reason}).");
                return null;
            default:
                context.Error.WriteLine($"The VHDX root '{root}' is unavailable: '{VhdRootMarker.PathFor(root)}' does not exist (offline or not configured).");
                return null;
        }
    }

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
        output.WriteLine("  1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):");
        output.WriteLine("       bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s \"$k\" > authKey; unset k)");
        output.WriteLine("       PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r \"${env:USERNAME}:F\" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k");
        var create = $"kubectl create secret generic {RequestAuthoriser.SecretName} -n <namespace> --from-file=authKey=./authKey";
        output.WriteLine($"  2. {(replace ? $"{create} --dry-run=client -o yaml | kubectl apply -f -" : create)}");
        output.WriteLine("  3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)");
    }

    private static string PoolArgument(string pool) => pool == PoolNames.DefaultFolder ? "" : $" {PoolFlag} {pool}";

    private static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("u", CultureInfo.InvariantCulture);

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine("Usage (--pool is optional; omit it for the default pool, never '--pool _default'):");
        writer.WriteLine("  HyperVolume.Agent.exe auth init [--pool <name>]                 Create the pool folder and its key if missing.");
        writer.WriteLine($"  HyperVolume.Agent.exe auth show-key [--pool <name>] [{ForceFlag}]   Print the pool's key and a kubectl example.");
        writer.WriteLine($"                                                                  Refused if the agent wouldn't trust the key (its ACL), unless {ForceFlag}.");
        writer.WriteLine($"  HyperVolume.Agent.exe auth rotate-key [--pool <name>] {ConfirmFlag} [{GraceFlag} {DefaultGraceMinutes}] [{ForceFlag}]");
        writer.WriteLine("                                                                  New key; the old one is accepted for the grace period.");
        writer.WriteLine($"                                                                  Refused while a previous key is still in grace, unless {ForceFlag}.");
        writer.WriteLine($"                                                                  Refused with a grace period while the key file's ACL isn't");
        writer.WriteLine($"                                                                  restricted: fix it, then use {GraceFlag} 0.");
        writer.WriteLine("  HyperVolume.Agent.exe auth list                                 Pools, key creation, grace periods, ACL check (never keys).");
    }
}
