using System.Diagnostics;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace HyperVolume.Agent.HyperV;

/// <summary>
/// One Hyper-V call's CIM session with its limits (plan 06 B; owner decision D2): every operation on it (queries,
/// <c>GetInstance</c>, <c>InvokeMethod</c>) carries the same <see cref="CimOperationOptions"/>, whose <c>Timeout</c>
/// (<c>Agent:HyperVTimeoutSeconds</c>) bounds each operation, and the caller's token. Waiting for a Hyper-V job is not
/// one operation: it has its own cap, <see cref="JobWait"/> = max(2 min, the timeout), as before plan 06. Same method
/// shapes as <see cref="CimSession"/>, so the query code reads as before; queries are read in full inside the call, so
/// an enumeration is timed like the rest.
/// </summary>
internal sealed class CimCalls : IDisposable
{
    private readonly CimSession _session;
    private readonly CimOperationOptions _options;
    private readonly CancellationToken _caller;

    public CimCalls(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Timeout = timeout;
        JobWait = GuardedHyperVHost.JobWaitFor(timeout);
        _caller = cancellationToken;
        _options = CreateOptions(timeout, cancellationToken);
        _session = CimSession.Create(null);
    }

    /// <summary>Each CIM operation's limit.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>The longest a call waits for a Hyper-V job to finish.</summary>
    public TimeSpan JobWait { get; }

    /// <summary>The caller's token (cancelled when the guard gives up on the call, or the service stops).</summary>
    public CancellationToken Token => _caller;

    /// <summary>
    /// An operation ran out of time: MI reports an operation timeout as a generic failure, so the failing operation's
    /// elapsed time decides; or the guard cancelled the call.
    /// </summary>
    public bool TimedOut { get; private set; }

    /// <summary>The options every operation of one call carries: <paramref name="timeout"/> and <paramref name="token"/>.</summary>
    internal static CimOperationOptions CreateOptions(TimeSpan timeout, CancellationToken token) => new()
    {
        Timeout = timeout,
        CancellationToken = token,
    };

    public IEnumerable<CimInstance> QueryInstances(string namespaceName, string queryDialect, string queryExpression) =>
        Timed(() => _session.QueryInstances(namespaceName, queryDialect, queryExpression, _options).ToList());

    public CimInstance GetInstance(string namespaceName, CimInstance instanceId) =>
        Timed(() => _session.GetInstance(namespaceName, instanceId, _options));

    public CimMethodResult InvokeMethod(string namespaceName, CimInstance instance, string methodName, CimMethodParametersCollection methodParameters) =>
        Timed(() => _session.InvokeMethod(namespaceName, instance, methodName, methodParameters, _options));

    /// <summary>A job wait ran past <see cref="JobWait"/>: the job may still complete, so it is a timeout, never a failure.</summary>
    public void JobTimedOut() => TimedOut = true;

    private T Timed<T>(Func<T> operation)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            return operation();
        }
        catch (Exception ex) when (ex is CimException or OperationCanceledException)
        {
            if (Stopwatch.GetElapsedTime(started) >= Timeout || _caller.IsCancellationRequested)
            {
                TimedOut = true;
            }

            throw;
        }
    }

    public void Dispose()
    {
        _session.Dispose();
        _options.Dispose();
    }
}
