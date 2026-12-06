using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Ocfs2.Configuration;

/// <summary>The OCFS2 binary's modes (plan 07 D1, D11a). The existing driver's <c>CsiMode</c> is untouched.</summary>
public enum Ocfs2Mode
{
    /// <summary>DaemonSet on labelled nodes: Identity + Controller + Node and the o2cb manager; holds the agent key.</summary>
    Node,

    /// <summary>Key-less Deployment beside external-resizer (trivial mode).</summary>
    Resizer,

    /// <summary>One-shot: take this node out of the kernel cluster (runbook), then exit.</summary>
    Leave,
}

/// <summary>The cluster-record values Helm seeds the first creation with (fixed afterwards: the record wins).</summary>
public sealed record O2cbSeed(
    string ClusterName,
    int Port,
    int DeadThreshold,
    int IdleTimeoutMs,
    int KeepaliveDelayMs,
    int ReconnectDelayMs)
{
    public static O2cbSeed Default { get; } = new("hvocfs2", 7777, 61, 60000, 2000, 2000);
}

/// <summary>Validated settings of the OCFS2 binary.</summary>
public sealed record Ocfs2Options
{
    public const string DefaultEndpoint = "unix:///csi/csi.sock";
    public const string DefaultKubeletDir = "/var/lib/kubelet";
    public const int DefaultHttpPort = 9821;
    public static readonly TimeSpan DefaultShutdownTimeout = TimeSpan.FromSeconds(110);

    public required Ocfs2Mode Mode { get; init; }

    public string SocketPath { get; init; } = "/csi/csi.sock";

    public string? KeyFile { get; init; }

    public LogLevel LogLevel { get; init; } = LogLevel.Information;

    public uint AgentPort { get; init; } = 54810;

    public AgentClientOptions AgentClient { get; init; } = new();

    public string KubeletDir { get; init; } = DefaultKubeletDir;

    public string PluginDir { get; init; } = DefaultKubeletDir + "/plugins/" + Ocfs2Driver.Name;

    public TimeSpan ShutdownTimeout { get; init; } = DefaultShutdownTimeout;

    public string? NodeName { get; init; }

    public int HttpPort { get; init; } = DefaultHttpPort;

    /// <summary>Helm <c>ocfs2.maxVolumesPerNode</c>.</summary>
    public int MaxVolumesPerNode { get; init; } = 8;

    /// <summary>Helm <c>ocfs2.network.cidr</c>: the node's address inside it is its OCFS2 address; empty = <see cref="HostIp"/>.</summary>
    public string? NetworkCidr { get; init; }

    /// <summary><c>status.hostIP</c> from the downward API (env <c>HOST_IP</c>).</summary>
    public string? HostIp { get; init; }

    /// <summary>The release namespace (env <c>POD_NAMESPACE</c>): the per-node Leases live there.</summary>
    public string? Namespace { get; init; }

    public O2cbSeed Seed { get; init; } = O2cbSeed.Default;

    /// <summary>D17: Hyper-V may report no disk ID for a VHD Set; then warn semantics plus the recorded fsUuid.</summary>
    public DiskIdentityPolicy DiskIdentity { get; init; } = DiskIdentityPolicy.Warn;

    /// <summary>Host paths (tests point them at a scratch tree).</summary>
    public string HostRoot { get; init; } = "/proc/1/root";

    public string ConfigfsRoot { get; init; } = "/sys/kernel/config";

    public string SysfsRoot { get; init; } = "/sys";

    public string ProcRoot { get; init; } = "/proc";

    public string ClusterConfPath { get; init; } = "/etc/ocfs2/cluster.conf";

    public string DlmfsMount { get; init; } = "/dlm";

    public string NodeLockPath => Path.Combine(PluginDir, "locks", "ocfs2-node");
}

public sealed record Ocfs2OptionsInvalid(IReadOnlyList<string> Errors);

public union Ocfs2OptionsResult(Ocfs2Options, Ocfs2OptionsInvalid);

/// <summary>
/// Command line (<c>--name value</c> or <c>--name=value</c>) over environment variables <c>HYPERVOLUME_OCFS2_&lt;NAME&gt;</c>
/// (e.g. <c>HYPERVOLUME_OCFS2_MODE</c>), plus the downward-API fallbacks <c>NODE_NAME</c>, <c>HOST_IP</c> and
/// <c>POD_NAMESPACE</c>. Unknown switches, missing values and duplicates are errors; every error is reported at once.
/// </summary>
public static partial class Ocfs2OptionsLoader
{
    public const string EnvironmentPrefix = "HYPERVOLUME_OCFS2_";

    private static readonly string[] Names =
    [
        "mode", "endpoint", "key-file", "log-level", "agent-port", "agent-connections", "agent-timeout", "agent-volume-timeout",
        "kubelet-dir", "plugin-dir", "shutdown-timeout", "node-name", "http-port", "max-volumes", "network-cidr", "host-ip",
        "namespace", "cluster-name", "o2cb-port", "dead-threshold", "idle-timeout-ms", "keepalive-ms", "reconnect-ms", "disk-identity",
    ];

    public const string Usage =
        "Usage: HyperVolume.Csi.Ocfs2 --mode node|resizer|leave [--endpoint unix:///csi/csi.sock] [--key-file <path>] [--log-level Information] " +
        "[--agent-port 54810] [--agent-connections 2] [--agent-timeout 30] [--agent-volume-timeout 90] [--kubelet-dir /var/lib/kubelet] " +
        "[--plugin-dir <kubelet-dir>/plugins/ocfs2.hypervolume.io] [--shutdown-timeout 110] [--node-name <name>] [--http-port 9821] " +
        "[--max-volumes 8] [--network-cidr <a.b.c.d/n>] [--host-ip <ip>] [--namespace <ns>] [--cluster-name hvocfs2] [--o2cb-port 7777] " +
        "[--dead-threshold 61] [--idle-timeout-ms 60000] [--keepalive-ms 2000] [--reconnect-ms 2000] [--disk-identity off|warn|strict]";

    public static Ocfs2OptionsResult Load(IReadOnlyList<string> args, IEnumerable<KeyValuePair<string, string?>> environment)
    {
        var errors = new List<string>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var env = environment.ToList();
        foreach (var (key, value) in env)
        {
            if (key.StartsWith(EnvironmentPrefix, StringComparison.Ordinal) && value is not null)
            {
                var name = key[EnvironmentPrefix.Length..].ToLowerInvariant().Replace('_', '-');
                if (Names.Contains(name))
                {
                    values[name] = value;
                }
                else
                {
                    errors.Add($"unknown setting {key}");
                }
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                errors.Add($"unexpected argument '{arg}'");
                continue;
            }

            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? arg[2..equals] : arg[2..];
            if (!Names.Contains(name))
            {
                errors.Add($"unknown option --{name}");
                if (equals < 0 && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    i++;
                }

                continue;
            }

            string value;
            if (equals > 0)
            {
                value = arg[(equals + 1)..];
            }
            else if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                errors.Add($"--{name} needs a value");
                continue;
            }

            if (!seen.Add(name))
            {
                errors.Add($"--{name} is given more than once");
                continue;
            }

            values[name] = value;
        }

        string? Get(string name) => values.TryGetValue(name, out var v) ? v : null;
        int Int(string name, int fallback, int min, int max)
        {
            if (Get(name) is not { } text)
            {
                return fallback;
            }

            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            {
                errors.Add($"--{name} must be a whole number from {min} to {max} (got '{text}')");
                return fallback;
            }

            return n;
        }

        Ocfs2Mode? mode = null;
        switch (Get("mode"))
        {
            case null:
                errors.Add("--mode is required (node, resizer or leave)");
                break;
            case "node":
                mode = Ocfs2Mode.Node;
                break;
            case "resizer":
                mode = Ocfs2Mode.Resizer;
                break;
            case "leave":
                mode = Ocfs2Mode.Leave;
                break;
            case var other:
                errors.Add($"--mode must be node, resizer or leave (got '{other}')");
                break;
        }

        var endpoint = Get("endpoint") ?? Ocfs2Options.DefaultEndpoint;
        var socketPath = endpoint.StartsWith("unix://", StringComparison.Ordinal) ? endpoint["unix://".Length..] : endpoint;
        if (!socketPath.StartsWith('/'))
        {
            errors.Add($"--endpoint must be unix:///<absolute path> or an absolute path (got '{endpoint}')");
        }
        else if (Encoding.UTF8.GetByteCount(socketPath) > 107 - UnixSocketTakeover.BindSuffixLength)
        {
            errors.Add("--endpoint is too long for a Unix socket path");
        }

        var logLevel = LogLevel.Information;
        if (Get("log-level") is { } levelText && !Enum.TryParse(levelText, ignoreCase: true, out logLevel))
        {
            errors.Add($"--log-level must be Trace, Debug, Information, Warning, Error or Critical (got '{levelText}')");
        }

        var identity = DiskIdentityPolicy.Warn;
        switch (Get("disk-identity"))
        {
            case null or "warn":
                break;
            case "off":
                identity = DiskIdentityPolicy.Off;
                break;
            case "strict":
                identity = DiskIdentityPolicy.Strict;
                break;
            case var other:
                errors.Add($"--disk-identity must be off, warn or strict (got '{other}')");
                break;
        }

        var kubeletDir = (Get("kubelet-dir") ?? Ocfs2Options.DefaultKubeletDir).TrimEnd('/');
        var pluginDir = (Get("plugin-dir") ?? $"{kubeletDir}/plugins/{Ocfs2Driver.Name}").TrimEnd('/');
        foreach (var (name, path) in new[] { ("kubelet-dir", kubeletDir), ("plugin-dir", pluginDir) })
        {
            if (!path.StartsWith('/'))
            {
                errors.Add($"--{name} must be an absolute path");
            }
        }

        var keyFile = Get("key-file");
        if (mode is Ocfs2Mode.Node or Ocfs2Mode.Leave && string.IsNullOrEmpty(keyFile))
        {
            errors.Add("--key-file is required in node and leave mode (the hypervolume-auth Secret's file)");
        }

        var cidr = Get("network-cidr");
        if (!string.IsNullOrEmpty(cidr) && !IPNetwork.TryParse(cidr, out _))
        {
            errors.Add($"--network-cidr must be an IPv4 network such as 10.20.0.0/24 (got '{cidr}')");
        }
        else if (!string.IsNullOrEmpty(cidr) && IPNetwork.Parse(cidr).BaseAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            errors.Add("--network-cidr must be IPv4 (o2net is IPv4-only)");
        }

        var clusterName = Get("cluster-name") ?? O2cbSeed.Default.ClusterName;
        if (!ClusterName().IsMatch(clusterName))
        {
            errors.Add($"--cluster-name must be 1-16 letters or digits (got '{clusterName}')");
        }

        var idle = Int("idle-timeout-ms", O2cbSeed.Default.IdleTimeoutMs, 5000, 600000);
        var keepalive = Int("keepalive-ms", O2cbSeed.Default.KeepaliveDelayMs, 1000, 600000);
        if (keepalive >= idle)
        {
            errors.Add("--keepalive-ms must be below --idle-timeout-ms");
        }

        var seed = new O2cbSeed(
            clusterName,
            Int("o2cb-port", O2cbSeed.Default.Port, 1, 65535),
            Int("dead-threshold", O2cbSeed.Default.DeadThreshold, 3, 600),
            idle,
            keepalive,
            Int("reconnect-ms", O2cbSeed.Default.ReconnectDelayMs, 1000, 600000));

        var options = new Ocfs2Options
        {
            Mode = mode ?? Ocfs2Mode.Node,
            SocketPath = socketPath,
            KeyFile = keyFile,
            LogLevel = logLevel,
            AgentPort = (uint)Int("agent-port", 54810, 1, int.MaxValue),
            AgentClient = new AgentClientOptions
            {
                MaxConnections = Int("agent-connections", 2, 1, AgentClientOptions.MaxPoolSize),
                RequestTimeout = TimeSpan.FromSeconds(Int("agent-timeout", 30, 1, 115)),
                VolumeOperationTimeout = TimeSpan.FromSeconds(Int("agent-volume-timeout", 90, 1, 115)),
            },
            KubeletDir = kubeletDir,
            PluginDir = pluginDir,
            ShutdownTimeout = TimeSpan.FromSeconds(Int("shutdown-timeout", 110, 1, 3600)),
            NodeName = Get("node-name") ?? env.LastOrDefault(e => e.Key == "NODE_NAME").Value,
            HttpPort = Int("http-port", Ocfs2Options.DefaultHttpPort, 0, 65535),
            MaxVolumesPerNode = Int("max-volumes", 8, 1, 64),
            NetworkCidr = string.IsNullOrEmpty(cidr) ? null : cidr,
            HostIp = Get("host-ip") ?? env.LastOrDefault(e => e.Key == "HOST_IP").Value,
            Namespace = Get("namespace") ?? env.LastOrDefault(e => e.Key == "POD_NAMESPACE").Value,
            Seed = seed,
            DiskIdentity = identity,
        };

        return errors.Count > 0 ? new Ocfs2OptionsInvalid(errors) : options;
    }

    [GeneratedRegex("^[A-Za-z0-9]{1,16}$")]
    private static partial Regex ClusterName();
}
