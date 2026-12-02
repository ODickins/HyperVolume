using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;

if (args is [var command, ..] && string.Equals(command, ConfigureCommand.Name, StringComparison.OrdinalIgnoreCase))
{
    var settingsPath = SettingsPaths.SettingsFile;
    return ConfigureCommand.Run(args[1..], settingsPath, Console.Out, Console.Error, secureSettingsDirectory: SettingsPaths.IsDefault(settingsPath));
}

return await AgentHost.RunAsync(args);
