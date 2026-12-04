using System.Text.RegularExpressions;

namespace HyperVolume.Agent.Pools;

/// <summary>
/// Finds <c>hypervolume:pool=&lt;value&gt;</c> tokens in a VM's Notes. A token starts at the beginning of the
/// Notes or after whitespace; the key is case-insensitive and the value runs to the next whitespace.
/// </summary>
public static partial class PoolTags
{
    public const string Key = "hypervolume:pool=";

    /// <summary>Raw tag values, in order of appearance (may be empty strings or invalid names).</summary>
    public static IReadOnlyList<string> Find(string? notes) =>
        string.IsNullOrEmpty(notes) ? [] : [.. TagPattern().Matches(notes).Select(m => m.Groups["value"].Value)];

    [GeneratedRegex(@"(?<![^\s])hypervolume:pool=(?<value>\S*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex TagPattern();
}
