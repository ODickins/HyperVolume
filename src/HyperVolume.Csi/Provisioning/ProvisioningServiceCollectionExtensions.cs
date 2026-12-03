using HyperVolume.Csi.Configuration;

namespace HyperVolume.Csi.Provisioning;

public static class ProvisioningServiceCollectionExtensions
{
    /// <summary>The controller service's orchestration (node mode only; needs <c>AddAgentClient</c>).</summary>
    public static IServiceCollection AddVolumeProvisioning(this IServiceCollection services, CsiOptions options)
    {
        if (options.Mode != CsiMode.Node)
        {
            throw new InvalidOperationException("Volume provisioning is for node mode only.");
        }

        services.AddSingleton<VolumeProvisioner>();
        return services;
    }
}
