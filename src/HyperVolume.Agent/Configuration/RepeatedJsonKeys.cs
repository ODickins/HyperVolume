using System.Text;
using System.Text.Json;

namespace HyperVolume.Agent.Configuration;

/// <summary>
/// Names the first property that a settings file repeats in one object. <see cref="System.Text.Json.Nodes.JsonObject"/>
/// only throws "An item with the same key has already been added" (an <see cref="ArgumentException"/>, not a parse
/// error) without saying where; this scans the same bytes with the same reader options to say which key and where.
/// </summary>
public static class RepeatedJsonKeys
{
    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed class Frame(bool isArray, string path)
    {
        public bool IsArray { get; } = isArray;

        public string Path { get; } = path;

        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        public int Index { get; set; } = -1;

        public string? Property { get; set; }
    }

    /// <summary>
    /// The path of the first repeated property (e.g. <c>schemaVersion</c>, <c>Pools.Overrides[0].Name</c>), or null
    /// when every object's keys are unique or the bytes aren't readable JSON (the parser reports that).
    /// </summary>
    public static string? FindFirst(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, ReaderOptions);
        var stack = new Stack<Frame>();
        try
        {
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                        stack.Push(new Frame(reader.TokenType == JsonTokenType.StartArray, ChildPath(stack)));
                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        stack.Pop();
                        break;
                    case JsonTokenType.PropertyName:
                        var frame = stack.Peek();
                        var name = reader.GetString()!;
                        if (!frame.Names.Add(name))
                        {
                            return Join(frame.Path, name);
                        }

                        frame.Property = name;
                        break;
                    default:
                        // A scalar value: inside an array it advances the index.
                        if (stack.TryPeek(out var current) && current.IsArray)
                        {
                            current.Index++;
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    /// <summary>The settings error for a file that repeats a key.</summary>
    public static string Describe(ReadOnlySpan<byte> json) => FindFirst(json) is { } path
        ? $"The file repeats the property '{path}' (each key may appear once per object)."
        : "The file repeats a property name (each key may appear once per object).";

    /// <summary>The path of the value that a container just opened at the top of <paramref name="stack"/> holds.</summary>
    private static string ChildPath(Stack<Frame> stack)
    {
        if (!stack.TryPeek(out var parent))
        {
            return "";
        }

        if (parent.IsArray)
        {
            parent.Index++;
            return $"{parent.Path}[{parent.Index}]";
        }

        return Join(parent.Path, parent.Property ?? "");
    }

    private static string Join(string path, string name) => path.Length == 0 ? name : new StringBuilder(path).Append('.').Append(name).ToString();
}
