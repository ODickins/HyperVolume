using HyperVolume.Agent.Configuration;

namespace HyperVolume.Agent.Storage;

/// <summary>
/// Checks the VHDX root at startup and every <see cref="AgentOptions.RootPollIntervalSeconds"/>.
/// Logs one startup line and then only transitions, so a long outage does not flood the log.
/// </summary>
public sealed class VhdRootMonitor(
    AgentOptions options,
    IVhdRootProbe probe,
    TimeProvider timeProvider,
    ILogger<VhdRootMonitor> logger) : BackgroundService, IVhdRootState
{
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    private sealed record Snapshot(VhdRootCheck Check, DateTimeOffset? CheckedAt);

    private volatile Snapshot _snapshot = new(new VhdRootUnavailable(options.VhdRootOrNull, "not checked yet"), null);
    private readonly TaskCompletionSource _firstChecked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<VhdRootCheck>? _pendingProbe;

    public Task WhenFirstChecked => _firstChecked.Task;

    public string? Path => options.VhdRootOrNull;

    public VhdRootCheck Current => _snapshot.Check;

    public bool IsAvailable => Current.Value is VhdRootReady;

    public DateTimeOffset? LastChecked => _snapshot.CheckedAt;

    public VhdRootCheck RequireAvailable() => Current;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await CheckAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.RootPollIntervalSeconds), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Runs one check and logs if availability changed. Never throws except on cancellation.</summary>
    internal async Task CheckAsync(CancellationToken cancellationToken)
    {
        var result = Path is { } root
            ? await ProbeWithTimeoutAsync(root, cancellationToken).ConfigureAwait(false)
            : new VhdRootUnavailable(null, "Agent:VhdRoot is not configured in agent.json");

        var previous = _snapshot;
        _snapshot = new Snapshot(result, timeProvider.GetUtcNow());
        LogIfChanged(previous, result);
        _firstChecked.TrySetResult();
    }

    private async Task<VhdRootCheck> ProbeWithTimeoutAsync(string root, CancellationToken cancellationToken)
    {
        // A probe stuck on hung storage is awaited again on the next check rather than starting another.
        _pendingProbe ??= Task.Run(() => probe.Probe(root), CancellationToken.None);
        try
        {
            var result = await _pendingProbe.WaitAsync(ProbeTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
            _pendingProbe = null;
            return result;
        }
        catch (TimeoutException)
        {
            return new VhdRootUnavailable(root, $"checking the folder did not finish within {ProbeTimeout.TotalSeconds:0} s (storage may be hung)");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pendingProbe = null;
            return new VhdRootUnavailable(root, $"checking the folder failed: {ex.Message}");
        }
    }

    private void LogIfChanged(Snapshot previous, VhdRootCheck current)
    {
        var isFirst = previous.CheckedAt is null;
        var wasAvailable = previous.Check.Value is VhdRootReady;

        switch (current)
        {
            case VhdRootReady ready when isFirst:
                logger.LogInformation("VHDX root {VhdRoot} is available", ready.Path);
                break;
            case VhdRootUnavailable unavailable when isFirst:
                logger.LogWarning("VHDX root {VhdRoot} is unavailable at startup: {Reason}", unavailable.Path, unavailable.Reason);
                break;
            case VhdRootReady ready when !wasAvailable:
                logger.LogInformation("VHDX root {VhdRoot} is available again", ready.Path);
                break;
            case VhdRootUnavailable unavailable when wasAvailable:
                logger.LogWarning("VHDX root {VhdRoot} became unavailable: {Reason}", unavailable.Path, unavailable.Reason);
                break;
        }
    }
}
