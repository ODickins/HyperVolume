using HyperVolume.Csi.Configuration;
using HyperVolume.Csi.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HyperVolume.Csi.Devices;

public static class DeviceServiceCollectionExtensions
{
    /// <summary>
    /// The Linux device layer (node mode only: the resizer never touches devices). Nothing here runs at startup; the
    /// node service (Stage 6) uses the seams, and wires <see cref="StartupSelfCheck"/> into readiness.
    /// </summary>
    public static IServiceCollection AddDeviceLayer(this IServiceCollection services, CsiOptions options)
    {
        if (options.Mode != CsiMode.Node)
        {
            throw new InvalidOperationException("The device layer is for node mode only.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IExec>(sp => new ProcessExec(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IBlockDeviceLocator>(new SysfsBlockDeviceLocator());
        services.AddSingleton<IDiskIdentityProbe>(new SysfsDiskIdentityProbe());
        services.AddSingleton<IBlockDeviceIo, LinuxBlockDeviceIo>();
        services.AddSingleton<IDeviceInspector, DeviceInspector>();
        services.AddSingleton<IFormatter, Formatter>();
        services.AddSingleton<IMounter, Mounter>();
        services.AddSingleton<IFilesystemGrower, FilesystemGrower>();
        services.AddSingleton<IVolumeHealthProbe>(new LinuxVolumeHealthProbe());
        services.AddSingleton(sp => new VolumeLocks(options.PluginDir, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new VolumeOperations(sp.GetRequiredService<VolumeLocks>(), sp.GetRequiredService<DetachedOperations>()));
        services.AddSingleton(new StartupSelfCheck());
        return services;
    }
}
