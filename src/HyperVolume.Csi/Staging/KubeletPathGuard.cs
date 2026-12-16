using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Staging;

/// <summary>
/// Node mode: checks every staging and target path kubelet sends against <c>--kubelet-dir</c>
/// (<see cref="KubeletPathRules"/>) before NodeStage or NodePublish does anything, so a DaemonSet rendered for the wrong
/// kubelet root directory refuses at once (nothing attached) instead of attaching, failing the mount and detaching in a
/// loop (MicroK8s with the chart defaults, 2026-12-16). The first mismatch is kept for <c>/readyz</c> (it lasts until the
/// pod is replaced: only a DaemonSet change fixes it), logged at Error once and raised as a <c>KubeletDirMismatch</c>
/// Node event (throttled like every Node event).
/// </summary>
public sealed class KubeletPathGuard(string kubeletDir, ILogger<KubeletPathGuard> logger, NodeEvents? events = null)
{
    private readonly Lock _gate = new();
    private string? _mismatch;

    /// <summary>The first mismatch seen, or null.</summary>
    public string? Mismatch
    {
        get
        {
            lock (_gate)
            {
                return _mismatch;
            }
        }
    }

    /// <summary>Null when <paramref name="path"/> is under the kubelet directory; otherwise the refusal's reason.</summary>
    public string? Check(string field, string path)
    {
        if (KubeletPathRules.Check(kubeletDir, field, path).Value is not PathOutsideKubeletDir outside)
        {
            return null;
        }

        bool first;
        lock (_gate)
        {
            first = _mismatch is null;
            _mismatch ??= outside.Reason;
        }

        if (first)
        {
            logger.LogError("Kubelet directory mismatch: {Reason}", outside.Reason);
        }

        events?.Report(NodeEventReasons.KubeletDirMismatch, "", "HyperVolume: " + outside.Reason);
        return outside.Reason;
    }
}
