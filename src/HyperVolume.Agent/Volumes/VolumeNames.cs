namespace HyperVolume.Agent.Volumes;

public sealed record ValidVolumeName(string Name);

public sealed record InvalidVolumeName(string Reason);

public union VolumeNameResult(ValidVolumeName, InvalidVolumeName);

/// <summary>
/// Volume names are CSI volume names (with the default external-provisioner, <c>pvc-&lt;uid&gt;</c>, the PV name)
/// and become file names. They are validated, never sanitised, so two different names can't map to one file.
/// </summary>
public static class VolumeNames
{
    public const int MaxLength = 128;

    /// <summary>Valid: 1-128 chars of <c>[a-z0-9.-]</c>, starting and ending with <c>[a-z0-9]</c>, no <c>..</c>, not a device name.</summary>
    public static VolumeNameResult Validate(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return new InvalidVolumeName("the name is empty");
        }

        if (name.Length > MaxLength)
        {
            return new InvalidVolumeName($"the name is {name.Length} characters long; the maximum is {MaxLength}");
        }

        if (name[0] == '_')
        {
            return new InvalidVolumeName("names starting with '_' are reserved for HyperVolume");
        }

        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z')
            {
                return new InvalidVolumeName($"it contains the uppercase letter '{c}'; volume names are lowercase");
            }

            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-'))
            {
                return new InvalidVolumeName($"it contains '{c}'; only a-z, 0-9, '.' and '-' are allowed");
            }
        }

        if (!IsAlphanumeric(name[0]) || !IsAlphanumeric(name[^1]))
        {
            return new InvalidVolumeName("it must start and end with a lowercase letter or digit");
        }

        if (name.Contains("..", StringComparison.Ordinal))
        {
            return new InvalidVolumeName("it contains '..'");
        }

        if (WindowsReservedNames.IsDeviceName(name))
        {
            return new InvalidVolumeName("it is a reserved Windows device name once its extension is removed");
        }

        return new ValidVolumeName(name);
    }

    public static bool IsValid(string? name) => Validate(name).Value is ValidVolumeName;

    private static bool IsAlphanumeric(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9');
}
