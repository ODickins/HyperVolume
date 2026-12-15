using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Defender;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

public sealed class AgentCommandLineTests
{
    [Fact]
    public void NoArguments_Interactively_ShowsHelp_NeverRunsTheAgent() =>
        Assert.IsType<ShowHelp>(AgentCommandLine.Parse([], isWindowsService: false).Value);

    [Fact]
    public void NoArguments_UnderTheServiceControlManager_RunsTheAgent() =>
        Assert.IsType<RunAgent>(AgentCommandLine.Parse([], isWindowsService: true).Value);

    [Theory]
    [InlineData("run", false)]
    [InlineData("run", true)]
    [InlineData("RUN", false)]
    [InlineData("RUN", true)]
    [InlineData("Run", false)]
    public void Run_RunsTheAgent_InBothModes(string verb, bool isWindowsService) =>
        Assert.IsType<RunAgent>(AgentCommandLine.Parse([verb], isWindowsService).Value);

    [Theory]
    [InlineData("shell", false)]
    [InlineData("SHELL", true)]
    public void Shell_OpensTheConsole(string verb, bool isWindowsService) =>
        Assert.Equal(new StartShell(Elevate: false), AgentCommandLine.Parse([verb], isWindowsService).Value);

    [Theory]
    [InlineData("--elevate")]
    [InlineData("--ELEVATE")]
    public void Shell_Elevate_AsksForAdministrator(string flag) =>
        Assert.Equal(new StartShell(Elevate: true), AgentCommandLine.Parse(["shell", flag], isWindowsService: false).Value);

    [Fact]
    public void Shell_Help_IsTheShellsOwnUsage() =>
        Assert.Equal(AgentCommandLine.ShellVerb, Assert.IsType<RunCommand>(AgentCommandLine.Parse(["shell", "--help"], isWindowsService: false).Value).Name);

    [Theory]
    [InlineData("x")]
    [InlineData("--elevate", "x")]
    public void Shell_WithAnythingElse_IsAUsageError(params string[] rest) =>
        Assert.IsType<UsageError>(AgentCommandLine.Parse(["shell", .. rest], isWindowsService: false).Value);

    [Theory]
    [InlineData("x", false)]
    [InlineData("x", true)]
    [InlineData("--port", false)]
    public void Run_WithAnyOtherArgument_IsAUsageError(string extra, bool isWindowsService)
    {
        var error = Assert.IsType<UsageError>(AgentCommandLine.Parse(["run", extra], isWindowsService).Value);
        Assert.Contains("run", error.Message, StringComparison.Ordinal);
        Assert.Contains($"'{extra}'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    [InlineData("--HELP")]
    public void Run_WithAHelpForm_ShowsHelp(string form)
    {
        Assert.IsType<ShowHelp>(AgentCommandLine.Parse(["run", form], isWindowsService: false).Value);
        Assert.IsType<ShowHelp>(AgentCommandLine.Parse(["run", form], isWindowsService: true).Value);
    }

    [Fact]
    public void Run_WithAHelpFormAndMore_IsAUsageError() =>
        Assert.IsType<UsageError>(AgentCommandLine.Parse(["run", "--help", "x"], isWindowsService: false).Value);

    [Theory]
    [InlineData("help")]
    [InlineData("HELP")]
    [InlineData("--help")]
    [InlineData("--HELP")]
    [InlineData("-h")]
    [InlineData("-H")]
    [InlineData("/?")]
    public void HelpForms_ShowHelp(string form)
    {
        Assert.IsType<ShowHelp>(AgentCommandLine.Parse([form], isWindowsService: false).Value);
        Assert.IsType<ShowHelp>(AgentCommandLine.Parse([form], isWindowsService: true).Value);
    }

    public static TheoryData<string, string> Verbs()
    {
        var data = new TheoryData<string, string>();
        foreach (var name in new[] { ConfigureCommand.Name, ConfigValidateCommand.Name, StorageCommand.Name, DefenderCommand.Name, AuthCommand.Name, PoolCommand.Name, VolumeCommand.Name, LogsCommand.Name })
        {
            data.Add(name, name);
            data.Add(name.ToUpperInvariant(), name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Verbs))]
    public void EveryCommand_AnyCase_RunsThatCommand_WithTheRestIntact(string typed, string name)
    {
        var command = Assert.IsType<RunCommand>(AgentCommandLine.Parse([typed, "a", "--b", "c"], isWindowsService: false).Value);
        Assert.Equal(name, command.Name);
        Assert.Equal(["a", "--b", "c"], command.Rest);
    }

    [Fact]
    public void ConfigValidate_KeepsItsSubVerbAndPath()
    {
        var command = Assert.IsType<RunCommand>(AgentCommandLine.Parse(["config", "validate", "p"], isWindowsService: false).Value);
        Assert.Equal(ConfigValidateCommand.Name, command.Name);
        Assert.Equal(["validate", "p"], command.Rest);
    }

    [Fact]
    public void ACommandAlone_HasNoRest()
    {
        var command = Assert.IsType<RunCommand>(AgentCommandLine.Parse(["pool"], isWindowsService: true).Value);
        Assert.Empty(command.Rest);
    }

    [Theory]
    [InlineData("pol")]
    [InlineData("--port")]
    [InlineData("x")]
    [InlineData("runn")]
    public void UnknownFirstArgument_IsAUsageErrorNamingIt(string typed)
    {
        foreach (var isWindowsService in new[] { false, true })
        {
            var error = Assert.IsType<UsageError>(AgentCommandLine.Parse([typed, "list"], isWindowsService).Value);
            Assert.Contains($"'{typed}'", error.Message, StringComparison.Ordinal);
        }
    }

    private static string Help()
    {
        var writer = new StringWriter();
        AgentCommandLine.WriteHelp(writer);
        return writer.ToString();
    }

    [Fact]
    public void Help_SaysItRunsAsTheService()
    {
        var help = Help();
        Assert.Contains($"'{AgentInfo.ServiceName}'", help, StringComparison.Ordinal);
        Assert.Contains("runs as the Windows service", help, StringComparison.Ordinal);
        Assert.Contains($"Get-Service {AgentInfo.ServiceName}", help, StringComparison.Ordinal);
        Assert.Contains(AgentInfo.Version, help, StringComparison.Ordinal);
    }

    public static TheoryData<string> EveryVerb() =>
    [
        ConfigureCommand.Name,
        $"{ConfigValidateCommand.Name} {ConfigValidateCommand.Validate}",
        $"{StorageCommand.Name} {StorageCommand.Show}",
        $"{StorageCommand.Name} {StorageCommand.RegenerateId}",
        $"{DefenderCommand.Name} {DefenderCommand.Show} | {DefenderCommand.Add} | {DefenderCommand.Remove}",
        $"{AuthCommand.Name} {AuthCommand.Init}",
        $"{AuthCommand.Name} {AuthCommand.ShowKey}",
        $"{AuthCommand.Name} {AuthCommand.RotateKey}",
        $"{AuthCommand.Name} {AuthCommand.List}",
        $"{PoolCommand.Name} {PoolCommand.List}",
        $"{PoolCommand.Name} {PoolCommand.Resolve}",
        $"{VolumeCommand.Name} {VolumeCommand.Show}",
        LogsCommand.Name,
        $"{LogsCommand.Name} {LogFilters.Tail}",
        $"{LogsCommand.Name} {LogFilters.List}",
        AgentCommandLine.RunVerb,
        "help",
    ];

    [Theory]
    [MemberData(nameof(EveryVerb))]
    public void Help_ListsEveryCommand(string command) =>
        Assert.Contains($"  {command} ", Help().Replace("\r\n", " \n", StringComparison.Ordinal).Replace("\n", " \n", StringComparison.Ordinal), StringComparison.Ordinal);

    [Theory]
    [InlineData(PoolCommand.Add)]
    [InlineData(PoolCommand.Remove)]
    [InlineData(PoolCommand.Set)]
    [InlineData(PoolCommand.AddPattern)]
    [InlineData(PoolCommand.RemovePattern)]
    [InlineData(PoolCommand.Default)]
    [InlineData(PoolCommand.AllowImplicit)]
    public void Help_ListsEveryPoolEditingVerb(string verb)
    {
        var poolLine = Help().Split('\n').Single(l => l.StartsWith($"  {PoolCommand.Name} {PoolCommand.Add}", StringComparison.Ordinal));
        Assert.Contains($" {verb}", poolLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_ListsEveryCommandName_AndPointsAtPerCommandHelp()
    {
        var help = Help();
        foreach (var name in AgentCommandLine.Commands)
        {
            Assert.Contains($"  {name}", help, StringComparison.Ordinal);
        }

        Assert.Contains("<command> --help", help, StringComparison.Ordinal);
        Assert.Contains("Stop-Service", help, StringComparison.Ordinal);
    }

    [Fact]
    public void Help_MarksTheCommandsThatNeedNoElevation()
    {
        var help = Help();
        Assert.Contains("Most need an elevated", help, StringComparison.Ordinal);
        var validateLine = help.Split('\n').Single(l => l.StartsWith($"  {ConfigValidateCommand.Name} {ConfigValidateCommand.Validate}", StringComparison.Ordinal));
        Assert.Contains("no elevation", validateLine, StringComparison.Ordinal);
    }
}

/// <summary><c>&lt;command&gt; --help</c> works for every command (the summary points at it): usage on stdout, exit 0, no elevation check.</summary>
public sealed class CommandHelpTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly StringWriter _out = new();
    private readonly StringWriter _err = new();

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("local", "agent.json");

    private void AssertUsageOnStdout(int exitCode, string expected)
    {
        Assert.Equal(0, exitCode);
        Assert.Contains("Usage", _out.ToString(), StringComparison.Ordinal);
        Assert.Contains(expected, _out.ToString(), StringComparison.Ordinal);
        Assert.Equal("", _err.ToString());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    [InlineData("HELP")]
    public void Auth(string form)
    {
        var context = new AuthCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new PlainPoolFolderCreator(), new FakeAclVerifier(),
            Serilog.Core.Logger.None, _out, _err, @"CONTOSO\admin1");
        AssertUsageOnStdout(AuthCommand.Run([form], context), $"auth {AuthCommand.RotateKey}");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public void Storage(string form) =>
        AssertUsageOnStdout(StorageCommand.Run([form], SettingsPath, "hv01", TimeProvider.System, Serilog.Core.Logger.None, _out, _err), $"storage {StorageCommand.RegenerateId}");

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public async Task Volume(string form)
    {
        var context = new VolumeCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new FakeHyperVHost(), _out, _err);
        AssertUsageOnStdout(await VolumeCommand.RunAsync([form], context), $"volume {VolumeCommand.Show}");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public async Task Logs(string form)
    {
        var context = new LogsCommandContext(SettingsPath, TimeProvider.System, TimeZoneInfo.Utc, _out, _err, null,
            path => new FileSystemLogDirectory(path), CancellationToken.None);
        AssertUsageOnStdout(await LogsCommand.RunAsync([form], context), $"logs {LogFilters.Tail}");
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public void Config(string form) =>
        AssertUsageOnStdout(ConfigValidateCommand.Run([form], _out, _err), $"config {ConfigValidateCommand.Validate} <path>");

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("/?")]
    [InlineData("help")]
    public void Configure(string form)
    {
        AssertUsageOnStdout(ConfigureCommand.Run([form], SettingsPath, _out, _err, secureSettingsDirectory: false), ConfigureCommand.CreateVhdRootFlag);
        Assert.False(File.Exists(SettingsPath));
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("help")]
    public async Task Pool(string form)
    {
        var context = new PoolCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new FakeHyperVHost(), new FakeAclVerifier(),
            Serilog.Core.Logger.None, _out, _err, @"CONTOSO\admin1");
        AssertUsageOnStdout(await PoolCommand.RunAsync([form], context), $"pool {PoolCommand.AllowImplicit}");
    }

    [Fact]
    public void ConfigValidate_BadArguments_StillUsageOnStderr()
    {
        Assert.Equal(ConfigValidateCommand.ExitUsage, ConfigValidateCommand.Run(["validate"], _out, _err));
        Assert.Contains($"config {ConfigValidateCommand.Validate} <path>", _err.ToString(), StringComparison.Ordinal);
        Assert.Equal("", _out.ToString());
    }

    [Theory]
    [InlineData("add", "--help")]
    [InlineData("set", "-h")]
    [InlineData("remove-pattern", "/?")]
    public async Task Pool_HelpStraightAfterTheVerb_IsUsage(string verb, string form)
    {
        var context = new PoolCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new FakeHyperVHost(), new FakeAclVerifier(),
            Serilog.Core.Logger.None, _out, _err, @"CONTOSO\admin1");
        AssertUsageOnStdout(await PoolCommand.RunAsync([verb, form], context), $"pool {PoolCommand.AllowImplicit}");
    }

    [Fact]
    public async Task Volume_ShowHelp_IsUsage()
    {
        var context = new VolumeCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new FakeHyperVHost(), _out, _err);
        AssertUsageOnStdout(await VolumeCommand.RunAsync(["show", "--help"], context), $"volume {VolumeCommand.Show}");
    }

    [Fact]
    public void Auth_InitHelp_IsUsage()
    {
        var context = new AuthCommandContext(SettingsPath, "hv01", TimeProvider.System, () => false, new PlainPoolFolderCreator(), new FakeAclVerifier(),
            Serilog.Core.Logger.None, _out, _err, @"CONTOSO\admin1");
        AssertUsageOnStdout(AuthCommand.Run(["init", "--help"], context), $"auth {AuthCommand.RotateKey}");
    }

    [Fact]
    public void Storage_ShowHelp_IsUsage() =>
        AssertUsageOnStdout(StorageCommand.Run(["show", "-h"], SettingsPath, "hv01", TimeProvider.System, Serilog.Core.Logger.None, _out, _err), $"storage {StorageCommand.RegenerateId}");

    [Theory]
    [InlineData("help")]
    [InlineData("--help")]
    public void AsksForHelp_OnlyStraightAfterTheVerb_AndNotTheBareWordThere(string form)
    {
        Assert.True(CommandLine.AsksForHelp([form]));
        Assert.Equal(form != "help", CommandLine.AsksForHelp(["add", form]));
        Assert.False(CommandLine.AsksForHelp(["set", "prod", "--description", form]));
    }

    [Fact]
    public void ConfigureUnelevated_IsRefusedAfterUsage_AndWritesNothing()
    {
        Assert.Equal(ConfigureCommand.ExitFailure, ConfigureCommand.Run(["--port", "54810"], SettingsPath, _out, _err, secureSettingsDirectory: false, isElevated: () => false));
        Assert.Contains("must run elevated", _err.ToString(), StringComparison.Ordinal);
        Assert.False(File.Exists(SettingsPath));
        Assert.Equal(ConfigureCommand.ExitUsage, ConfigureCommand.Run(["--bogus"], SettingsPath, _out, _err, secureSettingsDirectory: false, isElevated: () => false));
    }

    [Fact]
    public void StorageRegenerateUnelevated_IsRefused_ButShowIsNot()
    {
        Assert.Equal(StorageCommand.ExitFailure, StorageCommand.Run(["regenerate-id", "--confirm"], SettingsPath, "hv01", TimeProvider.System, Serilog.Core.Logger.None, _out, _err, () => false));
        Assert.Contains("must run elevated", _err.ToString(), StringComparison.Ordinal);

        _err.GetStringBuilder().Clear();
        StorageCommand.Run(["show"], SettingsPath, "hv01", TimeProvider.System, Serilog.Core.Logger.None, _out, _err, () => false);
        Assert.DoesNotContain("must run elevated", _err.ToString(), StringComparison.Ordinal);
    }
}
