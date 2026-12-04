using System.Text.Json;

namespace HyperVolume.Csi.Rules;

/// <summary><c>BLKGETSIZE64</c> on the busy-check fd.</summary>
public sealed record DeviceSize(long Bytes);

/// <summary>The device couldn't be opened, or the ioctl or a read failed.</summary>
public sealed record DeviceUnreadable(string Reason);

public union DeviceSizeResult(DeviceSize, DeviceUnreadable);

/// <summary>The first and last 1 MiB, read through the busy-check fd with <c>O_DIRECT</c>.</summary>
public enum EdgeCheck
{
    Zero,
    HasData,
    Unreadable,
}

/// <summary>A tool's exit code and standard output.</summary>
public sealed record ToolOutput(int ExitCode, string Stdout);

/// <summary>Everything the format decision looks at (design §7, "Format only when all hold").</summary>
/// <param name="Size">Check 1: <c>BLKGETSIZE64</c>.</param>
/// <param name="ExpectedSizeBytes">The agent's <c>virtualSizeBytes</c>.</param>
/// <param name="Edges">Check 2: first/last MiB.</param>
/// <param name="Blkid">Check 3: <c>blkid -p -o export &lt;dev&gt;</c>.</param>
/// <param name="Wipefs">Check 4: <c>wipefs -n -J &lt;dev&gt;</c>.</param>
/// <param name="FsType">The requested filesystem (already validated by <see cref="CapabilityRules"/>).</param>
/// <param name="ShutdownStarted">SIGTERM has been received: no mkfs may start.</param>
public sealed record FormatInputs(
    DeviceSizeResult Size,
    long ExpectedSizeBytes,
    EdgeCheck Edges,
    ToolOutput Blkid,
    ToolOutput Wipefs,
    string FsType,
    bool ShutdownStarted);

/// <summary>The device is blank by every check: make <paramref name="FsType"/> (never with <c>-f</c>/<c>-F</c>).</summary>
public sealed record FormatNew(string FsType);

/// <summary>The device already holds the requested filesystem: mount it.</summary>
public sealed record MountExisting(string FsType);

public enum FormatRefusal
{
    /// <summary>Open, <c>BLKGETSIZE64</c> or the edge reads failed.</summary>
    DeviceUnreadable,

    /// <summary>The block device isn't <c>virtualSizeBytes</c> long: not (or not yet) the disk the agent attached.</summary>
    SizeMismatch,

    /// <summary>A filesystem (or other signature) of another type.</summary>
    WrongFsType,

    /// <summary>Data that isn't the requested filesystem and isn't blank (partition table, unknown data, an interrupted mkfs).</summary>
    UnknownData,

    /// <summary><c>blkid</c> exited with something other than 0 or 2, or its output couldn't be parsed.</summary>
    BlkidFailed,

    /// <summary><c>wipefs</c> didn't exit 0 (exit 1 with empty output = it couldn't open the device), or its JSON didn't parse.</summary>
    WipefsFailed,

    /// <summary>The device is blank but shutdown has started: no mkfs.</summary>
    ShuttingDown,
}

/// <summary>Neither format nor mount.</summary>
public sealed record RefuseDevice(FormatRefusal Kind, string Reason)
{
    public bool IsWrongFsType => Kind == FormatRefusal.WrongFsType;
}

public union FormatDecision(FormatNew, MountExisting, RefuseDevice);

/// <summary>
/// Design §7: format only when (1) the size equals <c>virtualSizeBytes</c>, (2) the first and last MiB are zeros,
/// (3) <c>blkid -p</c> exits exactly 2 (nothing found), (4) <c>wipefs -n -J</c> exits 0 with <c>"signatures": []</c>, and
/// shutdown hasn't started. The requested filesystem already on the device → mount it; anything else → refuse.
/// </summary>
public static class FormatRules
{
    /// <summary><c>blkid</c>: found something.</summary>
    public const int BlkidFound = 0;

    /// <summary><c>blkid</c>: nothing found (also its answer for a device it can't open, which check 1 rules out).</summary>
    public const int BlkidNothingFound = 2;

    public static FormatDecision Decide(FormatInputs inputs)
    {
        // 1. Size, on the fd we hold. This also guards blkid's exit 2 for a device it couldn't open: we just opened it.
        switch (inputs.Size.Value)
        {
            case DeviceUnreadable unreadable:
                return new RefuseDevice(FormatRefusal.DeviceUnreadable, $"the device can't be read: {unreadable.Reason}");
            case DeviceSize size when size.Bytes != inputs.ExpectedSizeBytes:
                return new RefuseDevice(
                    FormatRefusal.SizeMismatch,
                    $"the device is {size.Bytes} bytes; the volume is {inputs.ExpectedSizeBytes} bytes");
        }

        // 3. blkid: 0 = something there (mount it if it's ours, else refuse), 2 = nothing, anything else = refuse.
        switch (inputs.Blkid.ExitCode)
        {
            case BlkidFound:
                return DecideFound(inputs);
            case BlkidNothingFound:
                break;
            default:
                return new RefuseDevice(FormatRefusal.BlkidFailed, $"blkid -p exited with {inputs.Blkid.ExitCode}");
        }

        // 2. Edges: data with no signature blkid knows is what an interrupted mkfs leaves.
        switch (inputs.Edges)
        {
            case EdgeCheck.Unreadable:
                return new RefuseDevice(FormatRefusal.DeviceUnreadable, "the first or last MiB of the device can't be read");
            case EdgeCheck.HasData:
                return new RefuseDevice(
                    FormatRefusal.UnknownData,
                    "the device has data in its first or last MiB but no signature blkid recognises (unknown data or an interrupted mkfs); see the runbook");
        }

        // 4. wipefs: exit 1 with empty output means it couldn't open the device. Empty output is never "blank".
        if (inputs.Wipefs.ExitCode != 0)
        {
            return new RefuseDevice(FormatRefusal.WipefsFailed, $"wipefs -n exited with {inputs.Wipefs.ExitCode}");
        }

        switch (WipefsJson.Parse(inputs.Wipefs.Stdout).Value)
        {
            case WipefsParseFailure failure:
                return new RefuseDevice(FormatRefusal.WipefsFailed, $"wipefs -n -J output couldn't be read: {failure.Reason}");
            case WipefsReport { Signatures.Count: > 0 } report:
                return new RefuseDevice(
                    FormatRefusal.UnknownData,
                    $"wipefs finds signatures blkid doesn't report ({string.Join(", ", report.Signatures.Select(s => s.Type ?? "?"))})");
        }

        if (inputs.ShutdownStarted)
        {
            return new RefuseDevice(FormatRefusal.ShuttingDown, "the driver is shutting down; mkfs isn't started");
        }

        return new FormatNew(inputs.FsType);
    }

    private static FormatDecision DecideFound(FormatInputs inputs)
    {
        switch (BlkidExport.Parse(inputs.Blkid.Stdout).Value)
        {
            case BlkidParseFailure failure:
                return new RefuseDevice(FormatRefusal.BlkidFailed, $"blkid -p output couldn't be read: {failure.Reason}");
            case BlkidProbe { Type: { } type } when type == inputs.FsType:
                return new MountExisting(type);
            case BlkidProbe { Type: { } type }:
                return new RefuseDevice(
                    FormatRefusal.WrongFsType,
                    $"the device holds {type}; {inputs.FsType} was requested (it is never reformatted)");
            case BlkidProbe { PartitionTableType: { } table }:
                return new RefuseDevice(FormatRefusal.UnknownData, $"the device has a {table} partition table");
            default:
                return new RefuseDevice(FormatRefusal.UnknownData, "blkid found something on the device that isn't a filesystem");
        }
    }
}

/// <summary><c>blkid -p -o export</c>: <c>KEY=value</c> lines.</summary>
public sealed record BlkidProbe(IReadOnlyDictionary<string, string> Values)
{
    /// <summary><c>TYPE</c>: the filesystem or other signature (xfs, ext4, swap, LVM2_member, …).</summary>
    public string? Type => Values.GetValueOrDefault("TYPE");

    /// <summary><c>PTTYPE</c>: a partition table (gpt, dos).</summary>
    public string? PartitionTableType => Values.GetValueOrDefault("PTTYPE");

    /// <summary><c>USAGE</c>: filesystem, raid, crypto, other.</summary>
    public string? Usage => Values.GetValueOrDefault("USAGE");
}

public sealed record BlkidParseFailure(string Reason);

public union BlkidParseResult(BlkidProbe, BlkidParseFailure);

public static class BlkidExport
{
    /// <summary>
    /// Every non-empty line must be <c>KEY=value</c> with an upper-case key; blkid escapes special characters in values
    /// with a backslash, which is removed. A repeated key, or a line that isn't <c>KEY=value</c>, fails the parse.
    /// </summary>
    public static BlkidParseResult Parse(string? stdout)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in (stdout ?? "").Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !line[..eq].All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                return new BlkidParseFailure("a line isn't KEY=value");
            }

            if (!values.TryAdd(line[..eq], Unescape(line[(eq + 1)..])))
            {
                return new BlkidParseFailure($"{line[..eq]} appears twice");
            }
        }

        return new BlkidProbe(values);
    }

    private static string Unescape(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
        {
            return value;
        }

        var builder = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
            }

            builder.Append(value[i]);
        }

        return builder.ToString();
    }
}

/// <summary>One <c>wipefs -J</c> signature.</summary>
public sealed record WipefsSignature(string? Device, string? Offset, string? Type);

/// <summary>The parsed <c>{"signatures": [...]}</c>.</summary>
public sealed record WipefsReport(IReadOnlyList<WipefsSignature> Signatures);

public sealed record WipefsParseFailure(string Reason);

public union WipefsParseResult(WipefsReport, WipefsParseFailure);

public static class WipefsJson
{
    /// <summary>A JSON object with a <c>signatures</c> array of objects; anything else (empty output included) fails.</summary>
    public static WipefsParseResult Parse(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return new WipefsParseFailure("empty output");
        }

        try
        {
            using var document = JsonDocument.Parse(stdout);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("signatures", out var signatures)
                || signatures.ValueKind != JsonValueKind.Array)
            {
                return new WipefsParseFailure("no \"signatures\" array");
            }

            var list = new List<WipefsSignature>();
            foreach (var item in signatures.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    return new WipefsParseFailure("a signature isn't an object");
                }

                list.Add(new WipefsSignature(Text(item, "device"), Text(item, "offset"), Text(item, "type")));
            }

            return new WipefsReport(list);
        }
        catch (JsonException ex)
        {
            return new WipefsParseFailure($"invalid JSON ({ex.Message})");
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
