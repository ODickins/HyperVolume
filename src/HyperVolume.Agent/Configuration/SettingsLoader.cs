using Microsoft.Extensions.Configuration;

namespace HyperVolume.Agent.Configuration;

/// <summary>Settings were read (or the file is absent and defaults apply) and are valid.</summary>
public sealed record SettingsLoaded(string Path, bool FileExists, AgentSettings Settings);

/// <summary>The settings file exists but cannot be read, parsed, bound or validated.</summary>
public sealed record SettingsInvalid(string Path, IReadOnlyList<string> Errors);

public union SettingsLoadResult(SettingsLoaded, SettingsInvalid);

/// <summary>Loads agent.json through Microsoft.Extensions.Configuration and validates it.</summary>
public static class SettingsLoader
{
    public static SettingsLoadResult Load(string path)
    {
        byte[] json;
        try
        {
            if (!File.Exists(path))
            {
                return new SettingsLoaded(path, FileExists: false, AgentSettings.Defaults());
            }

            json = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SettingsInvalid(path, [$"The file cannot be read: {ex.Message}"]);
        }

        return FromJson(path, json);
    }

    public static SettingsLoadResult FromJson(string path, byte[] json)
    {
        IConfigurationRoot configuration;
        try
        {
            using var stream = new MemoryStream(json);
            configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            return new SettingsInvalid(path, [$"The file is not valid JSON: {ex.InnerException?.Message ?? ex.Message}"]);
        }

        AgentSettings settings;
        try
        {
            settings = new AgentSettings(
                configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions(),
                configuration.GetSection(LoggingOptions.SectionName).Get<LoggingOptions>() ?? new LoggingOptions(),
                configuration.GetSection(LeasesOptions.SectionName).Get<LeasesOptions>() ?? new LeasesOptions(),
                configuration.GetSection(ReconcilerOptions.SectionName).Get<ReconcilerOptions>() ?? new ReconcilerOptions(),
                configuration.GetSection(PoolsOptions.SectionName).Get<PoolsOptions>() ?? new PoolsOptions(),
                configuration.GetSection(CapacityOptions.SectionName).Get<CapacityOptions>() ?? new CapacityOptions());
        }
        catch (InvalidOperationException ex)
        {
            return new SettingsInvalid(path, [ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message]);
        }

        // The binder skips an empty JSON array, which would silently turn "allow no VM" into the "*" default.
        var patternsKey = $"{ReconcilerOptions.SectionName}:{nameof(ReconcilerOptions.AllowedVmNamePatterns)}";
        if (settings.Reconciler.AllowedVmNamePatterns is null
            && configuration.AsEnumerable().Any(pair => string.Equals(pair.Key, patternsKey, StringComparison.OrdinalIgnoreCase)))
        {
            settings.Reconciler.AllowedVmNamePatterns = [];
        }

        var errors = SettingsValidator.Validate(settings);
        return errors.Count == 0
            ? new SettingsLoaded(path, FileExists: true, settings)
            : new SettingsInvalid(path, errors);
    }
}
