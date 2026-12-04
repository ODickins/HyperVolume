using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// Cluster-scoped sections (<c>Pools</c>, <c>Leases</c>, …) still present in a local agent.json from the old single-file
/// layout. <see cref="Json"/> is them as a cluster.json document (with <c>schemaVersion</c>), used only to seed a missing
/// cluster.json; once cluster.json exists they are ignored.
/// </summary>
public sealed record LocalClusterSections(IReadOnlyList<string> Names, string? Json)
{
    public static readonly LocalClusterSections None = new([], null);

    public bool Any => Names.Count > 0;
}

/// <summary>Bootstrap settings were read (or the file is absent and defaults apply) and are valid.</summary>
public sealed record SettingsLoaded(string Path, bool FileExists, AgentSettings Settings, LocalClusterSections? LegacyClusterSections = null)
{
    public LocalClusterSections Legacy => LegacyClusterSections ?? LocalClusterSections.None;
}

/// <summary>The settings file exists but cannot be read, parsed, bound or validated.</summary>
public sealed record SettingsInvalid(string Path, IReadOnlyList<string> Errors);

public union SettingsLoadResult(SettingsLoaded, SettingsInvalid);

/// <summary>
/// Loads the local bootstrap file (agent.json: <c>Agent</c> and <c>Logging</c>) through Microsoft.Extensions.Configuration
/// and validates it. Cluster-scoped sections in it are not validated here (they belong in cluster.json); they are only
/// noted, for seeding and for the "ignored" warning.
/// </summary>
public static class SettingsLoader
{
    internal static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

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
        // A UTF-8 byte order mark (Notepad) is accepted, as for cluster.json.
        json = ClusterSettingsLoader.WithoutBom(json).ToArray();
        IConfigurationRoot configuration;
        try
        {
            using var stream = new MemoryStream(json);
            configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException)
        {
            return new SettingsInvalid(path, [$"The file is not valid JSON: {ex.InnerException?.Message ?? ex.Message}"]);
        }

        AgentSettings settings;
        try
        {
            settings = new AgentSettings(
                configuration.GetSection(AgentOptions.SectionName).Get<AgentOptions>() ?? new AgentOptions(),
                configuration.GetSection(LoggingOptions.SectionName).Get<LoggingOptions>() ?? new LoggingOptions());
        }
        catch (InvalidOperationException ex)
        {
            return new SettingsInvalid(path, [ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message]);
        }

        var errors = SettingsValidator.Validate(settings);
        return errors.Count == 0
            ? new SettingsLoaded(path, FileExists: true, settings, FindClusterSections(json))
            : new SettingsInvalid(path, errors);
    }

    /// <summary>Cluster-scoped sections left in a local file, as a cluster.json document.</summary>
    internal static LocalClusterSections FindClusterSections(byte[] json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(ClusterSettingsLoader.WithoutBom(json).Span, documentOptions: ReadOptions) as JsonObject;
            _ = root?.Count; // a repeated key throws here (lazy dictionary), not in the loop below
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return LocalClusterSections.None;
        }

        if (root is null)
        {
            return LocalClusterSections.None;
        }

        var seed = new JsonObject { [ClusterSettings.SchemaVersionKey] = ClusterSettings.CurrentSchemaVersion };
        var names = new List<string>();
        foreach (var (key, value) in root)
        {
            if (ClusterSettings.LegacyLocalSectionNames.FirstOrDefault(s => string.Equals(s, key, StringComparison.OrdinalIgnoreCase)) is { } section)
            {
                names.Add(section);
                seed[section] = value?.DeepClone();
            }
        }

        return names.Count == 0
            ? LocalClusterSections.None
            : new LocalClusterSections(names, seed.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
