using HyperVolume.Csi.Agent;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Configuration;

/// <summary>Validated driver settings. Built only by <see cref="CsiOptionsLoader"/>.</summary>
public sealed record CsiOptions
{
    public const uint DefaultAgentPort = 54810;
    public const string DefaultEndpoint = "unix:///csi/csi.sock";
    public const string DefaultKubeletDir = "/var/lib/kubelet";
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(110);

    public required CsiMode Mode { get; init; }

    /// <summary>Absolute path of the Unix socket the gRPC server listens on.</summary>
    public required string SocketPath { get; init; }

    /// <summary>
    /// Path of the mounted Secret's <c>authKey</c> file (node mode only; always null in resizer mode). Only the path is
    /// held here: the key is read per request by later stages and never logged.
    /// </summary>
    public string? KeyFile { get; init; }

    /// <summary>A key file was given in resizer mode and ignored (logged at startup).</summary>
    public bool KeyFileIgnored { get; init; }

    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    /// <summary>The agent's vsock port on the host (CID 2).</summary>
    public uint AgentPort { get; init; } = DefaultAgentPort;

    public string KubeletDir { get; init; } = DefaultKubeletDir;

    /// <summary>The driver's own host directory (socket, locks). Defaults to <c>&lt;kubeletDir&gt;/plugins/csi.hypervolume.io</c>.</summary>
    public required string PluginDir { get; init; }

    /// <summary>Agent connection pool and request timeouts (node mode; <c>--agent-connections</c>, <c>--agent-timeout</c>, <c>--agent-volume-timeout</c>).</summary>
    public AgentClientOptions AgentClient { get; init; } = new();

    /// <summary>How long SIGTERM waits for in-flight calls and detached operations (under the pod's 120 s grace period).</summary>
    public TimeSpan ShutdownTimeout { get; init; } = DefaultShutdownTimeout;

    /// <summary>
    /// NodeStage's disk identity check (<c>--disk-identity off|warn|strict</c>, default <c>strict</c>: the guest-side
    /// encoding was verified on a real host on 2026-12-03; <see cref="Rules.DiskIdentityRules"/>).
    /// </summary>
    public Rules.DiskIdentityPolicy DiskIdentity { get; init; } = DefaultDiskIdentity;

    /// <summary>The default <see cref="DiskIdentity"/>, shared with the loader.</summary>
    public const Rules.DiskIdentityPolicy DefaultDiskIdentity = Rules.DiskIdentityPolicy.Strict;

    /// <summary>SCSI slots kept back from <c>max_volumes_per_node</c> (<c>--max-volumes-headroom</c>, 0–64, default 1; chart <c>maxVolumesHeadroom</c>).</summary>
    public int MaxVolumesHeadroom { get; init; } = Rules.NodeInfoRules.DefaultHeadroom;

    /// <summary>
    /// The Kubernetes node name (<c>--node-name</c>, else the <c>NODE_NAME</c> environment variable the DaemonSet sets
    /// from the downward API): the orphan check reads this Node's <c>status.volumesInUse</c>. Null → orphan check disabled.
    /// </summary>
    public string? NodeName { get; init; }

    public const int DefaultHttpPort = 9811;

    /// <summary>The <c>/readyz</c> and <c>/metrics</c> port on the pod's network (<c>--http-port</c>, default 9811; 0 = off).</summary>
    public int HttpPort { get; init; } = DefaultHttpPort;
}
