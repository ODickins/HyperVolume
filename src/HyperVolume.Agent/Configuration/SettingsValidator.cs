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

        if (agent.ClusterConfigPollSeconds is < 1 or > MaxPollIntervalSeconds)
        {
            errors.Add($"Agent:ClusterConfigPollSeconds must be between 1 and {MaxPollIntervalSeconds} (got {agent.ClusterConfigPollSeconds}).");
        }

        if (agent.MaxConnectionsPerVm is < 1 or > Sockets.ConnectionAdmission.MaxConcurrentConnections)
        {
            errors.Add($"Agent:MaxConnectionsPerVm must be between 1 and {Sockets.ConnectionAdmission.MaxConcurrentConnections} (got {agent.MaxConnectionsPerVm}).");
        }

        if (agent.HyperVTimeoutSeconds is < AgentOptions.MinHyperVTimeoutSeconds or > AgentOptions.MaxHyperVTimeoutSeconds)
        {
            errors.Add($"Agent:HyperVTimeoutSeconds must be between {AgentOptions.MinHyperVTimeoutSeconds} and {AgentOptions.MaxHyperVTimeoutSeconds} (got {agent.HyperVTimeoutSeconds}).");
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

    /// <summary>Every rule for the shared cluster settings (cluster.json). All problems are reported together.</summary>
    public static IReadOnlyList<string> Validate(ClusterSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<string>();
        if (settings.SchemaVersion < 1)
        {
            errors.Add($"{ClusterSettings.SchemaVersionKey} must be a whole number of at least 1 (got {settings.SchemaVersion}).");
        }

        ValidateLeasesAndReconciler(settings.Leases, settings.Reconciler, errors);
        if (settings.Capacity.ReservePercent is < 0 or > CapacityOptions.MaxReservePercent)
        {
            errors.Add($"Capacity:ReservePercent must be between 0 and {CapacityOptions.MaxReservePercent} (got {settings.Capacity.ReservePercent}).");
        }

        errors.AddRange(PoolsOptionsValidator.Validate(settings.Pools));
        Hosting.ResolvedLogLevels.Parse(settings.LogLevels, errors);
        return errors;
    }

    public const int MinLeaseTtlSeconds = 30;
    public const int MaxLeaseTtlSeconds = 3600;

    private static void ValidateLeasesAndReconciler(LeasesOptions leases, ReconcilerOptions reconciler, List<string> errors)
    {
        if (leases.TtlSeconds is < MinLeaseTtlSeconds or > MaxLeaseTtlSeconds)
        {
            errors.Add($"Leases:TtlSeconds must be between {MinLeaseTtlSeconds} and {MaxLeaseTtlSeconds} (got {leases.TtlSeconds}).");
        }

        if (leases.RenewIntervalSeconds < 1 || leases.RenewIntervalSeconds * 3L > leases.TtlSeconds)
        {
            errors.Add($"Leases:RenewIntervalSeconds must be at least 1 and at most a third of Leases:TtlSeconds ({leases.TtlSeconds / 3}) (got {leases.RenewIntervalSeconds}).");
        }

        if (reconciler.IntervalSeconds < 1 || reconciler.IntervalSeconds > leases.RenewIntervalSeconds)
        {
            errors.Add($"Reconciler:IntervalSeconds must be between 1 and Leases:RenewIntervalSeconds ({leases.RenewIntervalSeconds}), or leases are renewed late (got {reconciler.IntervalSeconds}).");
        }

        if (reconciler.AllowedVmNamePatterns?.Any(string.IsNullOrWhiteSpace) == true)
        {
            errors.Add("Reconciler:AllowedVmNamePatterns must not contain empty patterns.");
        }
    }

    public static bool IsAbsolutePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.AsSpan().IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        // .NET's invalid path chars omit characters Windows never allows in a file or folder name.
        // '"' in particular means a mangled command line (C:\x\" --flag arrives as one argument).
        if (OperatingSystem.IsWindows() && HasWindowsInvalidChars(path))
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

    private static bool HasWindowsInvalidChars(string path)
    {
        var rest = path.AsSpan();
        foreach (var prefix in (ReadOnlySpan<string>)[@"\\?\", @"\??\", @"\\.\"])
        {
            if (rest.StartsWith(prefix, StringComparison.Ordinal))
            {
                rest = rest[prefix.Length..];
                break;
            }
        }

        // A drive letter's colon is the only one allowed.
        if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':')
        {
            rest = rest[2..];
        }

        return rest.IndexOfAny("\"<>|*?:") >= 0;
    }
}
