using System.Globalization;
using System.Text;
using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Support;

/// <summary>Formatting the snapshot's text files share: fixed-column tables, sizes, times.</summary>
public static class SupportText
{
    /// <summary>
    /// A table: each column as wide as its widest cell (names are never truncated), two spaces between columns, no
    /// trailing spaces. Every cell has its control characters escaped (names come from the file system and VMs).
    /// </summary>
    public static string Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var all = new List<IReadOnlyList<string>> { headers };
        all.AddRange(rows.Select(r => (IReadOnlyList<string>)[.. r.Select(c => ControlChars.Escape(c))]));
        var widths = Enumerable.Range(0, headers.Count).Select(i => all.Max(r => i < r.Count ? r[i].Length : 0)).ToArray();
        var text = new StringBuilder();
        foreach (var row in all)
        {
            var line = new StringBuilder();
            for (var i = 0; i < headers.Count; i++)
            {
                var cell = i < row.Count ? row[i] : "";
                line.Append(i == headers.Count - 1 ? cell : cell.PadRight(widths[i] + 2));
            }

            text.Append(line.ToString().TrimEnd()).Append('\n');
        }

        return text.ToString();
    }

    /// <summary><c>20 GiB</c>, <c>3.1 GiB</c>, <c>512 MiB</c>, <c>12 KiB</c>, <c>100 B</c>.</summary>
    public static string Size(long? bytes)
    {
        if (bytes is not { } b)
        {
            return "-";
        }

        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = b;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var format = unit == 0 || value >= 10 || Math.Abs(value - Math.Round(value)) < 0.05 ? "0" : "0.0";
        return value.ToString(format, CultureInfo.InvariantCulture) + " " + units[unit];
    }

    /// <summary>ISO-8601 UTC to the second: <c>2026-12-04T10:42:13Z</c>.</summary>
    public static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>A time near <paramref name="now"/>: <c>10:42:13Z</c> on the same UTC day, else <c>2026-12-03 23:59:58Z</c>.</summary>
    public static string Near(DateTimeOffset time, DateTimeOffset now) =>
        time.UtcDateTime.Date == now.UtcDateTime.Date
            ? time.UtcDateTime.ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture)
            : time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary><c>18s</c>, <c>9m11s</c>, <c>2h05m</c>, <c>3d04h</c>; negative ages (a clock ahead) as <c>-12s</c>.</summary>
    public static string Age(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
        {
            return "-" + Age(-age);
        }

        return age.TotalSeconds < 60 ? $"{(int)age.TotalSeconds}s"
            : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes}m{age.Seconds:00}s"
            : age.TotalHours < 24 ? $"{(int)age.TotalHours}h{age.Minutes:00}m"
            : $"{(int)age.TotalDays}d{age.Hours:00}h";
    }
}
