using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Pools;

namespace HyperVolume.Agent.Tests;

public sealed class ShellLineTests
{
    private static string[] Split(string line) => Assert.IsType<ShellArguments>(ShellLine.Split(line).Value).Arguments;

    [Fact]
    public void Spaces_And_Tabs_Separate_Arguments() =>
        Assert.Equal(["pool", "add", "web"], Split("  pool \t add   web  "));

    [Fact]
    public void Quotes_Group_And_Are_Removed() =>
        Assert.Equal(["pool", "set", "web", "--description", "Web tier", "x y"], Split("pool set web --description \"Web tier\" 'x y'"));

    [Fact]
    public void Backslashes_Are_Literal_Even_Before_A_Closing_Quote() =>
        Assert.Equal(["configure", "--vhd-root", @"C:\ClusterStorage\Volume1\", @"C:\x\"], Split(@"configure --vhd-root C:\ClusterStorage\Volume1\ ""C:\x\"""));

    [Fact]
    public void A_Doubled_Quote_Inside_Its_Own_Quotes_Is_Literal_And_The_Other_Kind_Is_Plain() =>
        Assert.Equal(["say \"hi\"", "it's", "a\"b"], Split("\"say \"\"hi\"\"\" 'it''s' 'a\"b'"));

    [Fact]
    public void Quoted_Empty_String_Is_An_Empty_Argument() =>
        Assert.Equal(["pool", "set", "web", "--description", ""], Split("pool set web --description \"\""));

    [Fact]
    public void Quotes_Join_With_Adjacent_Text() =>
        Assert.Equal(["--name=a b"], Split("--name=\"a b\""));

    [Fact]
    public void Blank_Line_Has_No_Arguments() => Assert.Empty(Split("   "));

    [Theory]
    [InlineData("pool add \"web")]
    [InlineData("pool add 'web")]
    public void Unclosed_Quote_Is_An_Error(string line) =>
        Assert.IsType<ShellLineError>(ShellLine.Split(line).Value);
}

public sealed class InteractiveShellTests
{
    private sealed class ScriptedInput(params ShellRead[] reads) : IShellInput
    {
        private readonly Queue<ShellRead> _reads = new(reads);

        public int Clears { get; private set; }

        public ShellRead Read() => _reads.Count > 0 ? _reads.Dequeue() : new ShellRead(ShellReadKind.EndOfInput);

        public void Clear() => Clears++;
    }

    private sealed class Harness
    {
        public Harness(bool elevated, ShellElevation elevation, params string[] lines)
            : this(elevated, elevation, lines.Select(l => new ShellRead(ShellReadKind.Line, l)).ToArray())
        {
        }

        public Harness(bool elevated, ShellElevation elevation, ShellRead[] reads)
        {
            Input = new ScriptedInput(reads);
            Shell = new InteractiveShell(new ShellContext(
                Input,
                Out,
                Error,
                invocation =>
                {
                    Ran.Add(Assert.IsType<RunCommand>(invocation.Value));
                    return Task.FromResult(ExitCode);
                },
                () => elevated,
                () =>
                {
                    ElevateCalls++;
                    return elevation;
                }));
        }

        public ScriptedInput Input { get; }

        public InteractiveShell Shell { get; }

        public StringWriter Out { get; } = new();

        public StringWriter Error { get; } = new();

        public List<RunCommand> Ran { get; } = [];

        public int ExitCode { get; set; }

        public int ElevateCalls { get; private set; }
    }

    [Fact]
    public async Task Runs_Each_Line_As_A_Command_With_The_Prompt_And_Stops_At_Exit()
    {
        var h = new Harness(true, ShellElevation.Started, "pool list", "auth show-key --pool web", "exit", "pool list");

        Assert.Equal(0, await h.Shell.RunAsync());

        Assert.Equal(2, h.Ran.Count);
        Assert.Equal(PoolCommand.Name, h.Ran[0].Name);
        Assert.Equal(["list"], h.Ran[0].Rest);
        Assert.Equal(["show-key", "--pool", "web"], h.Ran[1].Rest);
        Assert.Contains("hypervolume> ", h.Out.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Blank_Line_Goes_Above_Every_Prompt_But_The_First_And_The_One_After_Cls()
    {
        var h = new Harness(true, ShellElevation.Started, "pool list", "pool list", "cls", "pool list", "exit");

        await h.Shell.RunAsync();

        // The typed line's Enter ends the prompt's line on a real console; the shell adds the blank line after it.
        // Here nothing is echoed and the commands print nothing, so each blank line shows as one line end.
        const string P = "hypervolume> ";
        Assert.EndsWith($"\n\n{P}\n{P}\n{P}{P}\n{P}", h.Out.ToString().ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("HyperVolume.Agent.exe pool list")]
    [InlineData(@".\HyperVolume.Agent.exe pool list")]
    [InlineData(@"""C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe"" pool list")]
    [InlineData("hypervolume.agent pool list")]
    public async Task The_Exe_Name_At_The_Start_Is_Ignored(string line)
    {
        var h = new Harness(true, ShellElevation.Started, line);

        await h.Shell.RunAsync();

        Assert.Equal(["list"], Assert.Single(h.Ran).Rest);
    }

    [Fact]
    public async Task A_Failing_Command_Shows_Its_Exit_Code_And_The_Console_Carries_On()
    {
        var h = new Harness(true, ShellElevation.Started, "pool list", "pool list") { ExitCode = 2 };

        Assert.Equal(0, await h.Shell.RunAsync());

        Assert.Equal(2, h.Ran.Count);
        Assert.Contains("(exit code 2)", h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Exception_In_A_Command_Is_Reported_And_The_Console_Carries_On()
    {
        var input = new ScriptedInput(new ShellRead(ShellReadKind.Line, "pool list"), new ShellRead(ShellReadKind.Line, "pool list"));
        var output = new StringWriter();
        var error = new StringWriter();
        var calls = 0;
        var shell = new InteractiveShell(new ShellContext(input, output, error,
            _ => ++calls == 1 ? throw new InvalidOperationException("boom") : Task.FromResult(0), () => true, () => ShellElevation.Started));

        Assert.Equal(0, await shell.RunAsync());

        Assert.Equal(2, calls);
        Assert.Contains("boom", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_Command_And_Unclosed_Quote_Are_Reported_Without_Running_Anything()
    {
        var h = new Harness(true, ShellElevation.Started, "frobnicate", "pool add \"web");

        await h.Shell.RunAsync();

        Assert.Empty(h.Ran);
        Assert.Contains("Unknown command 'frobnicate'", h.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("unclosed", h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_And_A_Nested_Shell_Are_Refused()
    {
        var h = new Harness(true, ShellElevation.Started, "run", "shell");

        await h.Shell.RunAsync();

        Assert.Empty(h.Ran);
        Assert.Contains("'run'", h.Error.ToString(), StringComparison.Ordinal);
        Assert.Contains("console already", h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_Shows_The_Summary_And_The_Console_Words()
    {
        var h = new Harness(true, ShellElevation.Started, "help");

        await h.Shell.RunAsync();

        var text = h.Out.ToString();
        Assert.Contains("Usage:", text, StringComparison.Ordinal);
        Assert.Contains("In this console", text, StringComparison.Ordinal);
        Assert.Empty(h.Ran);
    }

    [Fact]
    public async Task The_Call_Operator_Before_The_Exe_Is_Ignored()
    {
        var h = new Harness(true, ShellElevation.Started, @"& ""C:\Program Files\HyperVolume\Agent\HyperVolume.Agent.exe"" pool list");

        await h.Shell.RunAsync();

        Assert.Equal(["list"], Assert.Single(h.Ran).Rest);
    }

    [Fact]
    public async Task The_Exe_Alone_Shows_The_Summary()
    {
        var h = new Harness(true, ShellElevation.Started, "HyperVolume.Agent.exe");

        await h.Shell.RunAsync();

        Assert.Contains("In this console", h.Out.ToString(), StringComparison.Ordinal);
        Assert.Empty(h.Ran);
    }

    [Fact]
    public async Task Usage_Error_Prints_The_Hint_Not_The_Whole_Summary()
    {
        var h = new Harness(true, ShellElevation.Started, "frobnicate");

        await h.Shell.RunAsync();

        Assert.Contains("Type help for the commands.", h.Error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", h.Out.ToString() + h.Error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_Colour_In_A_Line_Is_Explained_And_The_Command_Still_Runs()
    {
        var h = new Harness(true, ShellElevation.Started, "--no-color pool list");

        await h.Shell.RunAsync();

        Assert.Contains("when the console opens", h.Error.ToString(), StringComparison.Ordinal);
        Assert.Equal(["list"], Assert.Single(h.Ran).Rest);
    }

    [Theory]
    [InlineData("help pool add", "pool", new[] { "add", "--help" })]
    [InlineData("--help pool", "pool", new[] { "--help" })]
    [InlineData("help shell", "shell", new[] { "--help" })]
    public async Task Help_Forms_With_A_Command_Ask_For_Its_Help(string line, string name, string[] rest)
    {
        var h = new Harness(true, ShellElevation.Started, line);

        await h.Shell.RunAsync();

        var run = Assert.Single(h.Ran);
        Assert.Equal(name, run.Name);
        Assert.Equal(rest, run.Rest);
    }

    [Fact]
    public void Shell_Usage_Names_The_Option_And_The_Console_Words()
    {
        var writer = new StringWriter();

        InteractiveShell.WriteUsage(writer);

        var text = writer.ToString();
        Assert.Contains("--elevate", text, StringComparison.Ordinal);
        Assert.Contains("exit | quit", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Help_With_A_Command_Asks_That_Command_For_Its_Help()
    {
        var h = new Harness(true, ShellElevation.Started, "help pool");

        await h.Shell.RunAsync();

        var run = Assert.Single(h.Ran);
        Assert.Equal(PoolCommand.Name, run.Name);
        Assert.Equal(["--help"], run.Rest);
    }

    [Fact]
    public async Task Interrupt_Drops_The_Line_And_Cls_Clears()
    {
        var h = new Harness(true, ShellElevation.Started,
        [
            new ShellRead(ShellReadKind.Interrupted),
            new ShellRead(ShellReadKind.Line, "cls"),
            new ShellRead(ShellReadKind.Line, "pool list"),
        ]);

        Assert.Equal(0, await h.Shell.RunAsync());

        Assert.Equal(1, h.Input.Clears);
        Assert.Single(h.Ran);
    }

    [Fact]
    public async Task Unelevated_Console_Warns_And_Elevate_Closes_It_When_The_New_One_Starts()
    {
        var h = new Harness(false, ShellElevation.Started, "elevate", "pool list");

        Assert.Equal(0, await h.Shell.RunAsync());

        Assert.Contains("isn't elevated", h.Out.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, h.ElevateCalls);
        Assert.Empty(h.Ran);
    }

    [Fact]
    public async Task Declined_Elevation_Keeps_The_Console()
    {
        var h = new Harness(false, ShellElevation.Declined, "elevate", "pool list");

        await h.Shell.RunAsync();

        Assert.Contains("declined", h.Error.ToString(), StringComparison.Ordinal);
        Assert.Single(h.Ran);
    }

    [Fact]
    public async Task Elevated_Console_Has_No_Warning_And_Elevate_Does_Nothing()
    {
        var h = new Harness(true, ShellElevation.Started, "elevate");

        await h.Shell.RunAsync();

        Assert.DoesNotContain("isn't elevated", h.Out.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, h.ElevateCalls);
    }
}

public sealed class ShellLaunchTests
{
    [Fact]
    public void Explorer_Double_Click_Opens_The_Console() =>
        Assert.True(ShellLaunch.OpensOnLaunch(0, false, 1, false, false, false));

    [Theory]
    [InlineData(1, false, 1u, false, false, false)] // a command
    [InlineData(0, true, 1u, false, false, false)] // the service
    [InlineData(0, false, 2u, false, false, false)] // a PowerShell or cmd prompt
    [InlineData(0, false, 0u, false, false, false)] // no console
    [InlineData(0, false, 1u, true, false, false)] // a console-less parent: stdin redirected
    [InlineData(0, false, 1u, false, true, false)] // stdout redirected
    [InlineData(0, false, 1u, false, false, true)] // stderr redirected
    public void Anything_Else_Keeps_Todays_Behaviour(int args, bool service, uint processes, bool inRedirected, bool outRedirected, bool errRedirected) =>
        Assert.False(ShellLaunch.OpensOnLaunch(args, service, processes, inRedirected, outRedirected, errRedirected));
}
