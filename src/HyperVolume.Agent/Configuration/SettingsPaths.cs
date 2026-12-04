namespace HyperVolume.Agent.Configuration;

public static class SettingsPaths
{
    /// <summary>Overrides the settings file location (local debugging only).</summary>
    public const string OverrideVariable = "HYPERVOLUME_AGENT_SETTINGS";

    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HyperVolume");

    public static string DefaultSettingsFile { get; } = Path.Combine(DataDirectory, "agent.json");

    public static string SettingsFile =>
        Environment.GetEnvironmentVariable(OverrideVariable) is { Length: > 0 } custom ? custom : DefaultSettingsFile;

    public static bool IsDefault(string path) =>
        string.Equals(Path.GetFullPath(path), DefaultSettingsFile, StringComparison.OrdinalIgnoreCase);
}
