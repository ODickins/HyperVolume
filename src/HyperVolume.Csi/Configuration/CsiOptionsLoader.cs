using System.Globalization;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Configuration;

/// <summary>Every problem found in the settings, so one run reports them all.</summary>
public sealed record CsiOptionsInvalid(IReadOnlyList<string> Errors);

public union CsiOptionsResult(CsiOptions, CsiOptionsInvalid);

/// <summary>
/// Builds <see cref="CsiOptions"/> from, lowest precedence first: an optional JSON file (<c>--config</c>), environment
/// variables prefixed <c>HYPERVOLUME_CSI_</c> (e.g. <c>HYPERVOLUME_CSI_MODE</c>), and the command line. Unknown
/// switches and settings are errors, so a typo never silently falls back to a default.
/// </summary>
public static class CsiOptionsLoader
{
    public const string EnvironmentPrefix = "HYPERVOLUME_CSI_";

    /// <summary>
    /// Unix <c>sun_path</c> is 108 bytes including the terminating NUL, and Kestrel binds a sibling path with a
    /// <see cref="Hosting.UnixSocketTakeover.BindSuffixLength"/>-byte suffix before renaming it into place.
    /// </summary>
    public const int MaxSocketPathBytes = 107 - Hosting.UnixSocketTakeover.BindSuffixLength;

    private const int MaxShutdownTimeoutSeconds = 3600;

    /// <summary>Agent timeouts stay under the sidecars' 120 s and kubelet's ~2 minute call timeouts.</summary>
    private const int MaxAgentTimeoutSeconds = 115;

    private static readonly IReadOnlyDictionary<string, string> Switches = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["--mode"] = "Mode",
        ["--endpoint"] = "Endpoint",
        ["--key-file"] = "KeyFile",
        ["--log-level"] = "LogLevel",
        ["--agent-port"] = "AgentPort",
        ["--agent-connections"] = "AgentConnections",
        ["--agent-timeout"] = "AgentTimeoutSeconds",
        ["--agent-volume-timeout"] = "AgentVolumeTimeoutSeconds",
        ["--kubelet-dir"] = "KubeletDir",
        ["--plugin-dir"] = "PluginDir",
        ["--shutdown-timeout"] = "ShutdownTimeoutSeconds",
        ["--disk-identity"] = "DiskIdentity",
        ["--max-volumes-headroom"] = "MaxVolumesHeadroom",
        ["--node-name"] = "NodeName",
        ["--http-port"] = "HttpPort",
        ["--config"] = "Config",
    };

    private static readonly HashSet<string> Keys = new(Switches.Values, StringComparer.OrdinalIgnoreCase);

    public const string Usage =
        "Usage: HyperVolume.Csi --mode node|resizer [--endpoint unix:///csi/csi.sock] [--key-file <path>] " +
        "[--log-level Information] [--agent-port 54810] [--agent-connections 2] [--agent-timeout 30] [--agent-volume-timeout 90] " +
        "[--kubelet-dir /var/lib/kubelet] [--plugin-dir <path>] " +
        "[--shutdown-timeout <seconds>] [--disk-identity off|warn|strict] [--max-volumes-headroom 1] [--node-name <name>] [--http-port 9811] [--config <settings.json>]";

    public static CsiOptionsResult Load(IReadOnlyList<string> args, IEnumerable<KeyValuePair<string, string?>> environment)
    {
        var errors = new List<string>();
        var commandLine = ParseArguments(args, errors);
        environment = environment.ToList();

        // The downward API's NODE_NAME (unprefixed, as Kubernetes manifests conventionally name it) is the fallback.
        var nodeNameFromEnvironment = environment.LastOrDefault(e => e.Key == "NODE_NAME").Value;
        var fromEnvironment = environment
            .Where(e => e.Key.StartsWith(EnvironmentPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(e => KeyValuePair.Create(e.Key[EnvironmentPrefix.Length..], e.Value))
            .ToList();

        var configPath = commandLine.GetValueOrDefault("Config")
            ?? fromEnvironment.LastOrDefault(e => string.Equals(e.Key, "Config", StringComparison.OrdinalIgnoreCase)).Value;

        var builder = new ConfigurationBuilder();
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            var fullPath = Path.GetFullPath(configPath);
            if (File.Exists(fullPath))
            {
                builder.AddJsonFile(fullPath, optional: false, reloadOnChange: false);
            }
            else
            {
                errors.Add($"--config: settings file '{fullPath}' does not exist.");
            }
        }

        builder.AddInMemoryCollection(fromEnvironment).AddInMemoryCollection(commandLine);

        IConfiguration config;
        try
        {
            config = builder.Build();
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or IOException)
        {
            errors.Add($"--config: cannot read '{configPath}': {e.Message}");
            return new CsiOptionsInvalid(errors);
        }

        foreach (var unknown in config.GetChildren().Select(c => c.Key).Where(k => !Keys.Contains(k)))
        {
            errors.Add($"Unknown setting '{unknown}'.");
        }

        var options = Validate(config, errors);
        if (options is not null)
        {
            var nodeName = config["NodeName"] ?? nodeNameFromEnvironment;
            options = options with { NodeName = string.IsNullOrWhiteSpace(nodeName) ? null : nodeName.Trim() };
        }

        return errors.Count == 0 && options is not null ? options : new CsiOptionsInvalid(errors);
    }

    /// <summary><c>--name value</c> or <c>--name=value</c>; anything else is an error.</summary>
    private static Dictionary<string, string?> ParseArguments(IReadOnlyList<string> args, List<string> errors)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? arg : arg[..equals];
            if (!Switches.TryGetValue(name, out var key))
            {
                if (!arg.StartsWith("--", StringComparison.Ordinal))
                {
                    errors.Add($"Unexpected argument '{arg}'.");
                    continue;
                }

                errors.Add($"Unknown option '{name}'.");
                if (equals < 0 && i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    i++; // its value
                }

                continue;
            }

            string value;
            if (equals >= 0)
            {
                value = arg[(equals + 1)..];
            }
            else if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[++i];
            }
            else
            {
                errors.Add($"Option '{name}' needs a value.");
                continue;
            }

            if (!values.TryAdd(key, value))
            {
                errors.Add($"Option '{name}' is given more than once.");
            }
        }

        return values;
    }

    private static CsiOptions? Validate(IConfiguration config, List<string> errors)
    {
        var mode = ParseMode(config["Mode"], errors);
        var socketPath = ParseEndpoint(config["Endpoint"] ?? CsiOptions.DefaultEndpoint, errors);
        var logLevel = ParseLogLevel(config["LogLevel"], errors);
        var agentPort = ParseAgentPort(config["AgentPort"], errors);
        var kubeletDir = ParseDirectory("--kubelet-dir", config["KubeletDir"] ?? CsiOptions.DefaultKubeletDir, errors);
        var pluginDir = config["PluginDir"] is { } pluginDirValue
            ? ParseDirectory("--plugin-dir", pluginDirValue, errors)
            : $"{kubeletDir}/plugins/csi.hypervolume.io";
        var shutdownTimeout = ParseShutdownTimeout(config["ShutdownTimeoutSeconds"], errors);
        var diskIdentity = ParseDiskIdentity(config["DiskIdentity"], errors);
        var httpPort = ParseInt("--http-port", config["HttpPort"], 0, 65535, CsiOptions.DefaultHttpPort, errors);
        var headroom = ParseInt("--max-volumes-headroom", config["MaxVolumesHeadroom"], 0, 64, Rules.NodeInfoRules.DefaultHeadroom, errors);
        var defaults = new Agent.AgentClientOptions();
        var agentClient = defaults with
        {
            MaxConnections = ParseInt("--agent-connections", config["AgentConnections"], 1, Agent.AgentClientOptions.MaxPoolSize, defaults.MaxConnections, errors),
            RequestTimeout = TimeSpan.FromSeconds(ParseInt("--agent-timeout", config["AgentTimeoutSeconds"], 1, MaxAgentTimeoutSeconds, (int)defaults.RequestTimeout.TotalSeconds, errors)),
            VolumeOperationTimeout = TimeSpan.FromSeconds(ParseInt("--agent-volume-timeout", config["AgentVolumeTimeoutSeconds"], 1, MaxAgentTimeoutSeconds, (int)defaults.VolumeOperationTimeout.TotalSeconds, errors)),
        };

        var keyFile = config["KeyFile"];
        var keyFileGiven = !string.IsNullOrWhiteSpace(keyFile);
        if (mode == CsiMode.Node)
        {
            if (!keyFileGiven)
            {
                errors.Add("--key-file is required in node mode (the mounted hypervolume-auth Secret's authKey file).");
            }
            else if (!File.Exists(keyFile))
            {
                // Existence only: the key itself is read per request, never at startup.
                errors.Add($"--key-file: '{keyFile}' does not exist or is not a file (is the hypervolume-auth Secret mounted?).");
            }
        }

        if (mode is null || socketPath is null)
        {
            return null;
        }

        var resizer = mode == CsiMode.Resizer;
        return new CsiOptions
        {
            Mode = mode.Value,
            SocketPath = socketPath,
            KeyFile = resizer ? null : keyFile,
            KeyFileIgnored = resizer && keyFileGiven,
            LogLevel = logLevel,
            AgentPort = agentPort,
            KubeletDir = kubeletDir,
            PluginDir = pluginDir,
            ShutdownTimeout = shutdownTimeout,
            AgentClient = agentClient,
            DiskIdentity = diskIdentity,
            MaxVolumesHeadroom = headroom,
            HttpPort = httpPort,
        };
    }

    private static Rules.DiskIdentityPolicy ParseDiskIdentity(string? value, List<string> errors)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "":
                return CsiOptions.DefaultDiskIdentity;
            case "off":
                return Rules.DiskIdentityPolicy.Off;
            case "warn":
                return Rules.DiskIdentityPolicy.Warn;
            case "strict":
                return Rules.DiskIdentityPolicy.Strict;
            default:
                errors.Add($"--disk-identity: '{value}' is not one of off, warn, strict.");
                return Rules.DiskIdentityPolicy.Warn;
        }
    }

    private static CsiMode? ParseMode(string? value, List<string> errors)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "node":
                return CsiMode.Node;
            case "resizer":
                return CsiMode.Resizer;
            case null or "":
                errors.Add("--mode is required: node or resizer.");
                return null;
            default:
                errors.Add($"--mode: '{value}' is not a mode; use node or resizer.");
                return null;
        }
    }

    /// <summary><c>unix:///abs/path</c> or a plain absolute path; returns the socket path.</summary>
    private static string? ParseEndpoint(string value, List<string> errors)
    {
        const string unixScheme = "unix://";
        var path = value.Trim();
        if (path.StartsWith(unixScheme, StringComparison.OrdinalIgnoreCase))
        {
            path = path[unixScheme.Length..];
        }
        else if (path.Contains("://", StringComparison.Ordinal))
        {
            errors.Add($"--endpoint: '{value}' is not a Unix socket; use unix:///path/to/csi.sock or an absolute path.");
            return null;
        }

        if (!path.StartsWith('/') || path.EndsWith('/'))
        {
            errors.Add($"--endpoint: '{value}' must name an absolute socket file path, e.g. unix:///csi/csi.sock.");
            return null;
        }

        if (Encoding.UTF8.GetByteCount(path) > MaxSocketPathBytes)
        {
            errors.Add($"--endpoint: '{path}' is longer than {MaxSocketPathBytes} bytes (the Unix socket path limit, less room for a temporary suffix).");
            return null;
        }

        return path;
    }

    private static LogLevel ParseLogLevel(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return LogLevel.Information;
        }

        if (!int.TryParse(value, out _)
            && Enum.TryParse<LogLevel>(value.Trim(), ignoreCase: true, out var level)
            && level != LogLevel.None)
        {
            return level;
        }

        errors.Add($"--log-level: '{value}' is not one of Trace, Debug, Information, Warning, Error, Critical.");
        return LogLevel.Information;
    }

    private static uint ParseAgentPort(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return CsiOptions.DefaultAgentPort;
        }

        if (uint.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port > 0)
        {
            return port;
        }

        errors.Add($"--agent-port: '{value}' is not a port number.");
        return CsiOptions.DefaultAgentPort;
    }

    private static string ParseDirectory(string option, string value, List<string> errors)
    {
        var path = value.Trim();
        if (!path.StartsWith('/'))
        {
            errors.Add($"{option}: '{value}' must be an absolute path.");
            return path;
        }

        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static int ParseInt(string option, string? value, int min, int max, int defaultValue, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= min && number <= max)
        {
            return number;
        }

        errors.Add($"{option}: '{value}' must be a whole number from {min} to {max}.");
        return defaultValue;
    }

    private static TimeSpan ParseShutdownTimeout(string? value, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return CsiOptions.DefaultShutdownTimeout;
        }

        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is > 0 and <= MaxShutdownTimeoutSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        errors.Add($"--shutdown-timeout: '{value}' must be a whole number of seconds from 1 to {MaxShutdownTimeoutSeconds}.");
        return CsiOptions.DefaultShutdownTimeout;
    }
}
