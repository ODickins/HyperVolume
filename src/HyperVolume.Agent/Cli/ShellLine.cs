namespace HyperVolume.Agent.Cli;

/// <summary>A line typed at the <c>hypervolume&gt;</c> prompt, split into arguments.</summary>
public sealed record ShellArguments(string[] Arguments);

/// <summary>A line that can't be split (an unclosed quote).</summary>
public sealed record ShellLineError(string Message);

public union ShellLineResult(ShellArguments, ShellLineError);

/// <summary>
/// Splits a line typed at the interactive console the way an admin expects from PowerShell or cmd: spaces and tabs
/// separate arguments; <c>"…"</c> and <c>'…'</c> group (the quotes are removed, and quotes of the other kind inside
/// are literal); a doubled quote inside its own kind of quotes is one literal quote (<c>"say ""hi"""</c>). Backslashes
/// are always literal, so <c>C:\ClusterStorage\Volume1\</c> and <c>"C:\x\"</c> arrive as typed (unlike the
/// process command line, where <c>\"</c> escapes a quote). A quoted empty string (<c>""</c>) is an empty argument.
/// </summary>
public static class ShellLine
{
    public static ShellLineResult Split(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var arguments = new List<string>();
        var current = new System.Text.StringBuilder();
        var inArgument = false;
        char? quote = null;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quote is { } open)
            {
                if (c != open)
                {
                    current.Append(c);
                }
                else if (i + 1 < line.Length && line[i + 1] == open)
                {
                    current.Append(open);
                    i++;
                }
                else
                {
                    quote = null;
                }

                continue;
            }

            switch (c)
            {
                case ' ' or '\t':
                    if (inArgument)
                    {
                        arguments.Add(current.ToString());
                        current.Clear();
                        inArgument = false;
                    }

                    break;
                case '"' or '\'':
                    quote = c;
                    inArgument = true;
                    break;
                default:
                    current.Append(c);
                    inArgument = true;
                    break;
            }
        }

        if (quote is { } unclosed)
        {
            return new ShellLineError($"The line has an unclosed {unclosed} quote.");
        }

        if (inArgument)
        {
            arguments.Add(current.ToString());
        }

        return new ShellArguments([.. arguments]);
    }
}
