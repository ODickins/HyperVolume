using HyperVolume.Agent.Cli;

namespace HyperVolume.Agent.Tests;

/// <summary>When the admin commands' output is coloured (<see cref="ConsoleColourSupport"/>), and the global <c>--no-color</c>.</summary>
public sealed class ConsoleColourSupportTests
{
    /// <summary>Console modes under test control: which streams can get VT, and what was restored.</summary>
    private sealed class FakeVt(params ConsoleStream[] capable) : IConsoleVt
    {
        public List<(ConsoleStream Stream, uint Mode)> Restored { get; } = [];

        public bool TryEnable(ConsoleStream stream, out uint originalMode)
        {
            originalMode = stream == ConsoleStream.Output ? 1u : 2u;
            return capable.Contains(stream);
        }

        public void Restore(ConsoleStream stream, uint originalMode) => Restored.Add((stream, originalMode));
    }

    private static Func<string, string?> Env(params (string Name, string Value)[] variables) =>
        name => variables.FirstOrDefault(v => v.Name == name).Value;

    private static ConsoleColourSupport Enable(bool noColour = false, Func<string, string?>? env = null, bool outRedirected = false, bool errRedirected = false, FakeVt? vt = null) =>
        ConsoleColourSupport.Enable(noColour, env ?? Env(), outRedirected, errRedirected, vt ?? new FakeVt(ConsoleStream.Output, ConsoleStream.Error));

    [Fact]
    public void ACapableConsole_IsColouredOnBothStreams()
    {
        using var support = Enable();

        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: true), support.Out);
        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: true), support.Err);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("true")]
    public void NoColor_WithAnyValue_TurnsColourOff_ButNotVt(string value)
    {
        using var support = Enable(env: Env(("NO_COLOR", value)));

        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: false), support.Out);
        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: false), support.Err);
    }

    [Fact]
    public void NoColor_Empty_CountsAsUnset() =>
        Assert.True(Enable(env: Env(("NO_COLOR", ""))).Out.Colour);

    [Theory]
    [InlineData("dumb", false)]
    [InlineData("DUMB", false)]
    [InlineData("xterm-256color", true)]
    public void TermDumb_TurnsColourOff(string term, bool coloured) =>
        Assert.Equal(coloured, Enable(env: Env(("TERM", term))).Out.Colour);

    [Fact]
    public void TheNoColorFlag_TurnsColourOff() =>
        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: false), Enable(noColour: true).Out);

    [Fact]
    public void Redirection_IsDecidedPerStream()
    {
        // 'auth show-key > k.txt': the key file stays plain while stderr (still the console) is coloured.
        var vt = new FakeVt(ConsoleStream.Output, ConsoleStream.Error);
        using var support = Enable(outRedirected: true, vt: vt);

        Assert.Equal(new ConsoleStreamSupport(Vt: false, Colour: false), support.Out);
        Assert.Equal(new ConsoleStreamSupport(Vt: true, Colour: true), support.Err);
    }

    [Fact]
    public void BothRedirected_AsInRemotePowerShell_IsPlain()
    {
        using var support = Enable(outRedirected: true, errRedirected: true);

        Assert.False(support.Out.Colour || support.Err.Colour || support.Out.Vt || support.Err.Vt);
    }

    [Fact]
    public void AConsoleWhoseVtModeCantBeSet_IsPlain()
    {
        using var support = Enable(vt: new FakeVt(ConsoleStream.Error));

        Assert.Equal(new ConsoleStreamSupport(Vt: false, Colour: false), support.Out);
        Assert.True(support.Err.Colour);
    }

    [Fact]
    public void Restore_PutsBackEveryChangedMode_InReverseOrder_Once()
    {
        var vt = new FakeVt(ConsoleStream.Output, ConsoleStream.Error);
        var support = Enable(vt: vt);

        support.Restore();
        support.Restore();
        support.Dispose();

        Assert.Equal([(ConsoleStream.Error, 2u), (ConsoleStream.Output, 1u)], vt.Restored);
    }

    [Fact]
    public void Restore_LeavesARedirectedStreamAlone()
    {
        var vt = new FakeVt(ConsoleStream.Output, ConsoleStream.Error);
        Enable(errRedirected: true, vt: vt).Dispose();

        Assert.Equal([(ConsoleStream.Output, 1u)], vt.Restored);
    }

    [Theory]
    [InlineData(false, null, false, false)]
    [InlineData(true, null, false, true)]
    [InlineData(false, "1", false, true)]
    [InlineData(false, "", false, false)]
    [InlineData(false, null, true, true)]
    public void RunsConsoleLog_IsPlain_WithTheFlag_NoColor_OrARedirectedStdout(bool flag, string? noColor, bool redirected, bool plain) =>
        Assert.Equal(plain, ConsoleColourSupport.PlainLogConsole(flag, name => name == "NO_COLOR" ? noColor : null, redirected));

    [Fact]
    public void WhatTheDecisionGives_IsWhatTheCommandsWrite()
    {
        // NO_COLOR: the CliWriter Program.cs builds writes plain text.
        using var support = Enable(env: Env(("NO_COLOR", "1")));
        var inner = new StringWriter();

        new CliWriter(inner, support.Out.Colour).KeyValue("Key:", "abc", CliStyle.Secret, 10);

        Assert.Equal("Key:      abc" + Environment.NewLine, inner.ToString());
    }
}

/// <summary><see cref="GlobalOptions.Strip"/>: <c>--no-color</c> only before the command.</summary>
public sealed class GlobalOptionsTests
{
    [Theory]
    [InlineData("--no-color")]
    [InlineData("--no-colour")]
    [InlineData("--NO-COLOR")]
    public void ALeadingFlag_IsStripped(string flag)
    {
        var (noColour, rest) = GlobalOptions.Strip([flag, "pool", "list"]);

        Assert.True(noColour);
        Assert.Equal(["pool", "list"], rest);
    }

    [Fact]
    public void BothSpellings_Repeated_AreStripped()
    {
        var (noColour, rest) = GlobalOptions.Strip(["--no-colour", "--no-color", "auth", "show-key"]);

        Assert.True(noColour);
        Assert.Equal(["auth", "show-key"], rest);
    }

    [Fact]
    public void Alone_LeavesNoArguments() =>
        Assert.Equal((true, Array.Empty<string>()), (GlobalOptions.Strip(["--no-color"]).NoColour, GlobalOptions.Strip(["--no-color"]).Arguments));

    [Theory]
    [InlineData("pool", "set", "x", "--description", "--no-color")]
    [InlineData("pool", "resolve", "--notes", "--no-color", "--vm", "v")]
    [InlineData("pool", "--no-color", "list")]
    [InlineData("config", "validate", "--no-colour")]
    [InlineData("auth", "show-key", "--no-color")]
    public void AfterTheCommand_TheSameText_IsLeftForTheCommand(params string[] args)
    {
        var (noColour, rest) = GlobalOptions.Strip(args);

        Assert.False(noColour);
        Assert.Equal(args, rest);
    }

    [Fact]
    public void Absent_ChangesNothing()
    {
        var (noColour, rest) = GlobalOptions.Strip(["volume", "show", "--name", "pvc-a"]);

        Assert.False(noColour);
        Assert.Equal(["volume", "show", "--name", "pvc-a"], rest);
    }

    [Fact]
    public void NoArguments_StayNone() => Assert.Empty(GlobalOptions.Strip([]).Arguments);
}
