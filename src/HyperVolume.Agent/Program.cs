using System.Diagnostics;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Abstractions;

// Nothing falls through to starting the agent: only 'run' (or no arguments under the SCM) starts it. See AgentCommandLine.
switch (AgentCommandLine.Parse(args, WindowsServiceHelpers.IsWindowsService()))
{
    case RunAgent:
        return await AgentHost.RunAsync();

    case ShowHelp:
        AgentCommandLine.WriteHelp(Console.Out);
        return AgentCommandLine.ExitSuccess;

    case UsageError usage:
        Console.Error.WriteLine(usage.Message);
        Console.Error.WriteLine();
        AgentCommandLine.WriteHelp(Console.Error);
        return AgentCommandLine.ExitUsage;

    case RunCommand { Name: ConfigureCommand.Name, Rest: var rest }:
    {
        var settingsPath = SettingsPaths.SettingsFile;
        return ConfigureCommand.Run(rest, settingsPath, Console.Out, Console.Error, secureSettingsDirectory: SettingsPaths.IsDefault(settingsPath));
    }

    case RunCommand { Name: ConfigValidateCommand.Name, Rest: var rest }:
    {
        return ConfigValidateCommand.Run(rest, Console.Out, Console.Error);
    }

    case RunCommand { Name: StorageCommand.Name, Rest: var rest }:
    {
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        return StorageCommand.Run(rest, settingsPath, Environment.MachineName, TimeProvider.System, log, Console.Out, Console.Error);
    }

    case RunCommand { Name: AuthCommand.Name, Rest: var rest }:
    {
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        return AuthCommand.Run(rest, new AuthCommandContext(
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

    case RunCommand { Name: PoolCommand.Name, Rest: var rest }:
    {
        // Changes are audited in the agent log; Hyper-V is only queried (disk sizes, a VM's Notes).
        var settingsPath = SettingsPaths.SettingsFile;
        var logging = SettingsLoader.Load(settingsPath).Value is SettingsLoaded loaded ? loaded.Settings.Logging : new LoggingOptions();
        await using var log = LoggingSetup.CreateCommandLogger(logging);
        var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
        return await PoolCommand.RunAsync(rest, new PoolCommandContext(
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

    case RunCommand { Name: VolumeCommand.Name, Rest: var rest }:
    {
        // Read-only: Hyper-V queries only, nothing logged to the agent log.
        var hyperV = new CimHyperVHost(NullLogger<CimHyperVHost>.Instance, new ScsiControllerResolver(NullLogger<ScsiControllerResolver>.Instance));
        return await VolumeCommand.RunAsync(rest, new VolumeCommandContext(
            SettingsPaths.SettingsFile,
            Environment.MachineName,
            TimeProvider.System,
            () => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator),
            hyperV,
            Console.Out,
            Console.Error));
    }

    default:
        throw new UnreachableException();
}
