using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Pools;
using Serilog.Events;

namespace HyperVolume.Agent.Tests;

/// <summary><see cref="CliText"/>, <see cref="CliWriter"/>, <see cref="CliStyle"/> and <see cref="ControlChars"/>.</summary>
public sealed class CliTextTests
{
    private const string Esc = "\u001b";

    public static TheoryData<string, CliStyle> NamedStyles() => new()
    {
        { nameof(CliStyle.Error), CliStyle.Error },
        { nameof(CliStyle.ErrorText), CliStyle.ErrorText },
        { nameof(CliStyle.Warning), CliStyle.Warning },
        { nameof(CliStyle.WarningText), CliStyle.WarningText },
        { nameof(CliStyle.Success), CliStyle.Success },
        { nameof(CliStyle.Info), CliStyle.Info },
        { nameof(CliStyle.Label), CliStyle.Label },
        { nameof(CliStyle.Value), CliStyle.Value },
        { nameof(CliStyle.Secret), CliStyle.Secret },
        { nameof(CliStyle.Command), CliStyle.Command },
        { nameof(CliStyle.Heading), CliStyle.Heading },
        { nameof(CliStyle.Dim), CliStyle.Dim },
        { nameof(CliStyle.Setting), CliStyle.Setting },
        { nameof(CliStyle.LogComponent), CliStyle.LogComponent },
        { nameof(CliStyle.LogMatch), CliStyle.LogMatch },
    };

    private static string Write(TextWriter writer, StringWriter inner, Action<TextWriter> write)
    {
        write(writer);
        writer.Flush();
        return inner.ToString();
    }

    [Theory]
    [MemberData(nameof(NamedStyles))]
    public void EachStyle_InColour_IsItsSgrTheTextAndAReset(string name, CliStyle style)
    {
        var inner = new StringWriter();

        var text = Write(new CliWriter(inner, colour: true), inner, w => w.Write(style, "text"));

        Assert.False(string.IsNullOrEmpty(style.Sgr), name);
        Assert.Equal($"{Esc}[{style.Sgr}mtext{Esc}[0m", text);
    }

    [Theory]
    [MemberData(nameof(NamedStyles))]
    public void EachStyle_WithoutColour_OrOnAnyOtherWriter_IsExactlyTheText(string name, CliStyle style)
    {
        var inner = new StringWriter();
        var bare = new StringWriter();

        Assert.Equal("text\n", Write(new CliWriter(inner, colour: false), inner, w => w.WriteLine(style, "text")).ReplaceLineEndings("\n"));
        Assert.Equal("text\n", Write(bare, bare, w => w.WriteLine(style, "text")).ReplaceLineEndings("\n"));
        Assert.NotNull(name);
    }

    [Fact]
    public void Path_IsDeliberatelyUnstyled_EvenInColour()
    {
        var inner = new StringWriter();

        Assert.Equal(@"C:\ClusterStorage\Volume1", Write(new CliWriter(inner, colour: true), inner, w => w.Write(CliStyle.Path, @"C:\ClusterStorage\Volume1")));
    }

    [Fact]
    public void Palette_IsSixteenColoursOnly_WithTheOneFatalBackground()
    {
        // LogMatch is inverse video (7): not a colour, the one exception.
        Assert.Equal("7", CliStyle.LogMatch.Sgr);
        foreach (var style in NamedStyles().Select(row => (CliStyle)row[1]).Where(s => s != CliStyle.LogMatch))
        {
            foreach (var code in style.Sgr.Split(';').Select(int.Parse))
            {
                Assert.True(code is 1 or 2 or (>= 30 and <= 37 and not 34) or (>= 90 and <= 97), $"SGR {code} in {style.Sgr}");
            }
        }

        Assert.Equal("1;97;41", CliStyle.LogLevel(LogEventLevel.Fatal).Sgr);
        Assert.Equal(CliStyle.Info, CliStyle.LogLevel(LogEventLevel.Information));
        Assert.Equal(CliStyle.Warning, CliStyle.LogLevel(LogEventLevel.Warning));
        Assert.Equal(CliStyle.Error, CliStyle.LogLevel(LogEventLevel.Error));
        Assert.Equal(CliStyle.Dim, CliStyle.LogLevel(LogEventLevel.Debug));
    }

    [Fact]
    public void LogKind_IsStable_CaseInsensitive_AndFromItsOwnPalette()
    {
        foreach (var kind in new[] { "agent", "audit", "csi-bridge", "x" })
        {
            Assert.Equal(CliStyle.LogKind(kind), CliStyle.LogKind(kind.ToUpperInvariant()));
            Assert.Contains(CliStyle.LogKind(kind).Sgr, new[] { "95", "35", "36", "97" });
        }
    }

    [Fact]
    public void KeyValue_PadsTheLabelExactlyAsTheOldLiterals()
    {
        var bare = new StringWriter();
        var inner = new StringWriter();
        var coloured = new CliWriter(inner, colour: true);

        bare.KeyValue("Pool:", "x", pad: 10);
        coloured.KeyValue("Pool:", "x", pad: 10);

        Assert.Equal("Pool:     x\n", bare.ToString().ReplaceLineEndings("\n"));
        Assert.Equal($"{Esc}[2mPool:{Esc}[0m     {Esc}[1mx{Esc}[0m\n", inner.ToString().ReplaceLineEndings("\n"));
        Assert.Equal("Pool:     x\n", Golden.StripSgr(inner.ToString()).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void LeadLines_KeepTheirExactText()
    {
        var bare = new StringWriter();
        bare.ErrorLine("Refused:", "no.");
        bare.WarningLine("careful.");
        bare.CommandLine("  ", "kubectl get pods");

        Assert.Equal("Refused: no.\nWARNING: careful.\n  kubectl get pods\n", bare.ToString().ReplaceLineEndings("\n"));
    }

    [Fact]
    public void NoLine_EverEndsWithAnOpenStyle_EvenForStyledTextWithLineBreaks()
    {
        var inner = new StringWriter();
        var writer = new CliWriter(inner, colour: true);

        writer.Write(CliStyle.ErrorText, "first\r\nsecond\nthird");
        writer.Line(CliSpan.Warning("WARNING:"), CliSpan.Plain(" "), CliSpan.WarningText("x"));
        writer.KeyValue("Key:", "abc", CliStyle.Secret, 10);

        Golden.AssertNoOpenStyleAtLineEnd(inner.ToString());
        Assert.Equal($"first\r\nsecond\nthirdWARNING: x{Environment.NewLine}Key:      abc{Environment.NewLine}", Golden.StripSgr(inner.ToString()));
    }

    [Fact]
    public void Golden_DetectsAStyleLeftOpenAtALineEnd() =>
        Assert.ThrowsAny<Exception>(() => Golden.AssertNoOpenStyleAtLineEnd($"{Esc}[91mred\nmore{Esc}[0m"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UntrustedValues_HaveEveryControlCharacterEscaped_InBothModes(bool colour)
    {
        const string vmName = "vm\u001b[2Jx\ty\nz\u009b31m";
        var inner = new StringWriter();
        var writer = new CliWriter(inner, colour);

        writer.Line(CliSpan.Plain("VM '"), CliSpan.Untrusted(vmName, CliStyle.Value), CliSpan.Plain("'"));
        writer.WriteValue(vmName);
        writer.WriteLine();

        var text = Golden.StripSgr(inner.ToString());
        Assert.DoesNotContain(Esc, text, StringComparison.Ordinal);
        Assert.DoesNotContain("\t", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u009b", text, StringComparison.Ordinal);
        Assert.Equal("VM 'vm\\u001B[2Jx\\u0009y\\u000Az\\u009B31m'\nvm\\u001B[2Jx\\u0009y\\u000Az\\u009B31m\n", text.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void UntrustedValues_AreEscaped_EvenOnABareWriter()
    {
        var bare = new StringWriter();

        bare.Line(CliSpan.Untrusted("a\u001b[31mb"));

        Assert.Equal("a\\u001B[31mb", bare.ToString().TrimEnd('\r', '\n'));
    }

    [Fact]
    public void LiteralText_IsWrittenAsIs_OnABareWriter()
    {
        var bare = new StringWriter();

        bare.Line(CliSpan.Plain("a\tb"), CliSpan.Value("c"));

        Assert.Equal("a\tbc", bare.ToString().TrimEnd('\r', '\n'));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CliWriter_EscapesControlCharactersInEverything_ButKeepsLineBreaks(bool colour)
    {
        var inner = new StringWriter();
        var writer = new CliWriter(inner, colour);

        writer.WriteLine("plain \u001b[2J line");
        writer.Write("carriage\rreturn");
        writer.Write('\u0007');
        writer.Write('\n');
        writer.WriteLine(42);
        writer.WriteLine('c');
        writer.WriteLine("abc".ToCharArray());
        writer.Write("x\r\ny".ToCharArray(), 0, 4);
        writer.WriteLine();
        writer.WriteLine("span\u0085".AsSpan());
        writer.Flush();

        var nl = Environment.NewLine;
        Assert.Equal(
            $"plain \\u001B[2J line{nl}carriage\\u000Dreturn\\u0007\n42{nl}c{nl}abc{nl}x\r\ny{nl}span\\u0085{nl}",
            inner.ToString());
    }

    [Fact]
    public void ControlChars_EscapesC0C1AndDel_NotOtherText()
    {
        Assert.Equal("\\u0000\\u001F\\u007F\\u0080\\u009F é → 日本", ControlChars.Escape("\u0000\u001f\u007f\u0080\u009f é → 日本"));
        Assert.Equal("", ControlChars.Escape(null));
        Assert.Equal("plain", ControlChars.Escape("plain"));
    }

    [Theory]
    [InlineData("Usage:")]
    [InlineData("Usage: HyperVolume.Agent.exe config validate <path>")]
    [InlineData("Usage (--pool is optional; omit it for the default pool, never '--pool _default'):")]
    [InlineData("  HyperVolume.Agent.exe auth init [--pool <name>]                 Create the pool folder and its key (in _keys) if missing.")]
    [InlineData("  HyperVolume.Agent.exe pool remove-pattern <name> <pattern>")]
    [InlineData("                                  A lower limit than the pool already uses is refused unless --force.")]
    [InlineData("")]
    public void UsageLine_KeepsTheTextExactly_AndStylesTheCommand(string line)
    {
        var bare = new StringWriter();
        var inner = new StringWriter();

        bare.UsageLine(line);
        new CliWriter(inner, colour: true).UsageLine(line);

        Assert.Equal(line + Environment.NewLine, bare.ToString());
        Assert.Equal(line + Environment.NewLine, Golden.StripSgr(inner.ToString()));
        if (line.Contains("HyperVolume.Agent.exe", StringComparison.Ordinal))
        {
            var command = line[line.IndexOf("HyperVolume.Agent.exe", StringComparison.Ordinal)..].Split("  ")[0];
            Assert.Contains(Golden.Styled(CliStyle.Command, command), inner.ToString(), StringComparison.Ordinal);
        }
    }

    public static TheoryData<long?, long?, int?, bool> LimitCombinations()
    {
        var data = new TheoryData<long?, long?, int?, bool>();
        foreach (var quota in new long?[] { null, 50 })
        {
            foreach (var maxVolume in new long?[] { null, 20 })
            {
                foreach (var maxVolumes in new int?[] { null, 9 })
                {
                    foreach (var suspended in new[] { false, true })
                    {
                        data.Add(quota, maxVolume, maxVolumes, suspended);
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LimitCombinations))]
    public void LimitSpans_AreDescribeLimits_AndTheOldText(long? quota, long? maxVolume, int? maxVolumes, bool suspended)
    {
        var pool = new PoolInfo("p", IsDefault: false, quota, maxVolume, maxVolumes, suspended);
        var spans = PoolCommand.LimitSpans(pool);

        Assert.Equal(PoolCommand.DescribeLimits(pool), string.Concat(spans.Select(s => s.Text)));
        // The text before styles existed, byte for byte (the audit log and the integration guide quote it).
        Assert.Equal(
            $"quota {(quota is { } q ? $"{q} GiB" : "unlimited")}, max volume {(maxVolume is { } m ? $"{m} GiB" : "no cap")}, "
            + $"max volumes {(maxVolumes is { } n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : "no limit")}, {(suspended ? "SUSPENDED" : "not suspended")}",
            PoolCommand.DescribeLimits(pool));
        // Only the value words are styled; the setting names and commas are plain.
        Assert.All(spans.Where(s => s.Style is null), s => Assert.Matches("^(quota |, max volume |, max volumes |, )$", s.Text));
        Assert.Equal(suspended ? CliStyle.WarningText : CliStyle.Setting, spans[^1].Style);
        Assert.Equal(quota is null ? CliStyle.Setting : CliStyle.Value, spans[1].Style);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnexpectedException_IsWrittenInFullThroughTheEscapingWriter_ExitOne(bool colour)
    {
        var inner = new StringWriter();
        var error = new CliWriter(inner, colour);

        var code = await CommandLine.RunGuardedAsync(() => throw new InvalidOperationException("boom \u001b[2J from 'vm\u0007'"), error);

        var text = Golden.StripSgr(inner.ToString());
        Assert.Equal(CommandLine.ExitUnexpected, code);
        Assert.StartsWith("System.InvalidOperationException: boom \\u001B[2J from 'vm\\u0007'", text, StringComparison.Ordinal);
        Assert.Contains("RunGuardedAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[2J", inner.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", inner.ToString(), StringComparison.Ordinal);
        Golden.AssertNoOpenStyleAtLineEnd(inner.ToString());
    }

    [Fact]
    public async Task RunGuarded_PassesTheCommandsExitCodeThrough()
    {
        var error = new StringWriter();

        Assert.Equal(2, await CommandLine.RunGuardedAsync(() => Task.FromResult(2), error));
        Assert.Empty(error.ToString());
    }
}
