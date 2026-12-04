using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Logging.Abstractions;

if (args is [var command, ..])
{
    if (string.Equals(command, ConfigureCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        var settingsPath = SettingsPaths.SettingsFile;
        return ConfigureCommand.Run(args[1..], settingsPath, Console.Out, Console.Error, secureSettingsDirectory: SettingsPaths.IsDefault(settingsPath));
    }

    if (string.Equals(command, ConfigValidateCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        return ConfigValidateCommand.Run(args[1..], Console.Out, Console.Error);
    }

    if (string.Equals(command, StorageCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        return StorageCommand.Run(args[1..], settingsPath, Environment.MachineName, TimeProvider.System, log, Console.Out, Console.Error);
    }

    if (string.Equals(command, AuthCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        return AuthCommand.Run(args[1..], new AuthCommandContext(
            settingsPath,
            Environment.MachineName,
            TimeProvider.System,
            () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
            new RestrictedPoolFolderCreator(),
            new WindowsPoolKeyAclVerifier(),
            log,
            Console.Out,
            Console.Error,
            WindowsIdentity.GetCurrent().Name));
    }

    if (string.Equals(command, PoolCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        // Changes are audited in the agent log; Hyper-V is only queried (disk sizes, a VM's Notes).
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
        return await PoolCommand.RunAsync(args[1..], new PoolCommandContext(
            settingsPath,
            Environment.MachineName,
            TimeProvider.System,
            () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
            hyperV,
            new WindowsPoolKeyAclVerifier(),
            log,
            Console.Out,
            Console.Error,
            WindowsIdentity.GetCurrent().Name));
    }

    if (string.Equals(command, VolumeCommand.Name, StringComparison.OrdinalIgnoreCase))
    {
        // Read-only: Hyper-V queries only, nothing logged to the agent log.
        var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
        return await VolumeCommand.RunAsync(args[1..], new VolumeCommandContext(
            SettingsPaths.SettingsFile,
            Environment.MachineName,
            TimeProvider.System,
            () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
            hyperV,
            Console.Out,
            Console.Error));
    }
}

return await AgentHost.RunAsync(args);
