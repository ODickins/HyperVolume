using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Support;

/// <summary>
/// A JSON file's masked copy: <see cref="Text"/> re-serialised indented (comments are lost), the original's SHA-256
/// (so it can be matched to <c>_hosts</c>' <c>appliedConfigHash</c> and the agent log), every property path whose value
/// was masked, and whether the original had comments.
/// </summary>
public sealed record MaskedJson(string Text, string SourceSha256, IReadOnlyList<string> MaskedPaths, bool HadComments);

/// <summary>
/// A file that isn't valid JSON: never copied raw (it might hold anything). Only its size, hash and where the parser
/// stopped (never the text there).
/// </summary>
public sealed record UnmaskableJson(long SizeBytes, string SourceSha256, long? LineNumber, long? BytePositionInLine);

public union MaskJsonResult(MaskedJson, UnmaskableJson);

/// <summary>
/// Masking of every JSON file the snapshot copies (decision 5, amendment 8). A property whose <em>name</em> has a secret
/// word as a whole segment (camelCase, PascalCase, <c>_</c>, <c>-</c> and <c>.</c> boundaries; <c>apiKey</c>,
/// <c>SasToken</c>, <c>connection_string</c>) has its value replaced: strings by <see cref="Masked"/>, anything else by
/// <c>null</c>. Only schema properties are checked: dictionary keys (<see cref="DictionaryPaths"/>: plan 04's
/// <c>LogLevels:Sources</c> prefixes like <c>HyperVolume.Agent.Auth.PoolKeyStore</c>, and <c>LogLevels:Hosts</c> host
/// names) are data, not names, and survive. Today no copied file holds a secret; the rule protects future fields.
/// </summary>
public static class SupportMasking
{
    public const string Masked = "***masked***";

    /// <summary>The secret words, matched against whole name segments (and, for the two-word ones, adjacent pairs).</summary>
    public static IReadOnlyList<string> SecretWords { get; } =
        ["key", "secret", "password", "passwd", "pwd", "passphrase", "token", "credential", "connectionstring", "apikey", "apitoken",
         "secretkey", "sas", "authorization", "bearer", "cookie"];

    /// <summary>Known non-secret names that would otherwise match (none of today's do; kept explicit for the tests).</summary>
    public static IReadOnlyList<string> AllowedNames { get; } = ["storageId", "appliedConfigHash", "schemaVersion"];

    /// <summary>
    /// Objects whose property names are dictionary keys, as name paths (case-insensitive; <c>*</c> = any one name).
    /// </summary>
    public static IReadOnlyList<string> DictionaryPaths { get; } = ["LogLevels.Sources", "LogLevels.Hosts", "LogLevels.Hosts.*.Sources"];

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        AllowDuplicateProperties = false,
    };

    /// <summary>Indented, no BOM, relaxed escaping: the agent's own JSON conventions.</summary>
    internal static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Masks <paramref name="content"/> (a JSON file's bytes, BOM or not).</summary>
    public static MaskJsonResult MaskJson(byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        var body = content.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? content.AsMemory(Encoding.UTF8.Preamble.Length) : content.AsMemory();
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body.Span, documentOptions: ParseOptions);

            // A duplicate property can surface lazily, on first access: walk the whole tree inside the try.
            var masked = new List<string>();
            Walk(root, [], masked);
            var text = root is null ? "null" : root.ToJsonString(WriteOptions);
            return new MaskedJson(text, hash, masked, HasComments(body.Span));
        }
        catch (JsonException ex)
        {
            return new UnmaskableJson(content.LongLength, hash, ex.LineNumber + 1, ex.BytePositionInLine);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return new UnmaskableJson(content.LongLength, hash, null, null);
        }
    }

    /// <summary>True when the property name has a secret word as a whole segment, and isn't in <see cref="AllowedNames"/>.</summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (AllowedNames.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var raw = RawSegments(name);
        var segments = raw.Select(r => r.ToLowerInvariant()).ToList();
        for (var i = 0; i < segments.Count; i++)
        {
            if (IsSecretWord(segments[i]) || (i + 1 < segments.Count && IsSecretWord(segments[i] + segments[i + 1])))
            {
                return true;
            }

            // A single-case run of words (authkey, PRIVATEKEY, client_secretvalue) can't be split by case: a secret word
            // anywhere in it counts (S5). Over-masking a name like "monkey" is the safe side.
            if (IsSingleCase(raw[i]) && SecretWords.Any(w => segments[i].Length > w.Length && segments[i].Contains(w, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A name's segments, lower case: split at any character that isn't a letter or digit, between a lower-case letter
    /// and an upper-case one, at the end of an acronym (<c>SASToken</c> → <c>sas</c>, <c>token</c>), and between letters
    /// and digits.
    /// </summary>
    public static IReadOnlyList<string> Segments(string name) => [.. RawSegments(name).Select(s => s.ToLowerInvariant())];

    /// <summary>All lower case or all upper case (no case boundary could split it).</summary>
    private static bool IsSingleCase(string segment) =>
        segment.All(c => !char.IsLetter(c) || char.IsLower(c)) || segment.All(c => !char.IsLetter(c) || char.IsUpper(c));

    /// <summary><see cref="Segments"/> in their original case.</summary>
    private static List<string> RawSegments(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var segments = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (current.Length > 0)
            {
                var previous = name[i - 1];
                var boundary = (char.IsLower(previous) && char.IsUpper(c))
                    || (char.IsLetter(previous) != char.IsLetter(c))
                    || (char.IsUpper(previous) && char.IsUpper(c) && i + 1 < name.Length && char.IsLower(name[i + 1]));
                if (boundary)
                {
                    Flush();
                }
            }

            current.Append(c);
        }

        Flush();
        return segments;

        void Flush()
        {
            if (current.Length > 0)
            {
                segments.Add(current.ToString());
                current.Clear();
            }
        }
    }

    /// <summary>A secret word, or its plural.</summary>
    private static bool IsSecretWord(string segment) =>
        SecretWords.Any(w => segment == w || segment == w + "s");

    private static void Walk(JsonNode? node, List<string> path, List<string> masked)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var isDictionary = IsDictionary(path);
                foreach (var name in obj.Select(p => p.Key).ToList())
                {
                    path.Add(name);
                    var value = obj[name];
                    if (!isDictionary && IsSecretName(name))
                    {
                        if (value is not null)
                        {
                            obj[name] = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? JsonValue.Create(Masked) : null;
                            masked.Add(Display(path));
                        }
                    }
                    else
                    {
                        Walk(value, path, masked);
                    }

                    path.RemoveAt(path.Count - 1);
                }

                break;
            }

            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    path.Add($"[{i}]");
                    Walk(array[i], path, masked);
                    path.RemoveAt(path.Count - 1);
                }

                break;
        }
    }

    /// <summary>True when the object at <paramref name="path"/> is a dictionary (its property names are data).</summary>
    private static bool IsDictionary(List<string> path)
    {
        foreach (var pattern in DictionaryPaths)
        {
            var parts = pattern.Split('.');
            if (parts.Length == path.Count && parts.Zip(path).All(p => p.First == "*" || string.Equals(p.First, p.Second, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private static string Display(List<string> path) =>
        string.Concat(path.Select((p, i) => p.StartsWith('[') || i == 0 ? p : "." + p));

    private static bool HasComments(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }
}
