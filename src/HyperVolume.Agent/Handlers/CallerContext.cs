namespace HyperVolume.Agent.Handlers;

/// <summary>
/// Who is calling. Built only from the accepted socket's remote endpoint, never from message content:
/// the VM ID is what Hyper-V reports for the partition on the other end of the socket.
/// </summary>
public sealed record CallerContext(Guid VmId);
