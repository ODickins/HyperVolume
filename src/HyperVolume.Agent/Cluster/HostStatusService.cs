using System.Text.Json;
using System.Text.Json.Serialization;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Cluster;

/// <summary><c>&lt;VhdRoot&gt;\_hosts\&lt;hostname&gt;.json</c>: what one agent is running on.</summary>
/// <param name="HyperVUnavailableSinceUtc">
/// Since when that host's agent can't list its VMs (it holds the leases it last saw and changes nothing); null while
/// Hyper-V answers. Lets other hosts' <c>volume show</c>/<c>support</c> say why a lease is being held.
/// </param>
public sealed record HostStatus(
    string HostName,
    string AgentVersion,
    string? AppliedConfigHash,
    DateTimeOffset? AppliedAtUtc,
    DateTimeOffset LastHeartbeatUtc,
    Guid? StorageId,
    DateTimeOffset? HyperVUnavailableSinceUtc = null);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, WriteIndented = true)]
[JsonSerializable(typeof(HostStatus))]
internal sealed partial class HostStatusJsonContext : JsonSerializerContext;

public sealed record HostConfigHash(string HostName, string? Hash);

public sealed record HostStorageId(string HostName, Guid StorageId);

/// <summary>What the other live hosts report, compared with this one.</summary>
public sealed record HostSyncFindings(IReadOnlyList<HostConfigHash> OutOfSync, IReadOnlyList<HostStorageId> StorageIdMismatches)
{
    public static readonly HostSyncFindings None = new([], []);
}

public interface IHostSyncState
{
    HostSyncFindings Current { get; }
}

/// <summary>
/// Writes this host's status file (on every config apply and every <see cref="HeartbeatInterval"/>) and compares the
/// other live hosts' files with it: a different applied config hash that has lasted longer than
/// <see cref="SettleTime"/> is <c>ConfigOutOfSync</c> (Warning), a different storage ID is <c>StorageIdMismatch</c> (Error: hosts may be looking at different copies of the root). Files whose
/// heartbeat is older than <see cref="StaleAfter"/> are ignored. Writes only while the root is available.
/// </summary>
public sealed class HostStatusService(
    AgentOptions agent,
    IVhdRootState vhdRoot,
    IClusterConfigState clusterConfig,
    HostIdentity host,
    IPoolFolderCreator folderCreator,
    TimeProvider timeProvider,
    ILogger<HostStatusService> logger,
    LeaseHoldState? holdState = null) : BackgroundService, IHostSyncState
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10);

    /// <summary>The shortest <see cref="SettleTime"/>, whatever the poll interval (room for clock skew between hosts).</summary>
    public static readonly TimeSpan MinimumSettleTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long two hosts may run different cluster.json hashes before it counts as out of sync. Every host polls
    /// cluster.json on its own <c>Agent:ClusterConfigPollSeconds</c> cycle, so after a change (a <c>logs level</c> or
    /// <c>pool set</c>) the last host applies it up to one poll later; two polls, and at least
    /// <see cref="MinimumSettleTime"/>, leave room for that and for clock skew.
    /// </summary>
    public static TimeSpan SettleTime(int pollSeconds)
    {
        var twoPolls = TimeSpan.FromSeconds(2.0 * pollSeconds);
        return twoPolls > MinimumSettleTime ? twoPolls : MinimumSettleTime;
    }

    /// <summary>
    /// True when <paramref name="other"/> runs a different cluster.json hash than this host and has for longer than
    /// <paramref name="settle"/>. The difference started no later than the newer of the two hosts' last applies, so a
    /// difference younger than that is a change still on its way to one of them, not a host stuck on other settings.
    /// With neither apply time known, any difference counts.
    /// </summary>
    public static bool IsOutOfSync(string? myHash, DateTimeOffset? myAppliedAt, HostStatus other, DateTimeOffset now, TimeSpan settle)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (string.Equals(other.AppliedConfigHash, myHash, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        DateTimeOffset? latest = (myAppliedAt, other.AppliedAtUtc) switch
        {
            ({ } a, { } b) => a > b ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
        return latest is not { } since || now - since >= settle;
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly TimedSuppressor _warnings = new(timeProvider, WarningInterval);
    private volatile HostSyncFindings _findings = HostSyncFindings.None;
    private (string? Hash, Guid? StorageId, DateTimeOffset? HyperVUnavailableSince, DateTimeOffset At)? _lastWritten;
    private volatile bool _applied;

    public HostSyncFindings Current => _findings;

    public static string FileFor(string root, string hostName) => Path.Combine(VolumeFiles.HostsFolderPath(root), hostName + ".json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        clusterConfig.Applied += OnApplied;
        if (holdState is not null)
        {
            holdState.AvailabilityChanged += OnAvailabilityChanged;
        }

        try
        {
            await clusterConfig.WhenFirstLoaded.WaitAsync(stoppingToken).ConfigureAwait(false);
            await RunOnceSafelyAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(agent.ClusterConfigPollSeconds), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunOnceSafelyAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            clusterConfig.Applied -= OnApplied;
            if (holdState is not null)
            {
                holdState.AvailabilityChanged -= OnAvailabilityChanged;
            }
        }
    }

    /// <summary>Write this host's file if due (or the config changed), then compare with the other hosts.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (vhdRoot.RequireAvailable().Value is not VhdRootReady ready)
            {
                return;
            }

            var now = timeProvider.GetUtcNow();
            var status = clusterConfig.Current;
            var storageId = vhdRoot.StorageId;
            var unavailableSince = holdState?.HyperVUnavailableSince;
            var due = _applied
                || _lastWritten is not { } last
                || last.Hash != status.Hash
                || last.StorageId != storageId
                || last.HyperVUnavailableSince != unavailableSince
                || now - last.At >= HeartbeatInterval;
            if (due)
            {
                _applied = false;
                Write(ready.Path, new HostStatus(host.HostName, AgentInfo.Version, status.Hash, status.AppliedAtUtc, now, storageId, unavailableSince));
            }

            _findings = Compare(ready.Path, host.HostName, status.Hash, status.AppliedAtUtc, storageId, now,
                SettleTime(agent.ClusterConfigPollSeconds),
                (file, error) => logger.LogDebug("Skipping unreadable host status file {File}: {Error}", file, error));
            Report(_findings);
        }
        finally
        {
            _lock.Release();
        }
    }

    private void OnApplied(ClusterConfigStatus status)
    {
        _applied = true;
        _ = Task.Run(() => RunOnceSafelyAsync(CancellationToken.None));
    }

    /// <summary>Written when the Hyper-V state changes, not only at the heartbeat (amendment S9).</summary>
    private void OnAvailabilityChanged()
    {
        _applied = true;
        _ = Task.Run(() => RunOnceSafelyAsync(CancellationToken.None));
    }

    private async Task RunOnceSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunOnceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Updating the host status files failed; retrying on the next poll");
        }
    }

    private void Write(string root, HostStatus status)
    {
        var folder = VolumeFiles.HostsFolderPath(root);
        var path = FileFor(root, status.HostName);
        var temp = Path.Combine(folder, $".{status.HostName}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (!Directory.Exists(folder))
            {
                // Re-check the marker right before creating anything under the root.
                if (!File.Exists(VhdRootMarker.PathFor(root)))
                {
                    return;
                }

                folderCreator.Create(folder);
            }

            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(status, HostStatusJsonContext.Default.HostStatus));
            File.Move(temp, path, overwrite: true);
            _lastWritten = (status.AppliedConfigHash, status.StorageId, status.HyperVUnavailableSinceUtc, status.LastHeartbeatUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_warnings.ShouldLog("write"))
            {
                logger.LogWarning("Cannot write the host status file {Path}: {Error}", path, ex.Message);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Compares the other live hosts' status files with this host's applied hash and storage ID: what the service reports
    /// (<c>ConfigOutOfSync</c>, <c>StorageIdMismatch</c>), and what <c>support snapshot</c> records (taking
    /// <paramref name="myHash"/> and <paramref name="myAppliedAt"/> from its own <c>_hosts</c> file). A different hash
    /// counts only once it is older than <paramref name="settle"/> (<see cref="IsOutOfSync"/>). Files older than
    /// <see cref="StaleAfter"/> are ignored;
    /// unreadable ones are skipped (<paramref name="skipped"/> is told the file and why). Read-only.
    /// </summary>
    public static HostSyncFindings Compare(
        string root,
        string myHostName,
        string? myHash,
        DateTimeOffset? myAppliedAt,
        Guid? myStorageId,
        DateTimeOffset now,
        TimeSpan settle,
        Action<string, string>? skipped = null)
    {
        ArgumentNullException.ThrowIfNull(myHostName);
        var folder = VolumeFiles.HostsFolderPath(root);
        if (!Directory.Exists(folder))
        {
            return HostSyncFindings.None;
        }

        var outOfSync = new List<HostConfigHash>();
        var mismatches = new List<HostStorageId>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.Equals(name, myHostName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (Read(file, out var reason) is not { } other)
            {
                // A file that parses to nothing is skipped silently, as it always was; only real failures are reported.
                if (reason is not null)
                {
                    skipped?.Invoke(file, reason);
                }

                continue;
            }

            if (now - other.LastHeartbeatUtc > StaleAfter)
            {
                continue;
            }

            var otherName = string.IsNullOrWhiteSpace(other.HostName) ? name : other.HostName;
            if (IsOutOfSync(myHash, myAppliedAt, other, now, settle))
            {
                outOfSync.Add(new HostConfigHash(otherName, other.AppliedConfigHash));
            }

            if (other.StorageId is { } theirs && myStorageId is { } mine && theirs != mine)
            {
                mismatches.Add(new HostStorageId(otherName, theirs));
            }
        }

        return new HostSyncFindings(
            [.. outOfSync.OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)],
            [.. mismatches.OrderBy(h => h.HostName, StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// One host status file, or null when it can't be read or parsed (<paramref name="reason"/> says why; null when the
    /// file simply holds no status, e.g. <c>null</c>). Read sharing read, write and delete, so a reader never makes an
    /// agent's replace of its own file fail.
    /// </summary>
    public static HostStatus? Read(string file, out string? reason)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return Parse(memory.ToArray(), out reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>A host status file's content, or null (see <see cref="Read"/>).</summary>
    public static HostStatus? Parse(byte[] content, out string? reason)
    {
        try
        {
            reason = null;
            return JsonSerializer.Deserialize(content, HostStatusJsonContext.Default.HostStatus);
        }
        catch (JsonException ex)
        {
            reason = ex.Message;
            return null;
        }
    }

    /// <summary>True when <paramref name="status"/>'s heartbeat is within <see cref="StaleAfter"/> of <paramref name="now"/>.</summary>
    public static bool IsLive(HostStatus status, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        return now - status.LastHeartbeatUtc <= StaleAfter;
    }

    private void Report(HostSyncFindings findings)
    {
        if (findings.OutOfSync.Count == 0)
        {
            _warnings.Clear("out-of-sync");
        }
        else if (_warnings.ShouldLog("out-of-sync"))
        {
            logger.LogWarning(
                "Cluster settings out of sync: this host applied {Hash}, but {Hosts}. Every host should run the same cluster.json; check each host's log for why it rejected or couldn't read it.",
                clusterConfig.Current.Hash ?? "none", Describe(findings.OutOfSync));
        }

        if (findings.StorageIdMismatches.Count == 0)
        {
            _warnings.Clear("storage-id");
        }
        else if (_warnings.ShouldLog("storage-id"))
        {
            logger.LogError(
                "Storage ID mismatch: this host reads storage ID {StorageId} from the VHDX root marker, but {Hosts}. Hosts may be looking at different copies of the root; check the CSV and replication before changing anything.",
                vhdRoot.StorageId, string.Join(", ", findings.StorageIdMismatches.Select(m => $"{m.HostName} reports {m.StorageId}")));
        }
    }

    public static string Describe(IEnumerable<HostConfigHash> hosts) =>
        string.Join(", ", hosts.Select(h => $"{h.HostName} applied {h.Hash ?? "none"}"));
}
