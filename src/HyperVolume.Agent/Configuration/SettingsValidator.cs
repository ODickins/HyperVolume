namespace HyperVolume.Agent.Configuration;

public static class SettingsValidator
{
    public const int MaxPollIntervalSeconds = 3600;
    public const int MaxFileSizeLimitMB = 1024;
    public const int MaxRetainedFileCount = 1000;

    public static IReadOnlyList<string> Validate(AgentSettings settings)
    {
        var errors = new List<string>();
        var agent = settings.Agent;
        var logging = settings.Logging;

        if (agent.VhdRootOrNull is { } root && !IsAbsolutePath(root))
        {
            errors.Add($"Agent:VhdRoot must be an absolute path (got '{root}').");
        }

        if (agent.Port < 1)
        {
            errors.Add($"Agent:Port must be between 1 and {int.MaxValue} (got {agent.Port}).");
        }

        if (agent.RootPollIntervalSeconds is < 1 or > MaxPollIntervalSeconds)
        {
            errors.Add($"Agent:RootPollIntervalSeconds must be between 1 and {MaxPollIntervalSeconds} (got {agent.RootPollIntervalSeconds}).");
        }

        if (string.IsNullOrWhiteSpace(logging.Directory) || !IsAbsolutePath(logging.Directory))
        {
            errors.Add($"Logging:Directory must be an absolute path (got '{logging.Directory}').");
        }

        if (!Enum.IsDefined(logging.MinimumLevel))
        {
            errors.Add($"Logging:MinimumLevel '{logging.MinimumLevel}' is not a valid level (Verbose, Debug, Information, Warning, Error, Fatal).");
        }

        if (!Enum.IsDefined(logging.RollingInterval))
        {
            errors.Add($"Logging:RollingInterval '{logging.RollingInterval}' is not valid (Infinite, Year, Month, Day, Hour, Minute).");
        }

        if (logging.FileSizeLimitMB is < 1 or > MaxFileSizeLimitMB)
        {
            errors.Add($"Logging:FileSizeLimitMB must be between 1 and {MaxFileSizeLimitMB} (got {logging.FileSizeLimitMB}).");
        }

        if (logging.RetainedFileCount is < 1 or > MaxRetainedFileCount)
        {
            errors.Add($"Logging:RetainedFileCount must be between 1 and {MaxRetainedFileCount} (got {logging.RetainedFileCount}).");
        }

        return errors;
    }

    public static bool IsAbsolutePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        try
        {
            _ = Path.GetFullPath(path);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
