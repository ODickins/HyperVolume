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
public sealed record HostStatus(
    string HostName,
    string AgentVersion,
    string? AppliedConfigHash,
    DateTimeOffset? AppliedAtUtc,
    DateTimeOffset LastHeartbeatUtc,
    Guid? StorageId);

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
/// other live hosts' files with it: a different applied config hash is <c>ConfigOutOfSync</c> (Warning), a different
/// storage ID is <c>StorageIdMismatch</c> (Error: hosts may be looking at different copies of the root). Files whose
/// heartbeat is older than <see cref="StaleAfter"/> are ignored. Writes only while the root is available.
/// </summary>
public sealed class HostStatusService(
    AgentOptions agent,
    IVhdRootState vhdRoot,
    IClusterConfigState clusterConfig,
    HostIdentity host,
    IPoolFolderCreator folderCreator,
    TimeProvider timeProvider,
    ILogger<HostStatusService> logger) : BackgroundService, IHostSyncState
{
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan WarningInterval = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly TimedSuppressor _warnings = new(timeProvider, WarningInterval);
    private volatile HostSyncFindings _findings = HostSyncFindings.None;
    private (string? Hash, Guid? StorageId, DateTimeOffset At)? _lastWritten;
    private volatile bool _applied;

    public HostSyncFindings Current => _findings;

    public static string FileFor(string root, string hostName) => Path.Combine(VolumeFiles.HostsFolderPath(root), hostName + ".json");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        clusterConfig.Applied += OnApplied;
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
            var due = _applied
                || _lastWritten is not { } last
                || last.Hash != status.Hash
                || last.StorageId != storageId
                || now - last.At >= HeartbeatInterval;
            if (due)
            {
                _applied = false;
                Write(ready.Path, new HostStatus(host.HostName, AgentInfo.Version, status.Hash, status.AppliedAtUtc, now, storageId));
            }

            _findings = Compare(ready.Path, status.Hash, storageId, now);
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
            _lastWritten = (status.AppliedConfigHash, status.StorageId, status.LastHeartbeatUtc);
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

    private HostSyncFindings Compare(string root, string? myHash, Guid? myStorageId, DateTimeOffset now)
    {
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
            if (string.Equals(name, host.HostName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HostStatus? other;
            try
            {
                other = JsonSerializer.Deserialize(File.ReadAllBytes(file), HostStatusJsonContext.Default.HostStatus);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogDebug("Skipping unreadable host status file {File}: {Error}", file, ex.Message);
                continue;
            }

            if (other is null || now - other.LastHeartbeatUtc > StaleAfter)
            {
                continue;
            }

            var otherName = string.IsNullOrWhiteSpace(other.HostName) ? name : other.HostName;
            if (!string.Equals(other.AppliedConfigHash, myHash, StringComparison.OrdinalIgnoreCase))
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
