using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Hosting;

/// <summary>
/// Operations that run detached from the gRPC call that started them (design §7: a retried NodeStage joins the
/// running one, which must not die with the first call's cancellation). Shutdown waits for them, within the shutdown
/// timeout, after Kestrel has stopped accepting and drained in-flight calls.
/// </summary>
public sealed class DetachedOperations
{
    private readonly Lock _gate = new();
    private readonly HashSet<Task> _running = [];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _running.Count;
            }
        }
    }

    /// <summary>Tracks <paramref name="operation"/> until it completes (in any state) and returns it.</summary>
    public Task Track(Task operation)
    {
        lock (_gate)
        {
            _running.Add(operation);
        }

        operation.ContinueWith(
            completed =>
            {
                lock (_gate)
                {
                    _running.Remove(completed);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return operation;
    }

    /// <summary>Completes when nothing is tracked, including operations tracked while waiting.</summary>
    public async Task WhenIdleAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] snapshot;
            lock (_gate)
            {
                snapshot = [.. _running];
            }

            if (snapshot.Length == 0)
            {
                return;
            }

            await Task.WhenAll(snapshot).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>Waits for <see cref="DetachedOperations"/> once every hosted service (Kestrel included) has stopped.</summary>
public sealed class DetachedOperationsDrain(DetachedOperations operations, ILogger<DetachedOperationsDrain> logger) : IHostedLifecycleService
{
    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        var count = operations.Count;
        if (count == 0)
        {
            return;
        }

        logger.LogInformation("Waiting for {Count} detached operation(s) before exiting", count);
        try
        {
            await operations.WhenIdleAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Shutdown timeout reached with {Count} detached operation(s) still running", operations.Count);
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
