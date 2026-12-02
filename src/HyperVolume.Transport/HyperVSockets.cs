using System.Net.Sockets;

namespace HyperVolume.Transport;

/// <summary>Constants and factory for Hyper-V sockets (Windows host) and vsock (Linux guest).</summary>
public static class HyperVSockets
{
    /// <summary>AF_HYPERV on Windows.</summary>
    public const AddressFamily AfHyperV = (AddressFamily)34;

    /// <summary>AF_VSOCK on Linux.</summary>
    public const AddressFamily AfVsock = (AddressFamily)40;

    /// <summary>HV_PROTOCOL_RAW, the only protocol AF_HYPERV supports.</summary>
    public const ProtocolType HvProtocolRaw = (ProtocolType)1;

    /// <summary>vsock CID of the host, as seen from a guest.</summary>
    public const uint VsockHostCid = 2;

    /// <summary>Default agent port. Service ID <c>0000d61a-facb-11e6-bd58-64006a7986d3</c>.</summary>
    public const int DefaultPort = 54810;

    /// <summary>Wildcard VM ID (HV_GUID_WILDCARD) for binding a listener that accepts from every partition.</summary>
    public static readonly Guid WildcardVmId = Guid.Empty;

    /// <summary>Creates a stream socket of the right family for this OS.</summary>
    public static Socket CreateStreamSocket()
    {
        if (OperatingSystem.IsWindows())
        {
            return new Socket(AfHyperV, SocketType.Stream, HvProtocolRaw);
        }

        if (OperatingSystem.IsLinux())
        {
            return new Socket(AfVsock, SocketType.Stream, ProtocolType.Unspecified);
        }

        throw new PlatformNotSupportedException("Hyper-V sockets need Windows (AF_HYPERV) or Linux (AF_VSOCK).");
    }
}
