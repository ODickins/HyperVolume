using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Pools;

public sealed record ValidPoolName(string Name);

public sealed record InvalidPoolName(string Reason);

public union PoolNameResult(ValidPoolName, InvalidPoolName);

/// <summary>
/// Pool names come from VM Notes tags and from agent.json. The normalised name is also the pool's folder
/// name under the VHDX root. Folders starting with <c>_</c> are reserved for HyperVolume (<c>_default</c>),
/// so every leading underscore is stripped from user-supplied names and no user pool can ever reach them.
/// </summary>
public static class PoolNames
{
    /// <summary>Folder of the default pool. Reachable only by having no pool assignment.</summary>
    public const string DefaultFolder = "_default";

    public const int MaxLength = 63;

    /// <summary>Trim, lowercase, strip all leading <c>_</c>, then require <c>[a-z0-9-]</c>, 1-63 chars, no leading or trailing <c>-</c>, not a device name.</summary>
    public static PoolNameResult Normalise(string? input)
    {
        if (input is null)
        {
            return new InvalidPoolName("no pool name was given");
        }

        var trimmed = input.Trim();
        foreach (var c in trimmed)
        {
            // Checked before lowercasing: some non-ASCII letters (e.g. the Kelvin sign) lowercase to ASCII ones.
            if (!char.IsAscii(c))
            {
                return new InvalidPoolName($"it contains the non-ASCII character '{c}'; only a-z, 0-9 and '-' are allowed");
            }
        }

        var name = trimmed.ToLowerInvariant().TrimStart('_');
        if (name.Length == 0)
        {
            return new InvalidPoolName("it is empty once whitespace and leading underscores are removed");
        }

        if (name.Length > MaxLength)
        {
            return new InvalidPoolName($"it is {name.Length} characters long; the maximum is {MaxLength}");
        }

        foreach (var c in name)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-'))
            {
                return new InvalidPoolName($"it contains '{c}'; only a-z, 0-9 and '-' are allowed");
            }
        }

        if (name[0] == '-' || name[^1] == '-')
        {
            return new InvalidPoolName("it starts or ends with '-'");
        }

        if (WindowsReservedNames.IsDeviceName(name))
        {
            return new InvalidPoolName($"'{name}' is a reserved Windows device name");
        }

        return new ValidPoolName(name);
    }

    /// <summary>True for <c>_default</c> and for names that are already exactly in normalised form.</summary>
    public static bool IsPoolFolderName(string folderName) =>
        folderName == DefaultFolder || (Normalise(folderName).Value is ValidPoolName valid && valid.Name == folderName);
}
