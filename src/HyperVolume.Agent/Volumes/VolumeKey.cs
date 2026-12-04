namespace HyperVolume.Agent.Volumes;

/// <summary>
/// A volume's identity: its pool folder (e.g. <c>_default</c>, <c>prod-k3s</c>) and its name. Names are unique
/// only within a pool, so the same name in two pools is two different volumes.
/// </summary>
public readonly record struct VolumeKey(string Pool, string Name) : IComparable<VolumeKey>
{
    public int CompareTo(VolumeKey other)
    {
        var pool = string.CompareOrdinal(Pool, other.Pool);
        return pool != 0 ? pool : string.CompareOrdinal(Name, other.Name);
    }

    public override string ToString() => $"{Pool}/{Name}";
}
