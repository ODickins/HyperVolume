namespace HyperVolume.Protocol;

/// <summary>Constants shared by both ends of the agent protocol.</summary>
public static class ProtocolInfo
{
    /// <summary>Wire protocol version. Bump on any breaking change to message shapes.</summary>
    public const int Version = 1;

    /// <summary>Largest single NDJSON line (excluding the newline) either side accepts.</summary>
    public const int MaxMessageBytes = 64 * 1024;
}
