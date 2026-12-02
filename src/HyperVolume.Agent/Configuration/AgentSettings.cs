using HyperVolume.Transport;
using Serilog;
using Serilog.Events;

namespace HyperVolume.Agent.Configuration;

/// <summary>The <c>Agent</c> section of agent.json.</summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";

    /// <summary>Folder (normally on a CSV) holding all VHDX files. Empty means not configured.</summary>
    public string VhdRoot { get; set; } = "";

    /// <summary>vsock port; the Hyper-V service ID is derived from it and must be registered.</summary>
    public int Port { get; set; } = HyperVSockets.DefaultPort;

    public int RootPollIntervalSeconds { get; set; } = 15;

    public string? VhdRootOrNull => string.IsNullOrWhiteSpace(VhdRoot) ? null : VhdRoot;
}

/// <summary>The <c>Logging</c> section of agent.json.</summary>
public sealed class LoggingOptions
{
    public const string SectionName = "Logging";

    public string Directory { get; set; } = Path.Combine(SettingsPaths.DataDirectory, "logs");

    public LogEventLevel MinimumLevel { get; set; } = LogEventLevel.Information;

    public RollingInterval RollingInterval { get; set; } = RollingInterval.Day;

    public int FileSizeLimitMB { get; set; } = 50;

    public int RetainedFileCount { get; set; } = 14;
}

/// <summary>Everything loaded from agent.json.</summary>
public sealed record AgentSettings(AgentOptions Agent, LoggingOptions Logging)
{
    public static AgentSettings Defaults() => new(new AgentOptions(), new LoggingOptions());
}
