using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>What a CSI RPC answers: a gRPC status code and its message (<see cref="StatusCode.OK"/> = success).</summary>
public sealed record CsiStatus(StatusCode Code, string Message)
{
    public static CsiStatus Ok { get; } = new(StatusCode.OK, "");

    public bool IsOk => Code == StatusCode.OK;

    /// <summary>
    /// Whether kubelet treats this code as final for NodeStage ("not staged", so it never calls NodeUnstage). The codes
    /// kubelet treats as uncertain are Canceled, DeadlineExceeded, Unavailable, ResourceExhausted and Aborted.
    /// </summary>
    public static bool IsFinalInKubelet(StatusCode code) => code is not (StatusCode.OK or StatusCode.Cancelled
        or StatusCode.DeadlineExceeded or StatusCode.Unavailable or StatusCode.ResourceExhausted or StatusCode.Aborted);
}
