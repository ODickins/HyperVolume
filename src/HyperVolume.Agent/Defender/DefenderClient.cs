namespace HyperVolume.Agent.Defender;

/// <summary>
/// Microsoft Defender Antivirus's state (<c>MSFT_MpComputerStatus</c>). Every value is null when Defender didn't report
/// it (an older Windows has no <c>AMRunningMode</c>).
/// </summary>
/// <param name="AMServiceEnabled">The antimalware service is enabled.</param>
/// <param name="AntivirusEnabled">Antivirus protection is enabled.</param>
/// <param name="RealTimeProtectionEnabled">Real-time (on-access) protection is on.</param>
/// <param name="RunningMode"><c>AMRunningMode</c>: <c>Normal</c>, <c>Passive Mode</c>, <c>SxS Passive Mode</c>, <c>EDR Block Mode</c>, …</param>
public sealed record DefenderStatus(bool? AMServiceEnabled, bool? AntivirusEnabled, bool? RealTimeProtectionEnabled, string? RunningMode);

/// <summary>Defender isn't installed: no WinDefend service, or no Defender WMI namespace or class.</summary>
public sealed record DefenderMissing(string Reason);

/// <summary>The WinDefend service exists but isn't running (another antivirus product, or Defender turned off).</summary>
public sealed record DefenderServiceNotRunning(string State);

/// <summary>A call to Defender failed or didn't answer in time.</summary>
public sealed record DefenderCallFailed(string Reason);

public union DefenderStatusResult(DefenderStatus, DefenderMissing, DefenderServiceNotRunning, DefenderCallFailed);

/// <summary>Defender's preferences that matter here (<c>MSFT_MpPreference</c>).</summary>
/// <param name="ExclusionPaths"><c>ExclusionPath</c>: the folder and file exclusions, as Defender stores them.</param>
/// <param name="DisableAutoExclusions"><c>DisableAutoExclusions</c>: true when the server role's automatic exclusions are off.</param>
public sealed record DefenderPreferences(IReadOnlyList<string> ExclusionPaths, bool? DisableAutoExclusions);

public union DefenderPreferencesResult(DefenderPreferences, DefenderMissing, DefenderCallFailed);

/// <summary>Defender accepted the change (which doesn't prove it took effect: read the preferences back).</summary>
public sealed record DefenderChanged;

public union DefenderChangeResult(DefenderChanged, DefenderCallFailed);

/// <summary>
/// Microsoft Defender Antivirus, as the <c>defender</c> command needs it. Only that command (and the MSI through it)
/// changes antivirus settings; the agent service never does. Tests use a fake; <see cref="WindowsDefenderClient"/> talks
/// to Defender over MI.
/// </summary>
public interface IDefenderClient
{
    Task<DefenderStatusResult> GetStatusAsync(CancellationToken cancellationToken);

    Task<DefenderPreferencesResult> GetPreferencesAsync(CancellationToken cancellationToken);

    /// <summary>Adds <paramref name="path"/> to <c>ExclusionPath</c> (what <c>Add-MpPreference -ExclusionPath</c> does).</summary>
    Task<DefenderChangeResult> AddExclusionAsync(string path, CancellationToken cancellationToken);

    /// <summary>Removes <paramref name="path"/> from <c>ExclusionPath</c> (what <c>Remove-MpPreference -ExclusionPath</c> does).</summary>
    Task<DefenderChangeResult> RemoveExclusionAsync(string path, CancellationToken cancellationToken);
}

/// <summary>Defender is the antivirus in use on this host.</summary>
public sealed record DefenderActive(DefenderStatus Status);

/// <summary>Defender is installed but isn't the active antivirus; <paramref name="Mode"/> says how (for the message).</summary>
public sealed record DefenderInactive(string Mode);

/// <summary>Defender isn't installed.</summary>
public sealed record DefenderNotInstalled(string Reason);

public union DefenderAvailability(DefenderActive, DefenderInactive, DefenderNotInstalled, DefenderCallFailed);

/// <summary>Whether Defender is the active antivirus (pure; table-tested).</summary>
public static class DefenderModes
{
    /// <summary>The running mode of an active Defender.</summary>
    public const string Normal = "Normal";

    /// <summary>
    /// Active = the antimalware service and antivirus aren't reported disabled, and the running mode is <c>Normal</c> (or not
    /// reported, on a Windows without <c>AMRunningMode</c>). Passive, SxS passive and EDR block mode are inactive: another
    /// antivirus product does the scanning, and changing Defender's exclusions there would change nothing useful.
    /// </summary>
    public static DefenderAvailability Classify(DefenderStatusResult status) => status.Value switch
    {
        DefenderMissing missing => new DefenderNotInstalled(missing.Reason),
        DefenderServiceNotRunning stopped => new DefenderInactive($"the WinDefend service is {stopped.State}"),
        DefenderCallFailed failed => failed,
        DefenderStatus { RunningMode: { Length: > 0 } mode } when !string.Equals(mode.Trim(), Normal, StringComparison.OrdinalIgnoreCase) => new DefenderInactive(mode.Trim()),
        DefenderStatus { AMServiceEnabled: false } => new DefenderInactive("its antimalware service is disabled"),
        DefenderStatus { AntivirusEnabled: false } => new DefenderInactive("its antivirus protection is turned off"),
        DefenderStatus active => new DefenderActive(active),
        _ => new DefenderCallFailed("no status"),
    };
}
