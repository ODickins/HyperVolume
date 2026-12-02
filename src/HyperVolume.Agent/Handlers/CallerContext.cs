namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Who is calling. Built only from the accepted socket's remote endpoint, never from message content:
/// the VM ID is what Hyper-V reports for the partition on the other end of the socket.
/// <see cref="AuthorisedPool"/> is the pool whose key the request carried (set by <see cref="RequestDispatcher"/> after
/// <see cref="Auth.RequestAuthoriser"/>); handlers refuse to act if the VM's pool has changed since (retry).
/// </summary>
public sealed record CallerContext(Guid VmId, string? AuthorisedPool = null)
{
    /// <summary>False when the request was authorised for a different pool than <paramref name="pool"/>.</summary>
    public bool IsAuthorisedFor(string pool) => AuthorisedPool is null || string.Equals(AuthorisedPool, pool, StringComparison.Ordinal);
}
