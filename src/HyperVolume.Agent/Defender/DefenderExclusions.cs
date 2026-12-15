using System.Text.Json;
using System.Text.Json.Nodes;

namespace HyperVolume.Agent.Defender;

/// <summary>The VHDX root is one of Defender's exclusions as it stands.</summary>
public sealed record ExcludedExactly(string Entry);

/// <summary>A parent folder of the VHDX root is excluded, which covers it.</summary>
public sealed record ExcludedByParent(string Entry);

/// <summary>No exclusion covers the VHDX root.</summary>
public sealed record NotExcluded;

public union ExclusionCoverage(ExcludedExactly, ExcludedByParent, NotExcluded);

/// <summary>How folder paths are compared with Defender's exclusions (pure).</summary>
public static class DefenderPaths
{
    /// <summary>
    /// A path in the form compared: environment variables expanded (Defender allows them in exclusions), full path, trailing
    /// separator trimmed (a drive root keeps its own). Null for a path with wildcards (Defender's own matching would decide;
    /// it is never counted as covering the root) or one that isn't a valid path.
    /// </summary>
    public static string? Normalise(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        if (expanded.IndexOfAny(['*', '?']) >= 0)
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(expanded));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>The same folder, compared case-insensitively after <see cref="Normalise"/>.</summary>
    public static bool Same(string a, string b) =>
        Normalise(a) is { } left && Normalise(b) is { } right && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="exclusions"/> cover <paramref name="root"/>: an entry equal to it (preferred), or one naming a
    /// parent folder of it. Wildcard entries and file-extension or process exclusions (other preferences) never count.
    /// </summary>
    public static ExclusionCoverage Coverage(string root, IEnumerable<string> exclusions)
    {
        ArgumentNullException.ThrowIfNull(exclusions);
        if (Normalise(root) is not { } target)
        {
            return new NotExcluded();
        }

        ExcludedByParent? parent = null;
        foreach (var entry in exclusions)
        {
            if (Normalise(entry) is not { } candidate)
            {
                continue;
            }

            if (string.Equals(candidate, target, StringComparison.OrdinalIgnoreCase))
            {
                return new ExcludedExactly(entry);
            }

            if (parent is null && IsParent(candidate, target))
            {
                parent = new ExcludedByParent(entry);
            }
        }

        return parent is null ? new NotExcluded() : parent;
    }

    private static bool IsParent(string parent, string child)
    {
        if (!child.StartsWith(parent, StringComparison.OrdinalIgnoreCase) || child.Length <= parent.Length)
        {
            return false;
        }

        // A drive root (C:\) keeps its separator; otherwise the next character must be one.
        return IsSeparator(parent[^1]) || IsSeparator(child[parent.Length]);
    }

    private static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;
}

/// <summary>The record as read.</summary>
public sealed record DefenderRecordRead(IReadOnlyList<string> AddedExclusionPaths);

/// <summary>The record exists but isn't valid JSON of the expected shape, or can't be read.</summary>
public sealed record DefenderRecordUnreadable(string Reason);

public union DefenderRecordResult(DefenderRecordRead, DefenderRecordUnreadable);

/// <summary>The record was written (or removed, when empty).</summary>
public sealed record DefenderRecordSaved;

public sealed record DefenderRecordSaveFailed(string Reason);

public union DefenderRecordSaveResult(DefenderRecordSaved, DefenderRecordSaveFailed);

/// <summary>
/// <c>defender.json</c> beside agent.json (<c>%ProgramData%\HyperVolume</c>, SYSTEM + Administrators only):
/// <c>{ "addedExclusionPaths": [ … ] }</c>, the exclusions HyperVolume itself added, so <c>defender remove</c> (and the
/// MSI's uninstall) removes only those, never one an administrator added. Written atomically (temp file + move); removed
/// when it would be empty. A missing file is an empty record.
/// </summary>
public static class DefenderRecord
{
    public const string FileName = "defender.json";
    private const string PropertyName = "addedExclusionPaths";

    public static string PathFor(string settingsPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, FileName);

    public static DefenderRecordResult Read(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DefenderRecordRead([]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DefenderRecordUnreadable(ex.Message);
        }

        try
        {
            if (JsonNode.Parse(text) is not JsonObject root)
            {
                return new DefenderRecordUnreadable("it isn't a JSON object");
            }

            if (!root.TryGetPropertyValue(PropertyName, out var node) || node is null)
            {
                return new DefenderRecordRead([]);
            }

            if (node is not JsonArray array || array.Any(item => item is not JsonValue value || !value.TryGetValue<string>(out _)))
            {
                return new DefenderRecordUnreadable($"'{PropertyName}' isn't an array of strings");
            }

            return new DefenderRecordRead(array.Select(item => item!.GetValue<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).ToList());
        }
        catch (JsonException ex)
        {
            return new DefenderRecordUnreadable(ex.Message);
        }
    }

    public static DefenderRecordSaveResult Write(string path, IReadOnlyList<string> addedExclusionPaths)
    {
        ArgumentNullException.ThrowIfNull(addedExclusionPaths);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (addedExclusionPaths.Count == 0)
            {
                File.Delete(path);
                return new DefenderRecordSaved();
            }

            var document = new JsonObject { [PropertyName] = new JsonArray([.. addedExclusionPaths.Select(p => (JsonNode)JsonValue.Create(p))]) };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, document.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
            File.Move(temp, path, overwrite: true);
            return new DefenderRecordSaved();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DefenderRecordSaveFailed(ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a leftover temp file holds only paths.
            }
        }
    }
}
