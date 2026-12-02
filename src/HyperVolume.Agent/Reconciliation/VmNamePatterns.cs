using System.Text.RegularExpressions;

namespace HyperVolume.Agent.Reconciliation;

/// <summary>Wildcard allow-list for VM names (<c>*</c> any run, <c>?</c> one character, case-insensitive, whole name).</summary>
public sealed class VmNamePatterns
{
    private readonly Regex[] _patterns;

    public VmNamePatterns(IEnumerable<string> patterns)
    {
        _patterns = patterns
            .Select(p => new Regex(
                "^" + Regex.Escape(p.Trim()).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline,
                TimeSpan.FromMilliseconds(100)))
            .ToArray();
    }

    public bool IsAllowed(string vmName) => _patterns.Any(p => p.IsMatch(vmName));
}
