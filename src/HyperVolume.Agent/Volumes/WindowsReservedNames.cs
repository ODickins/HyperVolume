namespace HyperVolume.Agent.Volumes;

/// <summary>Windows device names that can't be used as a file or folder name, with or without an extension.</summary>
public static class WindowsReservedNames
{
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    };

    /// <summary>True for <c>con</c>, <c>con.x</c>, <c>com3.tar.gz</c> and so on: Windows ignores everything after the first dot.</summary>
    public static bool IsDeviceName(string name)
    {
        var dot = name.IndexOf('.', StringComparison.Ordinal);
        return DeviceNames.Contains(dot < 0 ? name : name[..dot]);
    }
}
