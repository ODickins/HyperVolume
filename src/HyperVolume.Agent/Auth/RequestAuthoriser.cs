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
/// before any file I/O → pool folder ensured and pool key file loaded, together and off the caller's thread
/// (<c>poolKeyUnavailable</c>; see <see cref="PoolKeyStore"/>: a recent load answers without any I/O) → constant-time
/// comparison (<c>unauthorized</c> <c>missingKey</c> / <c>invalidKey</c>). Every failing request gets its real reason, and
/// the right key is always accepted (no per-VM lockout: the VM ID is shared by every process on the node VM, AUTH-002);
/// connections are closed after repeated failures instead (<see cref="Sockets.ConnectionSession"/>). Failures are logged
/// at Warning at most once a minute per VM with a suppressed count. A key from one pool never authorises anything in
/// another. Never logs a key.
/// </summary>
public sealed class RequestAuthoriser(
    IVolumeInventory inventory,
    IVhdRootState vhdRoot,
    PoolFolders poolFolders,
    PoolKeyStore keys,
    TimeProvider timeProvider,
    ILogger<RequestAuthoriser> logger,
    LeaseHoldState? holdState = null)
{
    public const string SecretName = "hypervolume-auth";

    public const string StorageUnavailableMessage = "The Hyper-V host's storage for HyperVolume is unavailable right now; retry.";

    public const string NotInInventoryMessage = "The agent's inventory doesn't include this VM yet; retry shortly.";

    public const string HyperVUnavailableNotInInventoryMessage =
        "Hyper-V on this VM's host isn't answering, so the agent can't confirm this VM yet; retry shortly. An administrator should check the agent log on the Hyper-V host.";

    /// <summary>
    /// The <c>notReady</c> message for a caller the inventory doesn't include: while this host can't list its VMs, say
    /// so instead of "not yet". That is from the alarm on (<see cref="LeaseHoldState.HyperVUnavailableSince"/>), or as
    /// soon as the first listing after an agent start has failed and the holds were seeded from the lease files
    /// (<see cref="LeaseHolds.Seeded"/>; the alarm comes ~40 s later, seen on a real host 2026-12-04).
    /// </summary>
    public static string NotInInventory(LeaseHoldState? holdState) =>
        holdState is not null && (holdState.HyperVUnavailableSince is not null || holdState.Holds?.Seeded == true)
            ? HyperVUnavailableNotInInventoryMessage
            : NotInInventoryMessage;

    private readonly HashSet<(Guid VmId, string Pool, DateTimeOffset Expires)> _previousKeyLogged = [];
    private readonly Lock _lock = new();
    private readonly Handlers.VmLogThrottle _failureLog = new(timeProvider);

    public async Task<AuthorisationResult> AuthoriseAsync(AuthKey? presented, Guid callerVmId, CancellationToken cancellationToken)
    {
        var vm = inventory.Current?.Vms.GetValueOrDefault(callerVmId);
        PoolInfo pool;
        switch (vm?.Assignment.Value)
        {
            case null:
                return Error(ErrorCode.NotReady, NotInInventory(holdState));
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

        var now = timeProvider.GetUtcNow();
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

    private UnauthorizedResponse Fail(UnauthorizedReason reason, Guid vmId, string vmName, string pool)
    {
        if (_failureLog.ShouldLog(vmId, out var suppressed))
        {
            logger.LogWarning(
                "Refused a request from VM {VmName} ({VmId}) in pool {Pool}: {Reason}. Check that pool's {Secret} Secret in its Kubernetes cluster. {Suppressed} similar failure(s) from this VM were not logged.",
                vmName, vmId, pool, reason, SecretName, suppressed);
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
