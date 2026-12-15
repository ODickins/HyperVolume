using System.Text.Json;
using HyperVolume.Agent.Defender;

namespace HyperVolume.Agent.Tests;

/// <summary>A Defender that answers from fields; changes edit <see cref="Exclusions"/> unless told otherwise.</summary>
public sealed class FakeDefenderClient : IDefenderClient
{
    public DefenderStatusResult Status { get; set; } = new DefenderStatus(true, true, true, "Normal");

    public List<string> Exclusions { get; } = [];

    public bool? DisableAutoExclusions { get; set; } = false;

    /// <summary>Returned by every preferences read instead of the list (null = the list).</summary>
    public DefenderPreferencesResult? PreferencesOverride { get; set; }

    /// <summary>Returned by Add/Remove (null = success).</summary>
    public DefenderCallFailed? ChangeFails { get; set; }

    /// <summary>Add/Remove succeed but change nothing (policy overrides the local setting).</summary>
    public bool ChangesIgnored { get; set; }

    public List<string> Calls { get; } = [];

    public Task<DefenderStatusResult> GetStatusAsync(CancellationToken cancellationToken)
    {
        Calls.Add("status");
        return Task.FromResult(Status);
    }

    public Task<DefenderPreferencesResult> GetPreferencesAsync(CancellationToken cancellationToken)
    {
        Calls.Add("preferences");
        return Task.FromResult(PreferencesOverride ?? new DefenderPreferences([.. Exclusions], DisableAutoExclusions));
    }

    public Task<DefenderChangeResult> AddExclusionAsync(string path, CancellationToken cancellationToken)
    {
        Calls.Add($"add {path}");
        if (ChangeFails is { } failed)
        {
            return Task.FromResult<DefenderChangeResult>(failed);
        }

        if (!ChangesIgnored)
        {
            Exclusions.Add(path);
        }

        return Task.FromResult<DefenderChangeResult>(new DefenderChanged());
    }

    public Task<DefenderChangeResult> RemoveExclusionAsync(string path, CancellationToken cancellationToken)
    {
        Calls.Add($"remove {path}");
        if (ChangeFails is { } failed)
        {
            return Task.FromResult<DefenderChangeResult>(failed);
        }

        if (!ChangesIgnored)
        {
            Exclusions.RemoveAll(e => string.Equals(e, path, StringComparison.OrdinalIgnoreCase));
        }

        return Task.FromResult<DefenderChangeResult>(new DefenderChanged());
    }
}

public sealed class DefenderCommandTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string SettingsPath => _temp.Combine("local", "agent.json");

    private string RecordPath => DefenderRecord.PathFor(SettingsPath);

    private sealed record Run(int ExitCode, string Output, string Error, ListLogSink Log);

    private async Task<Run> RunAsync(FakeDefenderClient defender, params string[] args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root + Path.DirectorySeparatorChar)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = await DefenderCommand.RunAsync(args, new DefenderCommandContext(SettingsPath, "hv01", null, defender, log, output, error, @"DOMAIN\admin"));
        return new Run(code, output.ToString(), error.ToString(), sink);
    }

    // ---- Is Defender the active antivirus? ----

    public static TheoryData<string, DefenderStatusResult, string> Modes() => new()
    {
        { "normal mode, everything on", new DefenderStatus(true, true, true, "Normal"), "active" },
        { "real-time protection off is still the active antivirus", new DefenderStatus(true, true, false, "Normal"), "active" },
        { "no AMRunningMode (older Windows): decided by the flags", new DefenderStatus(true, true, true, null), "active" },
        { "mode compared ignoring case and spaces", new DefenderStatus(true, true, true, " normal "), "active" },
        { "passive: another product scans", new DefenderStatus(true, true, true, "Passive Mode"), "inactive: Passive Mode" },
        { "side-by-side passive", new DefenderStatus(true, true, true, "SxS Passive Mode"), "inactive: SxS Passive Mode" },
        { "EDR block mode", new DefenderStatus(true, false, true, "EDR Block Mode"), "inactive: EDR Block Mode" },
        { "antimalware service disabled", new DefenderStatus(false, true, true, null), "inactive: its antimalware service is disabled" },
        { "antivirus turned off", new DefenderStatus(true, false, false, "Normal"), "inactive: its antivirus protection is turned off" },
        { "WinDefend stopped (e.g. Sophos)", new DefenderServiceNotRunning("stopped"), "inactive: the WinDefend service is stopped" },
        { "no WinDefend service, no namespace", new DefenderMissing("the WinDefend service doesn't exist"), "not installed" },
        { "a failed call is neither", new DefenderCallFailed("boom"), "failed" },
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public void Classify(string why, DefenderStatusResult status, string expected)
    {
        var actual = DefenderModes.Classify(status).Value switch
        {
            DefenderActive => "active",
            DefenderInactive inactive => $"inactive: {inactive.Mode}",
            DefenderNotInstalled => "not installed",
            DefenderCallFailed => "failed",
            _ => "?",
        };
        Assert.True(expected == actual, $"{why}: expected {expected}, got {actual}");
    }

    // ---- Does an exclusion cover the root? ----

    [Fact]
    public void Coverage_ExactEntry_WithOrWithoutTrailingSeparator_AnyCase()
    {
        var root = _temp.Combine("Volume1", "hypervolume");
        Assert.IsType<ExcludedExactly>(DefenderPaths.Coverage(root, [root]).Value);
        Assert.IsType<ExcludedExactly>(DefenderPaths.Coverage(root + Path.DirectorySeparatorChar, [root]).Value);
        Assert.IsType<ExcludedExactly>(DefenderPaths.Coverage(root, [root.ToUpperInvariant() + Path.DirectorySeparatorChar]).Value);
    }

    [Fact]
    public void Coverage_ParentFolder_CountsAndIsNamed_ButASiblingWithTheSamePrefixDoesNot()
    {
        var parent = _temp.Combine("Volume1");
        var root = Path.Combine(parent, "hypervolume");
        Assert.Equal(parent, Assert.IsType<ExcludedByParent>(DefenderPaths.Coverage(root, ["unrelated", parent]).Value).Entry);
        Assert.IsType<NotExcluded>(DefenderPaths.Coverage(root, [Path.Combine(parent, "hyper")]).Value);
        Assert.IsType<NotExcluded>(DefenderPaths.Coverage(root, [Path.Combine(root, "_keys")]).Value);
    }

    [Fact]
    public void Coverage_ExactWinsOverAParent_AndWildcardsNeverCount()
    {
        var parent = _temp.Combine("Volume1");
        var root = Path.Combine(parent, "hypervolume");
        Assert.IsType<ExcludedExactly>(DefenderPaths.Coverage(root, [parent, root]).Value);
        Assert.IsType<NotExcluded>(DefenderPaths.Coverage(root, [Path.Combine(parent, "*"), Path.Combine(parent, "hypervolum?"), "", "   "]).Value);
    }

    [Fact]
    public void Coverage_ExpandsEnvironmentVariables()
    {
        var name = "HV_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, _temp.Path);
        try
        {
            Assert.IsType<ExcludedByParent>(DefenderPaths.Coverage(_temp.Combine("root"), [$"%{name}%"]).Value);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    // ---- The record ----

    [Fact]
    public void Record_RoundTrips_AndIsRemovedWhenEmpty()
    {
        var path = _temp.Combine("defender.json");
        Assert.Empty(Assert.IsType<DefenderRecordRead>(DefenderRecord.Read(path).Value).AddedExclusionPaths);
        Assert.IsType<DefenderRecordSaved>(DefenderRecord.Write(path, [@"C:\ClusterStorage\Volume1\hypervolume"]).Value);
        Assert.Contains("\"addedExclusionPaths\"", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Equal([@"C:\ClusterStorage\Volume1\hypervolume"], Assert.IsType<DefenderRecordRead>(DefenderRecord.Read(path).Value).AddedExclusionPaths);
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp"));
        Assert.IsType<DefenderRecordSaved>(DefenderRecord.Write(path, []).Value);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "addedExclusionPaths": "C:\\x" }""")]
    [InlineData("""{ "addedExclusionPaths": [ 1 ] }""")]
    public void Record_WrongShape_IsUnreadable(string content)
    {
        var path = _temp.Combine("defender.json");
        File.WriteAllText(path, content);
        Assert.IsType<DefenderRecordUnreadable>(DefenderRecord.Read(path).Value);
    }

    [Fact]
    public void Record_LivesBesideAgentJson() =>
        Assert.Equal(_temp.Combine("local", DefenderRecord.FileName), RecordPath);

    // ---- add ----

    [Fact]
    public async Task Add_AddsTheNormalisedRoot_RecordsIt_AndAudits()
    {
        var defender = new FakeDefenderClient();
        var run = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal([Root], defender.Exclusions);
        Assert.Equal([Root], Assert.IsType<DefenderRecordRead>(DefenderRecord.Read(RecordPath).Value).AddedExclusionPaths);
        var audit = Assert.Single(run.Log.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Information, audit.Level);
        Assert.Contains("'add'", audit.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains(Root, audit.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains("hv01", audit.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains(@"DOMAIN\admin", audit.RenderMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Add_Twice_SecondIsAlreadyExcluded_RecordUnchanged()
    {
        var defender = new FakeDefenderClient();
        await RunAsync(defender, "add");
        var second = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitSuccess, second.ExitCode);
        Assert.Single(defender.Exclusions);
        Assert.Empty(second.Log.Events);
        Assert.Single(defender.Calls, c => c.StartsWith("add ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Add_AdminsExclusionFirst_NothingAddedOrRecorded()
    {
        var defender = new FakeDefenderClient();
        defender.Exclusions.Add(_temp.Path);
        var run = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal([_temp.Path], defender.Exclusions);
        Assert.False(File.Exists(RecordPath));
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public async Task Add_IgnoredByPolicy_Exit1_NotRecorded_AuditedAsAFailure()
    {
        var defender = new FakeDefenderClient { ChangesIgnored = true };
        var run = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitFailure, run.ExitCode);
        Assert.False(File.Exists(RecordPath));
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, Assert.Single(run.Log.Events).Level);
    }

    [Theory]
    [InlineData("passive")]
    [InlineData("missing")]
    public async Task Add_DefenderNotInUse_Exit0_ChangesNothing(string state)
    {
        var defender = new FakeDefenderClient
        {
            Status = state == "passive" ? new DefenderStatus(true, true, true, "Passive Mode") : new DefenderMissing("no service"),
        };
        var run = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(["status"], defender.Calls);
        Assert.Empty(run.Error);
        Assert.False(File.Exists(RecordPath));
    }

    [Fact]
    public async Task Add_UnreadableRecord_Refused_NothingChanged()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(RecordPath)!);
        File.WriteAllText(RecordPath, "garbage");
        var defender = new FakeDefenderClient();
        var run = await RunAsync(defender, "add");
        Assert.Equal(DefenderCommand.ExitFailure, run.ExitCode);
        Assert.Empty(defender.Exclusions);
        Assert.Equal("garbage", File.ReadAllText(RecordPath));
    }

    // ---- remove ----

    [Fact]
    public async Task Remove_RemovesOnlyWhatHyperVolumeRecorded()
    {
        var defender = new FakeDefenderClient();
        var adminOwn = _temp.Combine("elsewhere");
        defender.Exclusions.Add(adminOwn);
        await RunAsync(defender, "add");
        var run = await RunAsync(defender, "remove");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal([adminOwn], defender.Exclusions);
        Assert.False(File.Exists(RecordPath));
        Assert.Contains("'remove'", Assert.Single(run.Log.Events).RenderMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remove_NeverRemovesAParentTheAdminAdded()
    {
        var defender = new FakeDefenderClient();
        defender.Exclusions.Add(_temp.Path);
        await RunAsync(defender, "add");
        var run = await RunAsync(defender, "remove");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal([_temp.Path], defender.Exclusions);
        Assert.DoesNotContain(defender.Calls, c => c.StartsWith("remove ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Remove_EntryGoneAlready_DroppedFromTheRecord_NoCall()
    {
        DefenderRecord.Write(RecordPath, [Root]);
        var defender = new FakeDefenderClient();
        var run = await RunAsync(defender, "remove");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.False(File.Exists(RecordPath));
        Assert.DoesNotContain(defender.Calls, c => c.StartsWith("remove ", StringComparison.Ordinal));
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public async Task Remove_Fails_KeepsTheRecord_Exit1()
    {
        DefenderRecord.Write(RecordPath, [Root]);
        var defender = new FakeDefenderClient { ChangeFails = new DefenderCallFailed("tamper protection") };
        defender.Exclusions.Add(Root);
        var run = await RunAsync(defender, "remove");
        Assert.Equal(DefenderCommand.ExitFailure, run.ExitCode);
        Assert.Equal([Root], Assert.IsType<DefenderRecordRead>(DefenderRecord.Read(RecordPath).Value).AddedExclusionPaths);
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, Assert.Single(run.Log.Events).Level);
    }

    [Fact]
    public async Task Remove_DefenderPassive_KeepsTheRecord_Exit0()
    {
        DefenderRecord.Write(RecordPath, [Root]);
        var defender = new FakeDefenderClient { Status = new DefenderStatus(true, true, true, "Passive Mode") };
        var run = await RunAsync(defender, "remove");
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.True(File.Exists(RecordPath));
        Assert.Empty(run.Error);
    }

    [Fact]
    public async Task Remove_WorksWithoutAConfiguredRoot()
    {
        // Uninstall must clean up even when agent.json has lost its root: the record says what to remove.
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var defender = new FakeDefenderClient();
        defender.Exclusions.Add(Root);
        DefenderRecord.Write(RecordPath, [Root]);
        File.WriteAllText(SettingsPath, """{ "Agent": { } }""");
        var code = await DefenderCommand.RunAsync(["remove"], new DefenderCommandContext(SettingsPath, "hv01", null, defender, Serilog.Core.Logger.None, new StringWriter(), new StringWriter(), "u"));
        Assert.Equal(DefenderCommand.ExitSuccess, code);
        Assert.Empty(defender.Exclusions);
    }

    [Fact]
    public async Task Show_NeverChangesAnything_AndIsNotAudited()
    {
        var defender = new FakeDefenderClient();
        var run = await RunAsync(defender);
        Assert.Equal(DefenderCommand.ExitSuccess, run.ExitCode);
        Assert.Equal(["status", "preferences"], defender.Calls);
        Assert.Empty(run.Log.Events);
    }
}
