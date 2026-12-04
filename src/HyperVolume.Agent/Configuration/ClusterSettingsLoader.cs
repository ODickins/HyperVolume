using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// A cluster.json that parsed, bound and validated. <see cref="Data"/> is the flattened configuration (cluster sections
/// and <c>schemaVersion</c> only) handed to <see cref="ClusterConfigurationProvider"/>. <see cref="UnknownKeys"/> were
/// ignored.
/// </summary>
public sealed record ClusterSettingsLoaded(
    string Path,
    ClusterSettings Settings,
    string Hash,
    IReadOnlyDictionary<string, string?> Data,
    IReadOnlyList<string> UnknownKeys)
{
    public bool IsNewerSchema => Settings.SchemaVersion > ClusterSettings.CurrentSchemaVersion;
}

/// <summary>The file can't be read, isn't JSON, can't be bound or breaks a rule. Every problem is listed.</summary>
public sealed record ClusterSettingsInvalid(string Path, string? Hash, IReadOnlyList<string> Errors);

public union ClusterSettingsLoadResult(ClusterSettingsLoaded, ClusterSettingsInvalid);

/// <summary>
/// Reads and validates cluster.json (or the last-known-good copy, or a file passed to <c>config validate</c>). The same
/// rules everywhere: nothing is applied unless this returns <see cref="ClusterSettingsLoaded"/>.
/// </summary>
public static class ClusterSettingsLoader
{
    private static readonly Dictionary<string, Type> SectionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [PoolsOptions.SectionName] = typeof(PoolsOptions),
        [LeasesOptions.SectionName] = typeof(LeasesOptions),
        [ReconcilerOptions.SectionName] = typeof(ReconcilerOptions),
        [CapacityOptions.SectionName] = typeof(CapacityOptions),
    };

    public static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public static ClusterSettingsLoadResult Load(string path)
    {
        byte[] content;
        try
        {
            content = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ClusterSettingsInvalid(path, null, [$"The file cannot be read: {ex.Message}"]);
        }

        return FromJson(path, content);
    }

    public static ClusterSettingsLoadResult FromJson(string path, byte[] content)
    {
        // The hash is of the file's bytes as they are; parsing skips a UTF-8 byte order mark (Notepad writes one).
        var hash = HashOf(content);
        var json = WithoutBom(content);
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json.Span, documentOptions: SettingsLoader.ReadOptions) as JsonObject
                ?? throw new JsonException("the root must be a JSON object");
            RequireUniqueKeys(root);
        }
        catch (JsonException ex)
        {
            // Includes an empty or truncated file (an editor mid-save): rejected, and retried on the next poll.
            return new ClusterSettingsInvalid(path, hash, [$"The file is not valid JSON: {ex.Message}"]);
        }
        catch (ArgumentException ex)
        {
            // JsonObject builds its dictionary lazily and throws on a repeated property name.
            return new ClusterSettingsInvalid(path, hash, [$"The file repeats a property name (each key may appear once per object): {ex.Message}"]);
        }

        var errors = new List<string>();
        var schemaVersion = ReadSchemaVersion(root, errors);

        IConfigurationRoot configuration;
        try
        {
            using var stream = new MemoryStream(json.ToArray());
            configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or JsonException)
        {
            return new ClusterSettingsInvalid(path, hash, [$"The file is not valid JSON: {ex.InnerException?.Message ?? ex.Message}"]);
        }

        // Only the sections this agent knows (plus schemaVersion) reach the options system.
        var data = configuration.AsEnumerable()
            .Where(pair => IsKnownKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var known = new ConfigurationBuilder().AddInMemoryCollection(data).Build();

        ClusterSettings? settings = null;
        try
        {
            settings = Bind(known, schemaVersion ?? 0);
        }
        catch (InvalidOperationException ex)
        {
            errors.Add(ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message);
        }

        if (settings is not null && schemaVersion is not null)
        {
            errors.AddRange(SettingsValidator.Validate(settings));
        }

        return errors.Count > 0 || settings is null
            ? new ClusterSettingsInvalid(path, hash, errors)
            : new ClusterSettingsLoaded(path, settings, hash, data, UnknownKeys(root));
    }

    /// <summary>
    /// Binds the cluster sections from a configuration (cluster.json's data, or the live provider). The binder drops an
    /// empty JSON array, which would silently turn "allow no VM" into the "*" default, so that key is handled here.
    /// </summary>
    public static ClusterSettings Bind(IConfiguration configuration, int schemaVersion)
    {
        var settings = new ClusterSettings(
            schemaVersion,
            configuration.GetSection(LeasesOptions.SectionName).Get<LeasesOptions>() ?? new LeasesOptions(),
            configuration.GetSection(ReconcilerOptions.SectionName).Get<ReconcilerOptions>() ?? new ReconcilerOptions(),
            configuration.GetSection(PoolsOptions.SectionName).Get<PoolsOptions>() ?? new PoolsOptions(),
            configuration.GetSection(CapacityOptions.SectionName).Get<CapacityOptions>() ?? new CapacityOptions());
        FixEmptyPatterns(configuration, settings.Reconciler);
        return settings;
    }

    /// <summary>An explicit <c>AllowedVmNamePatterns: []</c> means "no VM", not the default.</summary>
    public static void FixEmptyPatterns(IConfiguration configuration, ReconcilerOptions reconciler)
    {
        var patternsKey = $"{ReconcilerOptions.SectionName}:{nameof(ReconcilerOptions.AllowedVmNamePatterns)}";
        if (reconciler.AllowedVmNamePatterns is null
            && configuration.AsEnumerable().Any(pair => string.Equals(pair.Key, patternsKey, StringComparison.OrdinalIgnoreCase)))
        {
            reconciler.AllowedVmNamePatterns = [];
        }
    }

    /// <summary>The UTF-8 content without a leading byte order mark (cluster.json saved by Notepad has one).</summary>
    public static ReadOnlyMemory<byte> WithoutBom(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? content.AsMemory(3) : content;
    }

    /// <summary>Materialises every object, so a repeated property name anywhere throws here (ArgumentException).</summary>
    private static void RequireUniqueKeys(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (_, value) in obj)
                {
                    RequireUniqueKeys(value);
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    RequireUniqueKeys(item);
                }

                break;
        }
    }

    private static int? ReadSchemaVersion(JsonObject root, List<string> errors)
    {
        var node = root.FirstOrDefault(p => string.Equals(p.Key, ClusterSettings.SchemaVersionKey, StringComparison.OrdinalIgnoreCase)).Value;
        if (node is null)
        {
            errors.Add($"{ClusterSettings.SchemaVersionKey} is missing (a whole number; this agent writes {ClusterSettings.CurrentSchemaVersion}).");
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<int>(out var version) && version >= 1)
        {
            return version;
        }

        errors.Add($"{ClusterSettings.SchemaVersionKey} must be a whole number of at least 1 (got {node.ToJsonString()}).");
        return null;
    }

    private static bool IsKnownKey(string key)
    {
        var top = key.Split(':', 2)[0];
        return string.Equals(top, ClusterSettings.SchemaVersionKey, StringComparison.OrdinalIgnoreCase) || SectionTypes.ContainsKey(top);
    }

    /// <summary>Keys the agent doesn't know (ignored), as configuration paths, e.g. <c>Pools:Overrides[0]:Colour</c>.</summary>
    private static List<string> UnknownKeys(JsonObject root)
    {
        var unknown = new List<string>();
        foreach (var (key, value) in root)
        {
            if (string.Equals(key, ClusterSettings.SchemaVersionKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (SectionTypes.TryGetValue(key, out var type))
            {
                Walk(value, type, key, unknown);
            }
            else
            {
                unknown.Add(key);
            }
        }

        return unknown;
    }

    private static void Walk(JsonNode? node, Type type, string path, List<string> unknown)
    {
        switch (node)
        {
            case JsonObject obj when IsComplex(type):
                foreach (var (key, value) in obj)
                {
                    var property = type.GetProperty(key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (property is null || !property.CanWrite)
                    {
                        unknown.Add($"{path}:{key}");
                    }
                    else
                    {
                        Walk(value, property.PropertyType, $"{path}:{key}", unknown);
                    }
                }

                break;
            case JsonArray array when ElementType(type) is { } element && IsComplex(element):
                for (var i = 0; i < array.Count; i++)
                {
                    Walk(array[i], element, $"{path}[{i}]", unknown);
                }

                break;
        }
    }

    private static bool IsComplex(Type type) =>
        type.IsClass && type != typeof(string) && !typeof(IEnumerable).IsAssignableFrom(type);

    private static Type? ElementType(Type type) =>
        type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) ? type.GetGenericArguments()[0] : null;

    /// <summary>The seed written when no cluster.json exists and no old local sections are available: built-in defaults.</summary>
    public static string DefaultDocument()
    {
        var defaults = ClusterSettings.Defaults();
        var document = new JsonObject
        {
            [ClusterSettings.SchemaVersionKey] = ClusterSettings.CurrentSchemaVersion,
            [PoolsOptions.SectionName] = new JsonObject
            {
                [nameof(PoolsOptions.Default)] = new JsonObject
                {
                    [nameof(DefaultPoolOptions.Enabled)] = defaults.Pools.Default.Enabled,
                    [nameof(DefaultPoolOptions.QuotaGB)] = null,
                },
                [nameof(PoolsOptions.AllowImplicit)] = defaults.Pools.AllowImplicit,
                [nameof(PoolsOptions.Overrides)] = new JsonArray(),
            },
            [LeasesOptions.SectionName] = new JsonObject
            {
                [nameof(LeasesOptions.TtlSeconds)] = defaults.Leases.TtlSeconds,
                [nameof(LeasesOptions.RenewIntervalSeconds)] = defaults.Leases.RenewIntervalSeconds,
            },
            [ReconcilerOptions.SectionName] = new JsonObject
            {
                [nameof(ReconcilerOptions.IntervalSeconds)] = defaults.Reconciler.IntervalSeconds,
                [nameof(ReconcilerOptions.AllowedVmNamePatterns)] = new JsonArray([.. ReconcilerOptions.DefaultAllowedVmNamePatterns.Select(p => (JsonNode?)p)]),
            },
            [CapacityOptions.SectionName] = new JsonObject
            {
                [nameof(CapacityOptions.ReservePercent)] = defaults.Capacity.ReservePercent,
            },
        };
        return document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
    }

    /// <summary>Which top-level sections differ between two documents' data (for the "applied" log line).</summary>
    public static IReadOnlyList<string> ChangedSections(IReadOnlyDictionary<string, string?>? before, IReadOnlyDictionary<string, string?> after)
    {
        static Dictionary<string, string> BySection(IReadOnlyDictionary<string, string?>? data) =>
            (data ?? new Dictionary<string, string?>())
                .GroupBy(p => p.Key.Split(':', 2)[0], StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,
                    g => string.Join("\n", g.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => $"{p.Key.ToUpperInvariant()}={p.Value}")),
                    StringComparer.OrdinalIgnoreCase);

        var a = BySection(before);
        var b = BySection(after);
        return a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(section => !string.Equals(a.GetValueOrDefault(section), b.GetValueOrDefault(section), StringComparison.Ordinal))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static byte[] Utf8(string text) => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
}
