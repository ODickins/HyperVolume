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

    /// <summary>True when the pattern has no <c>*</c> or <c>?</c>: it matches exactly one name.</summary>
    public static bool IsLiteral(string pattern) => pattern.IndexOfAny(['*', '?']) < 0;

    /// <summary>
    /// True when every VM name <paramref name="inner"/> matches is also matched by <paramref name="outer"/>. Decided by
    /// matching <paramref name="outer"/> against <paramref name="inner"/>'s own text, where <paramref name="inner"/>'s
    /// <c>*</c> may only be absorbed by a <c>*</c> of <paramref name="outer"/> and its <c>?</c> by a <c>?</c> or <c>*</c>
    /// (literals as usual, ignoring case). Sound (true is always right); it may say false for a few contrived pairs that
    /// do cover, which only turns a warning's "all" into "some".
    /// </summary>
    public static bool Covers(string outer, string inner)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(inner);
        var (o, n) = (outer.Trim(), inner.Trim());
        var memo = new Dictionary<(int, int), bool>();
        return Match(0, 0);

        bool Match(int i, int j)
        {
            if (memo.TryGetValue((i, j), out var known))
            {
                return known;
            }

            bool result;
            if (i == o.Length)
            {
                result = j == n.Length;
            }
            else if (o[i] == '*')
            {
                // Absorb nothing, or one more symbol of inner (any symbol, its wildcards included).
                result = Match(i + 1, j) || (j < n.Length && Match(i, j + 1));
            }
            else if (j == n.Length)
            {
                result = false;
            }
            else if (o[i] == '?')
            {
                result = n[j] != '*' && Match(i + 1, j + 1);
            }
            else
            {
                result = n[j] is not ('*' or '?') && char.ToUpperInvariant(o[i]) == char.ToUpperInvariant(n[j]) && Match(i + 1, j + 1);
            }

            memo[(i, j)] = result;
            return result;
        }
    }

    /// <summary>
    /// True when some VM name matches both patterns (same rules as <see cref="IsAllowed"/>: <c>*</c>, <c>?</c>,
    /// case-insensitive, whole name). Exact: a search over pairs of positions in the two patterns, consuming one common
    /// character at a time (each step: two literals that are equal ignoring case, or a wildcard on either side) and
    /// skipping a <c>*</c> without consuming. For warnings about overlapping pool patterns.
    /// </summary>
    public static bool Intersect(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var (a, b) = (first.Trim(), second.Trim());
        var seen = new HashSet<(int, int)>();
        var pending = new Stack<(int I, int J)>();
        pending.Push((0, 0));
        while (pending.Count > 0)
        {
            var (i, j) = pending.Pop();
            if (!seen.Add((i, j)))
            {
                continue;
            }

            if (i == a.Length && j == b.Length)
            {
                return true;
            }

            // A '*' may match nothing.
            if (i < a.Length && a[i] == '*')
            {
                pending.Push((i + 1, j));
            }

            if (j < b.Length && b[j] == '*')
            {
                pending.Push((i, j + 1));
            }

            if (i == a.Length || j == b.Length)
            {
                continue;
            }

            // Consume one common character: '*' stays put (it can match more), anything else moves on.
            if (a[i] is '*' or '?' || b[j] is '*' or '?' || char.ToUpperInvariant(a[i]) == char.ToUpperInvariant(b[j]))
            {
                pending.Push((a[i] == '*' ? i : i + 1, b[j] == '*' ? j : j + 1));
            }
        }

        return false;
    }
}
