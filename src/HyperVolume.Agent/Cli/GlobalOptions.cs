namespace HyperVolume.Agent.Cli;

/// <summary>
/// Options for the whole exe, given <strong>before</strong> the command: <c>HyperVolume.Agent.exe --no-color pool list</c>.
/// Only leading arguments are looked at. The same text after the command is left to the command: it may be a literal
/// value (<c>pool set x --description --no-color</c>, <c>pool resolve --notes "--no-color"</c>, a pattern, a path).
/// </summary>
public static class GlobalOptions
{
    /// <summary>Plain output, no colour (as <c>NO_COLOR</c>). Both spellings have equal standing.</summary>
    public const string NoColourFlag = "--no-colour";

    /// <summary>The same as <see cref="NoColourFlag"/>.</summary>
    public const string NoColorFlag = "--no-color";

    /// <summary>Removes the leading global options (any case, repeated or not) and says which were given.</summary>
    public static (bool NoColour, string[] Arguments) Strip(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var start = 0;
        while (start < args.Length && IsNoColour(args[start]))
        {
            start++;
        }

        return (start > 0, args[start..]);
    }

    private static bool IsNoColour(string argument) =>
        string.Equals(argument, NoColorFlag, StringComparison.OrdinalIgnoreCase)
        || string.Equals(argument, NoColourFlag, StringComparison.OrdinalIgnoreCase);
}
