namespace HyperVolume.Csi.Configuration;

/// <summary>Which CSI role this process plays. One image serves both (design §2).</summary>
public enum CsiMode
{
    /// <summary>Node DaemonSet: Identity, Controller (distributed provisioning) and Node. Holds the agent key.</summary>
    Node,

    /// <summary>Key-less resizer Deployment: Identity plus the capability RPCs external-resizer needs. Never talks to the agent.</summary>
    Resizer,
}
