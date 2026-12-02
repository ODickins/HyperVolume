using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Auth;

/// <summary>The request carries the caller's pool's key (current, or previous during its grace period).</summary>
public sealed record Authorised(PoolInfo Pool);

/// <summary>
/// The second factor of every request except <c>ping</c>. VM identity (from the socket) decides the pool; the request
/// must carry <b>that</b> pool's key. In order:
/// caller's pool from the inventory (<c>notReady</c> if unknown; a refused VM gets the existing refusal) →
/// VHDX root available (<c>vhdRootUnavailable</c>, never <c>unauthorized</c>; in memory) → no key: <c>missingKey</c>
/// before any file I/O → pool folder ensured and pool key file loaded, together and off the caller's thread (<c>poolKeyUnavailable</c>; for a rate-limited VM a key
/// the recent cached copy rejects gets <c>rateLimited</c> without a cause and a throttled background refresh, with no
/// I/O on the request) → constant-time comparison (<c>unauthorized</c> <c>missingKey</c> / <c>invalidKey</c>, or
/// <c>rateLimited</c> while the VM is throttled). The right key is accepted even while the VM is throttled: the limit
/// applies to failing requests only. A key from one pool never authorises anything in another. Never logs a key.
/// </summary>
public sealed class RequestAuthoriser(
    IVolumeInventory inventory,
    IVhdRootState vhdRoot,
    PoolFolders poolFolders,
    PoolKeyStore keys,
    AuthFailureTracker failures,
    TimeProvider timeProvider,
    ILogger<RequestAuthoriser> logger)
{
    public const string SecretName = "hypervolume-auth";

    public const string RateLimitedMessage = "Too many failed authorisations from this VM; requests without a valid authKey are refused for a minute.";

    public const string StorageUnavailableMessage = "The Hyper-V host's storage for HyperVolume is unavailable right now; retry.";

    private readonly HashSet<(Guid VmId, string Pool, DateTimeOffset Expires)> _previousKeyLogged = [];
    private readonly Lock _lock = new();

    public async Task<AuthorisationResult> AuthoriseAsync(AuthKey? presented, Guid callerVmId, CancellationToken cancellationToken)
    {
        var vm = inventory.Current?.Vms.GetValueOrDefault(callerVmId);
        PoolInfo pool;
        switch (vm?.Assignment.Value)
        {
            case null:
                return Error(ErrorCode.NotReady, "The agent's inventory doesn't include this VM yet; retry shortly.");
            case PoolRefused refused:
                return refused;
            case PoolAssigned assigned:
                pool = assigned.Pool;
                break;
            default:
                return Error(ErrorCode.InternalError, "Unexpected pool assignment.");
        }

        // Answered before the key is checked, so the messages here are generic (no root path, no pool or folder detail);
        // the codes stay, because they are retryable and the CSI needs them.
        if (vhdRoot.RequireAvailable().Value is VhdRootUnavailable)
        {
            return Error(ErrorCode.VhdRootUnavailable, StorageUnavailableMessage);
        }

        // R2-006: no key → nothing to compare, so no file I/O at all (a keyless loop must not drive CSV metadata traffic).
        if (presented is null || string.IsNullOrEmpty(presented.Value))
        {
            return Fail(UnauthorizedReason.MissingKey, callerVmId, vm.VmName, pool.Name);
        }

        var now = timeProvider.GetUtcNow();
        if (failures.IsRateLimited(callerVmId) && poolFolders.PathFor(pool) is { } knownPath
            && keys.TryGetFresh(knownPath) is { Value: PoolKeyFound { Key: var cachedKey } }
            && !Accepts(cachedKey, presented.Value, now))
        {
            // R2-006: a rate-limited VM's failing request is answered from the cached key (at most RefreshInterval old),
            // without touching the file, so its failures cost no I/O. A key the cache accepts is still verified against
            // the file below, so a stale cache never accepts a key the file no longer does.
            // R3-004: the cache may predate a rotation, so its "no" may be wrong for a correct new key. The reply is
            // rateLimited without a cause (true: the VM is throttled; it says nothing about the key it can't vouch for),
            // and the file is refreshed in the background (single-flight, throttled) so the next request sees it.
            keys.RefreshInBackground(knownPath, pool.Name);
            failures.RecordFailure(callerVmId, vm.VmName, pool.Name, UnauthorizedReason.InvalidKey);
            return Unauthorized(UnauthorizedReason.RateLimited, RateLimitedMessage);
        }

        // R3-006: the pool folder check (and its creation, with the key, on first use) runs inside the key file's shared
        // load: off this thread, single-flight per pool and under the load timeout. No file-system call happens here.
        if (poolFolders.PathFor(pool) is not { } poolPath)
        {
            return Error(ErrorCode.VhdRootUnavailable, StorageUnavailableMessage);
        }

        PoolKey key;
        switch ((await keys.GetAsync(poolPath, pool.Name, () => poolFolders.Ensure(pool), cancellationToken).ConfigureAwait(false)).Value)
        {
            case PoolKeyFound found:
                key = found.Key;
                break;
            case PoolKeyFolderUnavailable:
                return Error(ErrorCode.VhdRootUnavailable, StorageUnavailableMessage);
            default:
                return PoolKeyUnavailable();
        }

        if (KeyComparer.Matches(presented.Value, key.AuthKey))
        {
            return new Authorised(pool);
        }

        if (key.PreviousInGrace(now) && KeyComparer.Matches(presented.Value, key.PreviousAuthKey))
        {
            LogPreviousKeyUse(callerVmId, vm.VmName, pool.Name, key.PreviousAuthKeyExpiresUtc!.Value);
            return new Authorised(pool);
        }

        return Fail(UnauthorizedReason.InvalidKey, callerVmId, vm.VmName, pool.Name);
    }

    private static bool Accepts(PoolKey key, string presented, DateTimeOffset now) =>
        KeyComparer.Matches(presented, key.AuthKey) || (key.PreviousInGrace(now) && KeyComparer.Matches(presented, key.PreviousAuthKey));

    private UnauthorizedResponse Fail(UnauthorizedReason reason, Guid vmId, string vmName, string pool)
    {
        if (failures.RecordFailure(vmId, vmName, pool, reason))
        {
            // R2-008: the reason stays rateLimited (the CSI backs off), and the cause says what was wrong with this request.
            return Unauthorized(UnauthorizedReason.RateLimited, RateLimitedMessage) with { Cause = reason };
        }

        return Unauthorized(reason, reason == UnauthorizedReason.MissingKey
            ? $"The request has no authKey. Send this node's pool key from the Kubernetes Secret '{SecretName}' (key authKey)."
            : $"The authKey is not valid for this node. Check the Kubernetes Secret '{SecretName}' (key authKey) of this node's cluster against 'HyperVolume.Agent.exe auth show-key' on the Hyper-V host.");
    }

    private void LogPreviousKeyUse(Guid vmId, string vmName, string pool, DateTimeOffset expires)
    {
        lock (_lock)
        {
            var now = timeProvider.GetUtcNow();
            _previousKeyLogged.RemoveWhere(e => e.Expires <= now);
            if (!_previousKeyLogged.Add((vmId, pool, expires)))
            {
                return;
            }
        }

        logger.LogInformation(
            "VM {VmName} ({VmId}) in pool {Pool} authenticated with the pool's previous key, accepted until {Expires:u}. Update the {Secret} Secret its CSI pods use.",
            vmName, vmId, pool, expires, SecretName);
    }

    private static ErrorResponse PoolKeyUnavailable() => Error(ErrorCode.PoolKeyUnavailable,
        "This VM's pool key can't be read on the Hyper-V host right now; retry. If it persists, an administrator must check the agent log.");

    private static UnauthorizedResponse Unauthorized(UnauthorizedReason reason, string message) => new() { Reason = reason, Message = message };

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}

public union AuthorisationResult(Authorised, PoolRefused, ErrorResponse, UnauthorizedResponse);
