using System.Buffers;
using System.Text;

namespace HyperVolume.Agent.Support;

/// <summary>
/// Replaces every occurrence of a pool key in text with <see cref="Replacement"/> (decision 5's third layer,
/// amendment 9). Each key is searched for as written and without dashes, ignoring case, and as base64 of its UTF-8
/// bytes (lower and upper case, with and without dashes) in all three byte alignments, so a key inside a longer base64
/// run is found too; base64 is case-sensitive. A base64 form shorter than <see cref="MinBase64Length"/> characters (a
/// very short key's middle) is not searched for. No <c>Regex</c> is built from a key (a timeout exception would quote
/// the pattern): <see cref="SearchValues{T}"/> finds candidates, an ordinal comparison confirms them.
/// The keys live only in this instance's private fields: never logged, never in an exception, never in
/// <see cref="ToString"/>. Callers scrub per line (or per document), so no key is split across a buffer boundary.
/// </summary>
public sealed class KeyScrubber
{
    public const string Replacement = "***pool-key***";

    /// <summary>Shorter values are never searched for (no real key is this short: they are GUIDs).</summary>
    public const int MinKeyLength = 16;

    /// <summary>Shorter base64 middles are too likely to occur by chance; the plain forms are always searched.</summary>
    public const int MinBase64Length = 8;

    private readonly string[] _textForms;
    private readonly string[] _base64Forms;
    private readonly SearchValues<string>? _text;
    private readonly SearchValues<string>? _base64;

    /// <param name="keys">Every key to scrub (current and previous keys of every pool); empty and duplicate ones are ignored.</param>
    public KeyScrubber(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        // A floor as well as SupportKeys' plausibility check (S1): a one-letter "key" would erase that letter everywhere.
        var distinct = keys.Where(k => k is { Length: >= MinKeyLength }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        KeyCount = distinct.Count;

        var text = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var base64 = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in distinct)
        {
            var variants = new[] { key, key.Replace("-", "", StringComparison.Ordinal) }.Where(v => v.Length > 0).ToList();
            text.UnionWith(variants);
            foreach (var variant in variants.SelectMany(v => new[] { v.ToLowerInvariant(), v.ToUpperInvariant(), v }))
            {
                base64.UnionWith(Base64Forms(Encoding.UTF8.GetBytes(variant)).Where(f => f.Length >= MinBase64Length));
            }
        }

        // Longest first, so a form that contains another (with dashes vs without) wins at the same position.
        _textForms = [.. text.OrderByDescending(f => f.Length)];
        _base64Forms = [.. base64.OrderByDescending(f => f.Length)];
        _text = _textForms.Length > 0 ? SearchValues.Create(_textForms, StringComparison.OrdinalIgnoreCase) : null;
        _base64 = _base64Forms.Length > 0 ? SearchValues.Create(_base64Forms, StringComparison.Ordinal) : null;
    }

    /// <summary>A scrubber with no keys (no pool has a key, or none could be read): text passes unchanged.</summary>
    public static KeyScrubber None { get; } = new([]);

    /// <summary>How many distinct keys it scrubs.</summary>
    public int KeyCount { get; }

    /// <summary>Scrubs <paramref name="text"/>; <c>Hits</c> = how many key occurrences were replaced.</summary>
    public (string Text, int Hits) Scrub(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_text is null && _base64 is null)
        {
            return (text, 0);
        }

        StringBuilder? result = null;
        var position = 0;
        var hits = 0;
        while (position < text.Length)
        {
            var rest = text.AsSpan(position);
            var textAt = _text is null ? -1 : rest.IndexOfAny(_text);
            var base64At = _base64 is null ? -1 : rest.IndexOfAny(_base64);
            if (textAt < 0 && base64At < 0)
            {
                break;
            }

            var useText = textAt >= 0 && (base64At < 0 || textAt <= base64At);
            var at = useText ? textAt : base64At;
            var length = useText ? MatchLength(rest[at..], _textForms, StringComparison.OrdinalIgnoreCase) : MatchLength(rest[at..], _base64Forms, StringComparison.Ordinal);
            if (length == 0)
            {
                // SearchValues found a form here; MatchLength agrees by construction. Defensive: step over one character.
                result ??= new StringBuilder(text.Length);
                result.Append(rest[..(at + 1)]);
                position += at + 1;
                continue;
            }

            result ??= new StringBuilder(text.Length);
            result.Append(rest[..at]).Append(Replacement);
            position += at + length;
            hits++;
        }

        if (result is null)
        {
            return (text, 0);
        }

        result.Append(text.AsSpan(position));
        return (result.ToString(), hits);
    }

    public override string ToString() => $"KeyScrubber {{ {KeyCount} key(s), redacted }}";

    private static int MatchLength(ReadOnlySpan<char> at, string[] forms, StringComparison comparison)
    {
        foreach (var form in forms)
        {
            if (at.StartsWith(form, comparison))
            {
                return form.Length;
            }
        }

        return 0;
    }

    /// <summary>
    /// The base64 characters that depend only on <paramref name="bytes"/>, for each of the three positions the bytes can
    /// start at within a base64 group (0, 1 or 2 bytes before them in the same group).
    /// </summary>
    internal static IEnumerable<string> Base64Forms(byte[] bytes)
    {
        for (var offset = 0; offset < 3; offset++)
        {
            var padded = new byte[offset + bytes.Length];
            bytes.CopyTo(padded, offset);
            var encoded = Convert.ToBase64String(padded);

            // Character k covers bits [6k, 6k + 6): it is the key's alone when it starts at or after the prefix's 8 × offset
            // bits and ends at or before the key's last bit.
            var first = ((8 * offset) + 5) / 6;
            var end = 8 * (offset + bytes.Length) / 6;
            if (end > first)
            {
                yield return encoded[first..end];
            }
        }
    }
}
