namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Who is calling. Built only from the accepted socket's remote endpoint, never from message content:
/// the VM ID is what Hyper-V reports for the partition on the other end of the socket.
/// <see cref="AuthorisedPool"/> is the pool whose key the request carried (set by <see cref="RequestDispatcher"/> after
/// <see cref="Auth.RequestAuthoriser"/>); handlers refuse to act if the VM's pool has changed since (retry).
/// </summary>
public sealed record CallerContext(Guid VmId, string? AuthorisedPool = null)
{
    /// <summary>
    /// True only when the request was authorised for exactly <paramref name="pool"/>. Fails closed: a context that was
    /// never authorised (<see cref="AuthorisedPool"/> null) is authorised for nothing.
    /// </summary>
    public bool IsAuthorisedFor(string pool) => AuthorisedPool is not null && string.Equals(AuthorisedPool, pool, StringComparison.Ordinal);
}
