using System.Globalization;
using HyperVolume.Agent.HyperV;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace HyperVolume.Agent.Defender;

/// <summary>
/// Microsoft Defender Antivirus over MI (local session), as the Defender PowerShell module does it: the WinDefend
/// service (<c>root\cimv2</c> <c>Win32_Service</c>), then <c>root\Microsoft\Windows\Defender</c>: <c>MSFT_MpComputerStatus</c>
/// (<c>Get-MpComputerStatus</c>), <c>MSFT_MpPreference</c> (<c>Get-MpPreference</c>) and its static methods <c>Add</c> and
/// <c>Remove</c> with an <c>ExclusionPath</c> string array (<c>Add-</c>/<c>Remove-MpPreference -ExclusionPath</c>).
/// Every operation carries <paramref name="timeout"/> and the caller's token, and every call runs on the thread pool and is
/// abandoned after the timeout + <see cref="GuardedHyperVHost.GuardMargin"/>, so a hung WMI provider can't hang the
/// command (or the MSI that runs it). Reading <c>ExclusionPath</c> needs an elevated caller. <b>Verify on a real host</b>
/// the class, property and method names, and which errors a host without Defender, with Defender passive and with
/// exclusions managed by policy or tamper protection returns.
/// </summary>
public sealed class WindowsDefenderClient(TimeSpan timeout) : IDefenderClient
{
    public const string Namespace = @"root\Microsoft\Windows\Defender";

    /// <summary>Each Defender operation's limit (the command's; Defender has nothing to do with Hyper-V's timeout).</summary>
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(30);
    private const string ServiceNamespace = @"root\cimv2";
    private const string PreferenceClass = "MSFT_MpPreference";
    private const string ExclusionPathParameter = "ExclusionPath";
    private const string Wql = "WQL";

    public Task<DefenderStatusResult> GetStatusAsync(CancellationToken cancellationToken) =>
        BoundedAsync<DefenderStatusResult>(token =>
        {
            using var session = CimSession.Create(null);
            using var options = Options(token);
            var service = Query(session, ServiceNamespace, "SELECT Name, State FROM Win32_Service WHERE Name = 'WinDefend'", options).FirstOrDefault();
            if (service is null)
            {
                return new DefenderMissing("the WinDefend service doesn't exist");
            }

            var state = service["State"] as string;
            if (!string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase))
            {
                return new DefenderServiceNotRunning(string.IsNullOrWhiteSpace(state) ? "not running" : state.ToLowerInvariant());
            }

            var status = Query(session, Namespace, "SELECT * FROM MSFT_MpComputerStatus", options).FirstOrDefault();
            return status is null
                ? new DefenderMissing("MSFT_MpComputerStatus has no instance")
                : new DefenderStatus(
                    status["AMServiceEnabled"] as bool?,
                    status["AntivirusEnabled"] as bool?,
                    status["RealTimeProtectionEnabled"] as bool?,
                    status["AMRunningMode"] as string);
        }, failed => failed, missing => missing, cancellationToken);

    public Task<DefenderPreferencesResult> GetPreferencesAsync(CancellationToken cancellationToken) =>
        BoundedAsync<DefenderPreferencesResult>(token =>
        {
            using var session = CimSession.Create(null);
            using var options = Options(token);
            var preference = Query(session, Namespace, $"SELECT * FROM {PreferenceClass}", options).FirstOrDefault();
            return preference is null
                ? new DefenderMissing($"{PreferenceClass} has no instance")
                : new DefenderPreferences(
                    (preference[ExclusionPathParameter] as string[] ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(),
                    preference["DisableAutoExclusions"] as bool?);
        }, failed => failed, missing => missing, cancellationToken);

    public Task<DefenderChangeResult> AddExclusionAsync(string path, CancellationToken cancellationToken) => ChangeAsync("Add", path, cancellationToken);

    public Task<DefenderChangeResult> RemoveExclusionAsync(string path, CancellationToken cancellationToken) => ChangeAsync("Remove", path, cancellationToken);

    private Task<DefenderChangeResult> ChangeAsync(string method, string path, CancellationToken cancellationToken) =>
        BoundedAsync<DefenderChangeResult>(token =>
        {
            using var session = CimSession.Create(null);
            using var options = Options(token);
            using var parameters = new CimMethodParametersCollection
            {
                CimMethodParameter.Create(ExclusionPathParameter, new[] { path }, CimType.StringArray, CimFlags.In),
            };
            using var result = session.InvokeMethod(Namespace, PreferenceClass, method, parameters, options);
            var returnValue = result.ReturnValue?.Value is { } value ? Convert.ToUInt32(value, CultureInfo.InvariantCulture) : 0u;
            return returnValue == 0
                ? new DefenderChanged()
                : new DefenderCallFailed($"{PreferenceClass}.{method} returned {returnValue} (0x{returnValue:x8})");
        }, failed => failed, missing => new DefenderCallFailed(missing.Reason), cancellationToken);

    private CimOperationOptions Options(CancellationToken token) => new() { Timeout = timeout, CancellationToken = token };

    /// <summary>Each instance's properties, read in full inside the call (so the enumeration is timed like the rest).</summary>
    private static List<Dictionary<string, object?>> Query(CimSession session, string cimNamespace, string wql, CimOperationOptions options)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (var instance in session.QueryInstances(cimNamespace, Wql, wql, options))
        {
            using (instance)
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in instance.CimInstanceProperties)
                {
                    row[property.Name] = property.Value;
                }

                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// Runs <paramref name="call"/> on the thread pool with a token cancelled at the timeout, and waits at most the timeout
    /// + <see cref="GuardedHyperVHost.GuardMargin"/>: a call still running then is abandoned and answered as failed. A missing
    /// namespace or class (or a not-found error) is Defender not installed; any other MI error is a failed call.
    /// </summary>
    private async Task<T> BoundedAsync<T>(Func<CancellationToken, T> call, Func<DefenderCallFailed, T> onFailed, Func<DefenderMissing, T> onMissing, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout);
        var token = budget.Token;
        var work = Task.Run(() =>
        {
            try
            {
                return call(token);
            }
            catch (CimException ex) when (ex.NativeErrorCode is NativeErrorCode.InvalidNamespace or NativeErrorCode.InvalidClass or NativeErrorCode.NotFound)
            {
                return onMissing(new DefenderMissing($"{Namespace}: {ex.NativeErrorCode}"));
            }
            catch (CimException ex)
            {
                return onFailed(new DefenderCallFailed($"{ex.Message.Trim()} (native error {ex.NativeErrorCode}, HRESULT 0x{ex.HResult:x8})"));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return onFailed(new DefenderCallFailed($"Microsoft Defender didn't answer within {timeout.TotalSeconds:0} s"));
            }
        }, CancellationToken.None);

        var limit = timeout + GuardedHyperVHost.GuardMargin;
        try
        {
            return await work.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return onFailed(new DefenderCallFailed($"Microsoft Defender didn't answer within {limit.TotalSeconds:0} s"));
        }
    }
}
