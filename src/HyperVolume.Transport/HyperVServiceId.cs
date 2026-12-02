using System.Globalization;

namespace HyperVolume.Transport;

/// <summary>
/// Maps Linux vsock ports to Hyper-V socket service IDs.
/// Port N maps to <c>{N:x8}-facb-11e6-bd58-64006a7986d3</c> (the Linux VSOCK service template).
/// </summary>
public static class HyperVServiceId
{
    private const string TemplateSuffix = "-facb-11e6-bd58-64006a7986d3";

    public static Guid FromPort(uint port) =>
        Guid.Parse(port.ToString("x8", CultureInfo.InvariantCulture) + TemplateSuffix);

    /// <summary>Returns the vsock port for a service ID built from the vsock template, or false if it isn't one.</summary>
    public static bool TryGetPort(Guid serviceId, out uint port)
    {
        var text = serviceId.ToString("D");
        if (!text.EndsWith(TemplateSuffix, StringComparison.Ordinal))
        {
            port = 0;
            return false;
        }

        return uint.TryParse(text.AsSpan(0, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out port);
    }
}
