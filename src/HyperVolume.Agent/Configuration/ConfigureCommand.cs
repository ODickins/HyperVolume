using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// <c>HyperVolume.Agent.exe configure [options]</c>: creates the per-host agent.json (Agent + Logging only) with defaults if missing, otherwise
/// updates only the keys passed and preserves everything else. Cluster settings live in <c>&lt;VhdRoot&gt;\_config\cluster.json</c> and are
/// never written here; neither is the storage ID (the agent assigns it in the marker). Used by the MSI and by administrators.
/// </summary>
public static class ConfigureCommand
{
    public const string Name = "configure";

    public const int ExitSuccess = 0;
    public const int ExitFailure = 1;
    public const int ExitUsage = 2;

    /// <summary>Create the VHDX root's last folder if it is missing (its parent must exist).</summary>
    public const string CreateVhdRootFlag = "--create-vhd-root";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record Option(string Flag, string Section, string Key, string ValueName, string Help, Func<string, OptionValue> Parse);

    internal sealed record OptionValue(JsonNode? Value, string? Error);

    private static readonly Option[] Options =
    [
        new("--vhd-root", AgentOptions.SectionName, nameof(AgentOptions.VhdRoot), "<path>",
            "Absolute folder for VHDX files (on a CSV). Pass \"\" to clear.", ParseVhdRoot),
        new("--port", AgentOptions.SectionName, nameof(AgentOptions.Port), "<n>",
            "Hyper-V socket (vsock) port. The matching service ID must be registered.", ParseInt),
        new("--root-poll-interval", AgentOptions.SectionName, nameof(AgentOptions.RootPollIntervalSeconds), "<seconds>",
            "How often the VHDX root is checked.", ParseInt),
        new("--cluster-config-poll", AgentOptions.SectionName, nameof(AgentOptions.ClusterConfigPollSeconds), "<seconds>",
            @"How often <VhdRoot>\_config\cluster.json is checked for changes.", ParseInt),
        new("--hyperv-timeout", AgentOptions.SectionName, nameof(AgentOptions.HyperVTimeoutSeconds), "<seconds>",
            $"The longest one Hyper-V (WMI) call may take, {AgentOptions.MinHyperVTimeoutSeconds}-{AgentOptions.MaxHyperVTimeoutSeconds} (default {AgentOptions.DefaultHyperVTimeoutSeconds}).", ParseInt),
        new("--log-directory", LoggingOptions.SectionName, nameof(LoggingOptions.Directory), "<path>",
            "Folder for rolling log files.", value => new OptionValue(JsonValue.Create(value), null)),
        new("--log-level", LoggingOptions.SectionName, nameof(LoggingOptions.MinimumLevel), "<level>",
            "The host's base level: Verbose, Debug, Information, Warning, Error or Fatal. 'logs level' sets a cluster-wide one, applied live.", value => new OptionValue(JsonValue.Create(value), null)),
    ];

    /// <param name="args">Arguments after <c>configure</c>.</param>
    /// <param name="settingsPath">agent.json path.</param>
    /// <param name="secureSettingsDirectory">Restrict the settings folder ACL (production location only).</param>
    /// <param name="isElevated">True when running as an Administrator; refused otherwise (exit 1), after usage errors. Null: not checked (tests).</param>
    public static int Run(IReadOnlyList<string> args, string settingsPath, TextWriter output, TextWriter error, bool secureSettingsDirectory, Func<bool>? isElevated = null)
    {
        var updates = new List<(Option Option, JsonNode? Value)>();
        var createVhdRoot = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (CommandLine.IsHelp(arg))
            {
                WriteUsage(output);
                return ExitSuccess;
            }

            if (string.Equals(arg, CreateVhdRootFlag, StringComparison.OrdinalIgnoreCase))
            {
                createVhdRoot = true;
                continue;
            }

            var option = Options.FirstOrDefault(o => string.Equals(o.Flag, arg, StringComparison.OrdinalIgnoreCase));
            if (option is null)
            {
                return UsageError(error, $"Unknown option '{arg}'.");
            }

            if (i + 1 >= args.Count)
            {
                return UsageError(error, $"Option '{option.Flag}' needs a value.");
            }

            var parsed = option.Parse(args[++i]);
            if (parsed.Error is { } parseError)
            {
                return UsageError(error, $"{option.Flag}: {parseError}");
            }

            updates.Add((option, parsed.Value));
        }

        // agent.json lives in %ProgramData%\HyperVolume, which only SYSTEM and Administrators can write.
        if (isElevated is not null && !isElevated())
        {
            error.ErrorLine("configure must run elevated (as an Administrator): agent.json is writable by Administrators only.");
            return ExitFailure;
        }

        return Apply(updates, createVhdRoot, settingsPath, output, error, secureSettingsDirectory);
    }

    private static int Apply(
        List<(Option Option, JsonNode? Value)> updates,
        bool createVhdRoot,
        string settingsPath,
        TextWriter output,
        TextWriter error,
        bool secureSettingsDirectory)
    {
        var fileExists = File.Exists(settingsPath);
        JsonObject root;
        try
        {
            root = fileExists ? ParseExisting(settingsPath) : DefaultDocument();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException)
        {
            // A repeated key is caught in ParseExisting (InvalidDataException naming it); ArgumentException stays as a backstop.
            error.ErrorLine($"Cannot read '{settingsPath}': {ex.Message}");
            error.InfoLine("The file was not changed. Fix or delete it, then run configure again.");
            return ExitFailure;
        }

        var changed = false;
        foreach (var (option, value) in updates)
        {
            if (root[option.Section] is not JsonObject section)
            {
                if (root[option.Section] is not null)
                {
                    error.ErrorLine($"'{option.Section}' in '{settingsPath}' is not a JSON object. The file was not changed.");
                    return ExitFailure;
                }

                section = [];
                root[option.Section] = section;
            }

            if (!JsonNode.DeepEquals(section[option.Key], value))
            {
                section[option.Key] = value?.DeepClone();
                changed = true;
            }
        }

        var json = root.ToJsonString(WriteOptions);
        if (SettingsLoader.FromJson(settingsPath, Encoding.UTF8.GetBytes(json)) is { Value: SettingsInvalid invalid })
        {
            error.ErrorLine($"The resulting settings would be invalid; '{settingsPath}' was not changed:");
            foreach (var message in invalid.Errors)
            {
                error.Line(CliSpan.Plain("  "), CliSpan.ErrorText(message));
            }

            return ExitFailure;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        try
        {
            if (!fileExists || changed)
            {
                Directory.CreateDirectory(directory);
                WriteAtomically(settingsPath, json + Environment.NewLine);
                output.SuccessLine(fileExists ? $"Updated {settingsPath}" : $"Created {settingsPath}");
            }
            else
            {
                output.InfoLine($"No changes to {settingsPath}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.ErrorLine($"Cannot write '{settingsPath}': {ex.Message}");
            return ExitFailure;
        }

        if (secureSettingsDirectory && SettingsDirectorySecurity.TryRestrict(directory, settingsPath) is { } aclProblem)
        {
            error.Line(CliSpan.Warning("Warning:"), CliSpan.WarningText($" could not restrict permissions on '{directory}': {aclProblem}"));
        }

        var vhdRoot = root[AgentOptions.SectionName]?[nameof(AgentOptions.VhdRoot)]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(vhdRoot))
        {
            switch (VhdRootMarker.Ensure(vhdRoot, createVhdRoot))
            {
                case MarkerWritten written:
                    if (written.CreatedFolder)
                    {
                        output.SuccessLine($"Created VHDX root folder {vhdRoot}");
                    }

                    output.SuccessLine($"Wrote VHDX root marker {written.MarkerPath}");
                    break;
                case MarkerAlreadyPresent:
                    break;
                case MarkerNotWritten notWritten:
                    error.Line(CliSpan.Warning("Warning:"), CliSpan.WarningText($" VHDX root marker not written. {notWritten.Reason}"));
                    error.InfoLine("The agent will report the VHDX root as unavailable until the marker exists.");
                    break;
            }
        }

        return ExitSuccess;
    }

    private static JsonObject ParseExisting(string path)
    {
        var bytes = ClusterSettingsLoader.WithoutBom(File.ReadAllBytes(path));
        // JsonObject builds each object's dictionary lazily, so a repeated key anywhere would throw only when that object
        // is first touched (mid-edit); find it now, by name, before anything is changed.
        if (RepeatedJsonKeys.FindFirst(bytes.Span) is not null)
        {
            throw new InvalidDataException(RepeatedJsonKeys.Describe(bytes.Span));
        }

        return JsonNode.Parse(bytes.Span, documentOptions: ReadOptions) as JsonObject
            ?? throw new InvalidDataException("The root of the file must be a JSON object.");
    }

    internal static JsonObject DefaultDocument()
    {
        var defaults = AgentSettings.Defaults();
        return new JsonObject
        {
            [AgentOptions.SectionName] = new JsonObject
            {
                [nameof(AgentOptions.VhdRoot)] = defaults.Agent.VhdRoot,
                [nameof(AgentOptions.Port)] = defaults.Agent.Port,
                [nameof(AgentOptions.RootPollIntervalSeconds)] = defaults.Agent.RootPollIntervalSeconds,
                [nameof(AgentOptions.ClusterConfigPollSeconds)] = defaults.Agent.ClusterConfigPollSeconds,
            },
            [LoggingOptions.SectionName] = new JsonObject
            {
                [nameof(LoggingOptions.Directory)] = defaults.Logging.Directory,
                [nameof(LoggingOptions.MinimumLevel)] = defaults.Logging.MinimumLevel.ToString(),
                [nameof(LoggingOptions.RollingInterval)] = defaults.Logging.RollingInterval.ToString(),
                [nameof(LoggingOptions.FileSizeLimitMB)] = defaults.Logging.FileSizeLimitMB,
                [nameof(LoggingOptions.RetainedFileCount)] = defaults.Logging.RetainedFileCount,
            },
        };
    }

    /// <summary>
    /// Normalises a VHDX root. Tolerates the trailing quote msiexec produces when a property ending in a
    /// backslash is quoted (<c>"C:\path\"</c> arrives as <c>C:\path"</c>).
    /// </summary>
    internal static OptionValue ParseVhdRoot(string value)
    {
        var trimmed = value.Trim().TrimEnd('"').Trim();
        if (trimmed.Length == 0)
        {
            return new OptionValue(JsonValue.Create(""), null);
        }

        if (!SettingsValidator.IsAbsolutePath(trimmed))
        {
            return new OptionValue(null, $"'{value}' is not an absolute path.");
        }

        return new OptionValue(JsonValue.Create(Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed))), null);
    }

    private static OptionValue ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? new OptionValue(JsonValue.Create(number), null)
            : new OptionValue(null, $"'{value}' is not a whole number.");

    private static void WriteAtomically(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temp, path, overwrite: true);
    }

    private static int UsageError(TextWriter error, string message)
    {
        error.ErrorLine(message);
        WriteUsage(error);
        return ExitUsage;
    }

    private static void WriteUsage(TextWriter writer)
    {
        writer.UsageLine("Usage: HyperVolume.Agent.exe configure [options]");
        writer.WriteLine();
        writer.WriteLine($"Creates {SettingsPaths.DefaultSettingsFile} with defaults if it is missing,");
        writer.WriteLine("otherwise changes only the settings passed. Writes the VHDX root marker if the folder exists.");
        writer.WriteLine();
        foreach (var option in Options)
        {
            writer.WriteLine($"  {option.Flag} {option.ValueName}".PadRight(36) + option.Help);
        }

        writer.WriteLine($"  {CreateVhdRootFlag}".PadRight(36) + "Create the VHDX root folder if missing (its parent folder must exist).");
    }
}
