using System.Text.Json;
using HyperVolume.Agent.Defender;

namespace HyperVolume.Agent.Tests;

/// <summary>The whole output of <c>defender</c>, through the three writers (see <see cref="Golden"/>).</summary>
public sealed class DefenderCommandGoldenTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string SettingsPath => _temp.Combine("local", "agent.json");

    private CliRun Run(CliMode colour, FakeDefenderClient defender, string[] args, bool elevated = true, bool configured = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, configured ? $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""" : """{ "Agent": { } }""");
        var capture = new CliCapture(colour);
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = DefenderCommand.RunAsync(args, new DefenderCommandContext(SettingsPath, "hv01", () => elevated, defender, log, capture.Output, capture.Error, "admin"))
            .GetAwaiter().GetResult();
        return capture.Result(code, _temp.Path, sink);
    }

    private void Record(params string[] paths) => DefenderRecord.Write(DefenderRecord.PathFor(SettingsPath), paths);

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void UsageAndRefusals(CliMode colour)
    {
        const string Usage = """
            Usage:
              HyperVolume.Agent.exe defender [show]  Show Microsoft Defender Antivirus's state and whether the VHDX root is excluded.
              HyperVolume.Agent.exe defender add     Exclude the VHDX root from Defender's real-time and scheduled scans.
              HyperVolume.Agent.exe defender remove  Remove the exclusions HyperVolume added (never one an administrator added).

            Needs an elevated prompt. The MSI runs 'add' at install (DEFENDEREXCLUSION=0 opts out) and 'remove' at uninstall.
            Only Microsoft Defender Antivirus is changed: with another antivirus product, exclude the VHDX root there.
            """;
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["--help"]), DefenderCommand.ExitSuccess, Usage, "");
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["add", "/?"]), DefenderCommand.ExitSuccess, Usage, "");
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["scan"]), DefenderCommand.ExitUsage, "", "Unknown defender verb 'scan'.\n" + Usage);
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["add", "C:\\x"]), DefenderCommand.ExitUsage, "", "'defender add' takes no options (got 'C:\\x').\n" + Usage);
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["show"], elevated: false), DefenderCommand.ExitFailure, "", """
            defender show must run elevated (as an Administrator): only administrators can read or change Defender's exclusions.
            """);
        Golden.Equal(Run(colour, new FakeDefenderClient(), ["add"], configured: false), DefenderCommand.ExitFailure, "", """
            No VHDX root is configured in '<temp>/local/agent.json'. Run 'HyperVolume.Agent.exe configure --vhd-root <path>' first.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Show(CliMode colour)
    {
        var defender = new FakeDefenderClient();
        Golden.Equal(Run(colour, defender, []), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus: active (Normal)
            Real-time protection:  on
            Automatic exclusions:  on
            VHDX root:             <temp>/root
            Excluded:              no
            Added by HyperVolume:  no
            Add it with: HyperVolume.Agent.exe defender add
            """, "");

        defender.Exclusions.Add(Root);
        defender.DisableAutoExclusions = true;
        defender.Status = new DefenderStatus(true, true, false, null);
        Record(Root);
        Golden.Equal(Run(colour, defender, ["show"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus: active (Normal)
            Real-time protection:  off
            Automatic exclusions:  off
            VHDX root:             <temp>/root
            Excluded:              yes
            Added by HyperVolume:  yes
            """, "");

        defender.Exclusions.Clear();
        defender.Exclusions.Add(_temp.Path);
        defender.DisableAutoExclusions = null;
        Record(_temp.Combine("old-root"));
        Golden.Equal(Run(colour, defender, ["show"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus: active (Normal)
            Real-time protection:  off
            Automatic exclusions:  unknown
            VHDX root:             <temp>/root
            Excluded:              yes, by its parent folder <temp>
            Added by HyperVolume:  no
            HyperVolume also added an exclusion for '<temp>/old-root' (an earlier VHDX root); 'defender remove' removes it.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void NotTheActiveAntivirus(CliMode colour)
    {
        var missing = new FakeDefenderClient { Status = new DefenderMissing("the WinDefend service doesn't exist") };
        Golden.Equal(Run(colour, missing, ["show"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't installed on this host. If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: <temp>/root
            """, "");
        Golden.Equal(Run(colour, missing, ["add"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't installed on this host. If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: <temp>/root
            Nothing changed.
            """, "");

        var passive = new FakeDefenderClient { Status = new DefenderStatus(true, true, true, "Passive Mode") };
        Golden.Equal(Run(colour, passive, ["show"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't the active antivirus on this host (Passive Mode). If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: <temp>/root
            """, "");
        var stopped = new FakeDefenderClient { Status = new DefenderServiceNotRunning("stopped") };
        Golden.Equal(Run(colour, stopped, ["add"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't the active antivirus on this host (the WinDefend service is stopped). If you use another antivirus product, exclude this folder from on-access and scheduled scanning there: <temp>/root
            Nothing changed.
            """, "");

        Record(Root);
        Golden.Equal(Run(colour, passive, ["remove"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't the active antivirus on this host (Passive Mode); nothing was removed.
            HyperVolume's record of the exclusion it added is kept: <temp>/root
            """, "");
        Golden.Equal(Run(colour, missing, ["remove"]), DefenderCommand.ExitSuccess, """
            Microsoft Defender Antivirus isn't installed on this host; nothing was removed.
            HyperVolume's record of the exclusion it added is kept: <temp>/root
            """, "");

        var broken = new FakeDefenderClient { Status = new DefenderCallFailed("Microsoft Defender didn't answer within 35 s") };
        Golden.Equal(Run(colour, broken, ["show"]), DefenderCommand.ExitFailure, "", """
            Couldn't read Microsoft Defender Antivirus's status: Microsoft Defender didn't answer within 35 s
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Add(CliMode colour)
    {
        var defender = new FakeDefenderClient();
        Golden.Equal(Run(colour, defender, ["add"]), DefenderCommand.ExitSuccess, """
            Added a Microsoft Defender Antivirus exclusion for <temp>/root.
            Real-time and scheduled scans now skip the VHDX root (its VHDX files, leases, keys and settings).
            'HyperVolume.Agent.exe defender remove' or uninstalling HyperVolume removes it.
            """, "");
        Golden.Equal(Run(colour, defender, ["add"]), DefenderCommand.ExitSuccess, """
            <temp>/root is already excluded from Microsoft Defender Antivirus scanning. Nothing changed.
            """, "");

        var byParent = new FakeDefenderClient();
        byParent.Exclusions.Add(_temp.Path);
        Golden.Equal(Run(colour, byParent, ["add"]), DefenderCommand.ExitSuccess, """
            <temp>/root is already excluded from Microsoft Defender Antivirus scanning, by its parent folder <temp>. Nothing changed.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void AddFailures(CliMode colour)
    {
        var refused = new FakeDefenderClient { ChangeFails = new DefenderCallFailed("Operation failed with the following error: 0x800106ba") };
        Golden.Equal(Run(colour, refused, ["add"]), DefenderCommand.ExitFailure, "", """
            FAILED: Microsoft Defender Antivirus didn't take the exclusion for <temp>/root: Operation failed with the following error: 0x800106ba.
            Defender's settings may be managed by Group Policy, Intune, Configuration Manager or Microsoft Defender for Endpoint
            (local exclusions are ignored when local administrator merge is turned off), or tamper protection may block the change.
            Add the exclusion through whatever manages Defender on this host: <temp>/root
            """);

        var ignored = new FakeDefenderClient { ChangesIgnored = true };
        Golden.Equal(Run(colour, ignored, ["add"]), DefenderCommand.ExitFailure, "", """
            FAILED: Microsoft Defender Antivirus didn't take the exclusion for <temp>/root: Defender accepted the change, but the exclusion isn't in its list.
            Defender's settings may be managed by Group Policy, Intune, Configuration Manager or Microsoft Defender for Endpoint
            (local exclusions are ignored when local administrator merge is turned off), or tamper protection may block the change.
            Add the exclusion through whatever manages Defender on this host: <temp>/root
            """);

        var unreadable = new FakeDefenderClient { PreferencesOverride = new DefenderCallFailed("Access denied (native error AccessDenied, HRESULT 0x80131500)") };
        Golden.Equal(Run(colour, unreadable, ["add"]), DefenderCommand.ExitFailure, "", """
            Couldn't read Microsoft Defender Antivirus's exclusions: Access denied (native error AccessDenied, HRESULT 0x80131500)
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Remove(CliMode colour)
    {
        var defender = new FakeDefenderClient();
        Golden.Equal(Run(colour, defender, ["remove"]), DefenderCommand.ExitSuccess, """
            HyperVolume hasn't added a Microsoft Defender Antivirus exclusion on this host; nothing to remove.
            """, "");

        defender.Exclusions.Add(Root);
        Record(Root, _temp.Combine("old-root"));
        Golden.Equal(Run(colour, defender, ["remove"]), DefenderCommand.ExitSuccess, """
            Removed the Microsoft Defender Antivirus exclusion HyperVolume added for <temp>/root.
            <temp>/old-root is no longer one of Microsoft Defender Antivirus's exclusions; dropped from HyperVolume's record.
            """, "");

        defender.Exclusions.Add(Root);
        defender.ChangeFails = new DefenderCallFailed("tamper protection is on");
        Record(Root);
        Golden.Equal(Run(colour, defender, ["remove"]), DefenderCommand.ExitFailure, "", """
            FAILED: Microsoft Defender Antivirus didn't remove the exclusion for <temp>/root: tamper protection is on.
            Defender's settings may be managed by policy, or tamper protection may block the change; remove it there.
            """);

        File.WriteAllText(DefenderRecord.PathFor(SettingsPath), "{");
        Golden.Equal(Run(colour, defender, ["remove"]), DefenderCommand.ExitFailure, "", """
            '<temp>/local/defender.json' is unreadable (Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed. LineNumber: 0 | BytePositionInLine: 1.); nothing was removed.
            It lists the exclusions HyperVolume added. Check Defender's exclusions (Get-MpPreference) and remove HyperVolume's by hand.
            """);
    }
}
