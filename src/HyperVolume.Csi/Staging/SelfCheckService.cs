using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Devices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>The startup self-check's result, for readiness (<c>/readyz</c> in M2 reads it; design §12).</summary>
public sealed class SelfCheckState
{
    private readonly Lock _gate = new();
    private SelfCheckResult? _result;

    /// <summary>Null until the check has run.</summary>
    public SelfCheckResult? Result
    {
        get
        {
            lock (_gate)
            {
                return _result;
            }
        }

        set
        {
            lock (_gate)
            {
                _result = value;
            }
        }
    }

    public bool Passed => Result?.Value is SelfCheckPassed;
}

/// <summary>
/// Node mode: runs <see cref="StartupSelfCheck"/> once at startup (design §3) and logs the outcome: Information when it
/// passes, an Error per problem when it doesn't. The driver keeps running either way (Probe stays process-only, §12);
/// the result is kept in <see cref="SelfCheckState"/> for <c>/readyz</c>, and a failure is a Node event.
/// </summary>
public sealed class SelfCheckService(
    StartupSelfCheck check, CsiOptions options, SelfCheckState state, ILogger<SelfCheckService> logger, NodeEvents? events = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var result = check.Run(options.KubeletDir);
        state.Result = result;
        switch (result.Value)
        {
            case SelfCheckPassed:
                logger.LogInformation("Startup self-check passed: {KubeletDir} is shared and kubelet's, /dev is the host's", options.KubeletDir);
                break;
            case SelfCheckFailed failed:
                foreach (var problem in failed.Problems)
                {
                    logger.LogError("Startup self-check: {Problem}", problem);
                }

                logger.LogError("Startup self-check failed with {Count} problem(s): volumes may fail to stage or publish until the DaemonSet is fixed", failed.Problems.Count);
                events?.Report(NodeEventReasons.SelfCheckFailed, "",
                    $"HyperVolume: the node plugin's startup self-check failed: {string.Join("; ", failed.Problems)}. Volumes may fail to stage or publish until the DaemonSet is fixed (kubelet dir, mount propagation, host /dev).");
                break;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
