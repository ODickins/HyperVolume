using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

public sealed class HandshakeHandler(IVhdRootState vhdRoot, HostIdentity host)
{
    public HandshakeResponse Handle(HandshakeRequest request, CallerContext caller)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new HandshakeResponse
        {
            AgentVersion = AgentInfo.Version,
            HostName = host.HostName,
            HostFqdn = host.HostFqdn,
            CallerVmId = caller.VmId,
            VhdRoot = vhdRoot.Path,
            VhdRootAvailable = vhdRoot.IsAvailable,

            // TODO: populate from Hyper-V WMI (root\virtualization\v2): the caller VM's
            // Msvm_StorageAllocationSettingData entries whose HostResource is under VhdRoot,
            // with controller number/location from the parent Msvm_ResourceAllocationSettingData.
            AttachedDisks = [],
        };
    }
}
