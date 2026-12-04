using HyperVolume.Protocol;

namespace HyperVolume.Csi.FakeAgent;

/// <summary>What happens to a request a fault rule matches.</summary>
public abstract record FakeFault
{
    /// <summary>Hold the reply for this long (on the fake's clock), then send it.</summary>
    public sealed record Delay(TimeSpan By) : FakeFault;

    /// <summary>Close the connection without replying (a reset or an agent restart, seen from the guest).</summary>
    public sealed record Drop : FakeFault;

    /// <summary>Never reply; the connection stays open until the client or the test closes it.</summary>
    public sealed record NeverReply : FakeFault;

    /// <summary>Reply with this error instead of handling the request (after the key check, if it passed).</summary>
    public sealed record Fail(ErrorCode Code) : FakeFault;

    /// <summary>Reply <c>unauthorized</c> with this reason instead of handling the request.</summary>
    public sealed record Unauthorized(UnauthorizedReason Reason) : FakeFault;
}

/// <summary>
/// Fault injection, one rule at a time in order: the first rule matching a request's type (null matches any but
/// <c>ping</c>) is applied and used up. Thread-safe.
/// </summary>
public sealed class FakeAgentFaults
{
    private readonly Lock _gate = new();
    private readonly List<(string? Type, FakeFault Fault)> _rules = [];

    public void Add(string? requestType, FakeFault fault)
    {
        lock (_gate)
        {
            _rules.Add((requestType, fault));
        }
    }

    public void DelayNextReply(string? requestType, TimeSpan by) => Add(requestType, new FakeFault.Delay(by));

    public void DropNext(string? requestType) => Add(requestType, new FakeFault.Drop());

    public void NeverReplyNext(string? requestType) => Add(requestType, new FakeFault.NeverReply());

    public void FailNextWith(string? requestType, ErrorCode code) => Add(requestType, new FakeFault.Fail(code));

    public void Clear()
    {
        lock (_gate)
        {
            _rules.Clear();
        }
    }

    public int Pending
    {
        get
        {
            lock (_gate)
            {
                return _rules.Count;
            }
        }
    }

    internal FakeFault? Take(string requestType)
    {
        lock (_gate)
        {
            var index = _rules.FindIndex(r => r.Type == requestType || (r.Type is null && requestType != PingRequest.TypeName));
            if (index < 0)
            {
                return null;
            }

            var fault = _rules[index].Fault;
            _rules.RemoveAt(index);
            return fault;
        }
    }
}
