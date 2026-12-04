using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// <c>HyperVolume.Agent.exe config validate &lt;path&gt;</c>: checks a settings file with exactly the rules the agent applies
/// and prints every problem. A file with a top-level <c>schemaVersion</c> (or without <c>Agent</c>/<c>Logging</c>) is
/// checked as a cluster.json; otherwise as a local agent.json. Exit 0 valid, 1 invalid or unreadable, 2 usage.
/// </summary>
public static class ConfigValidateCommand
{
    public const string Name = "config";
    public const string Validate = "validate";

    public const int ExitValid = 0;
    public const int ExitInvalid = 1;
    public const int ExitUsage = 2;

    /// <param name="args">Arguments after <c>config</c>.</param>
    public static int Run(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count > 0 && CommandLine.IsHelp(args[0]))
        {
            WriteUsage(output);
            return ExitValid;
        }

        if (args is not [var verb, var path] || !string.Equals(verb, Validate, StringComparison.OrdinalIgnoreCase))
        {
            WriteUsage(error);
            return ExitUsage;
        }

        byte[] content;
        try
        {
            content = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine($"Cannot read '{path}': {ex.Message}");
            return ExitInvalid;
        }

        return IsBootstrapFile(content) ? ValidateBootstrap(path, content, output, error) : ValidateCluster(path, content, output, error);
    }

    private static int ValidateCluster(string path, byte[] content, TextWriter output, TextWriter error)
    {
        switch (ClusterSettingsLoader.FromJson(path, content).Value)
        {
            case ClusterSettingsLoaded loaded:
                output.WriteLine($"Valid cluster settings: {path}");
                output.WriteLine($"  schemaVersion {loaded.Settings.SchemaVersion}, SHA-256 {loaded.Hash}");
                if (loaded.IsNewerSchema)
                {
                    output.WriteLine($"  Warning: schemaVersion {loaded.Settings.SchemaVersion} is newer than this agent's ({ClusterSettings.CurrentSchemaVersion}); keys it doesn't know are ignored.");
                }

                foreach (var key in loaded.UnknownKeys)
                {
                    output.WriteLine($"  Note: unknown key '{key}' is ignored.");
                }

                return ExitValid;

            case ClusterSettingsInvalid invalid:
                error.WriteLine($"Invalid cluster settings: {path}");
                foreach (var message in invalid.Errors)
                {
                    error.WriteLine($"  {message}");
                }

                return ExitInvalid;

            default:
                return ExitInvalid;
        }
    }

    private static int ValidateBootstrap(string path, byte[] content, TextWriter output, TextWriter error)
    {
        switch (SettingsLoader.FromJson(path, content).Value)
        {
            case SettingsLoaded loaded:
                output.WriteLine($"Valid local agent settings: {path}");
                if (loaded.Legacy.Any)
                {
                    output.WriteLine($"  Note: {string.Join(", ", loaded.Legacy.Names)} belong in <VhdRoot>\\_config\\cluster.json; here they are only used to seed a missing cluster.json.");
                }

                return ExitValid;

            case SettingsInvalid invalid:
                error.WriteLine($"Invalid local agent settings: {path}");
                foreach (var message in invalid.Errors)
                {
                    error.WriteLine($"  {message}");
                }

                return ExitInvalid;

            default:
                return ExitInvalid;
        }
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.WriteLine($"Usage: HyperVolume.Agent.exe {Name} {Validate} <path>");
        writer.WriteLine("  Checks a cluster.json (or a local agent.json) and prints every problem. Exit 0 if valid.");
    }

    /// <summary>
    /// A local agent.json: has <c>Agent</c> or <c>Logging</c> and no <c>schemaVersion</c>. Anything else (including
    /// content that isn't a JSON object, or repeats a top-level key) is checked as cluster.json, whose rules report it.
    /// A UTF-8 byte order mark is skipped, as both loaders do.
    /// </summary>
    internal static bool IsBootstrapFile(byte[] content)
    {
        try
        {
            if (JsonNode.Parse(ClusterSettingsLoader.WithoutBom(content).Span, documentOptions: SettingsLoader.ReadOptions) is not JsonObject root)
            {
                return false;
            }

            var keys = root.Select(p => p.Key).ToList();
            bool Has(string name) => keys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            return !Has(ClusterSettings.SchemaVersionKey) && (Has(AgentOptions.SectionName) || Has(LoggingOptions.SectionName));
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            // ArgumentException: a repeated top-level key (JsonObject builds its dictionary lazily).
            return false;
        }
    }
}
