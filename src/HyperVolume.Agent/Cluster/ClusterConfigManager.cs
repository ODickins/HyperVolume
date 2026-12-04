using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Cluster;

/// <summary>Where this host keeps its last-known-good copy of cluster.json (beside agent.json).</summary>
public sealed record ClusterConfigFiles(string LastGoodPath)
{
    public const string LastGoodFileName = "cluster.lastgood.json";

    public static ClusterConfigFiles BesideSettings(string settingsPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settingsPath))!, LastGoodFileName));
}

/// <summary>
/// Owns the shared cluster settings (<c>&lt;VhdRoot&gt;\_config\cluster.json</c>): seeds it if missing, polls it every
/// <see cref="AgentOptions.ClusterConfigPollSeconds"/> (no file-change notifications: unreliable on CSVs edited from
/// another node), validates every change in full and only then pushes it into <see cref="ClusterConfigurationProvider"/>
/// (which makes every <c>IOptionsMonitor</c> reload). Invalid content never replaces a working configuration. Keeps a
/// last-known-good copy locally for startups while the CSV is unreachable.
/// </summary>
public sealed class ClusterConfigManager(
    AgentOptions agent,
    SettingsLoaded settings,
    ClusterConfigFiles files,
    IVhdRootState vhdRoot,
    ClusterConfigurationProvider provider,
    IPoolFolderCreator folderCreator,
    TimeProvider timeProvider,
    ILogger<ClusterConfigManager> logger) : BackgroundService, IClusterConfigState
{
    public const string FileName = "cluster.json";

    private readonly TaskCompletionSource _firstLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private volatile ClusterConfigStatus _status = ClusterConfigStatus.None;
    private IReadOnlyDictionary<string, string?>? _appliedData;
    private string? _lastRejectedHash;
    private bool _legacyWarned;
    private string? _seedProblem;
    private string? _readProblem;

    public ClusterConfigStatus Current => _status;

    public Task WhenFirstLoaded => _firstLoaded.Task;

    public event Action<ClusterConfigStatus>? Applied;

    public static string SharedPath(string root) => Path.Combine(root, VolumeFiles.ConfigFolder, FileName);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await vhdRoot.WhenFirstChecked.WaitAsync(stoppingToken).ConfigureAwait(false);
            await LoadAtStartupAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(agent.ClusterConfigPollSeconds), timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await PollSafelyAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _firstLoaded.TrySetResult();
        }
    }

    /// <summary>
    /// Startup order: shared cluster.json if the root is available and it's valid (seeding it first if missing); else the
    /// last-known-good copy (Warning); else no configuration (mutating requests refused, reconciler idle; keeps polling).
    /// </summary>
    public async Task LoadAtStartupAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!TryShared())
            {
                switch (File.Exists(files.LastGoodPath) ? ClusterSettingsLoader.Load(files.LastGoodPath).Value : null)
                {
                    case ClusterSettingsLoaded lastGood:
                        logger.LogWarning(
                            "Using the last-known-good cluster settings {Path} (hash {Hash}): the shared cluster.json is unreachable or invalid. The shared file is applied as soon as it is valid.",
                            files.LastGoodPath, lastGood.Hash);
                        Apply(lastGood, File.ReadAllBytes(files.LastGoodPath), ClusterConfigSource.LastKnownGood);
                        break;
                    case ClusterSettingsInvalid invalid:
                        logger.LogError("The last-known-good cluster settings {Path} are invalid and were not used: {Errors}", invalid.Path, string.Join(" ", invalid.Errors));
                        WarnNoConfig();
                        break;
                    default:
                        WarnNoConfig();
                        break;
                }
            }
        }
        finally
        {
            _lock.Release();
            _firstLoaded.TrySetResult();
        }
    }

    /// <summary>One poll: seed if missing, and apply cluster.json if it changed and is valid.</summary>
    public async Task PollAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryShared();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task PollSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await PollAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Checking cluster.json failed; retrying on the next poll");
        }
    }

    /// <summary>True: shared settings applied (now or already). False: unavailable, missing, unreadable or invalid.</summary>
    private bool TryShared()
    {
        if (vhdRoot.RequireAvailable().Value is not VhdRootReady ready)
        {
            return false;
        }

        var path = SharedPath(ready.Path);
        EnsureSharedExists(ready.Path, path);
        WarnAboutLocalSections(path);

        // Read and hash on every poll: the file is small, and a last-write-time check alone misses an edit within the
        // timestamp's resolution (or a copy that preserves it). The hash decides whether anything changed.
        byte[] content;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            content = ReadBriefly(path);
            _readProblem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not recorded as seen: retried on the next poll (e.g. an editor holding the file mid-save).
            if (_readProblem != ex.Message)
            {
                _readProblem = ex.Message;
                logger.LogWarning("Cannot read {Path}; keeping the current cluster settings and retrying: {Error}", path, ex.Message);
            }

            return false;
        }

        var hash = ClusterSettingsLoader.HashOf(content);
        if (hash == _status.Hash)
        {
            if (_status.Source != ClusterConfigSource.Shared)
            {
                _status = _status with { Source = ClusterConfigSource.Shared };
                logger.LogInformation("Shared cluster.json {Path} is reachable and matches the last-known-good settings (hash {Hash}); now using it", path, hash);
                Applied?.Invoke(_status);
            }

            _lastRejectedHash = null;
            return true;
        }

        if (hash == _lastRejectedHash)
        {
            return false;
        }

        switch (ClusterSettingsLoader.FromJson(path, content).Value)
        {
            case ClusterSettingsLoaded loaded:
                _lastRejectedHash = null;
                Apply(loaded, content, ClusterConfigSource.Shared);
                return true;

            case ClusterSettingsInvalid invalid:
                _lastRejectedHash = hash;
                logger.LogError(
                    "{Path} (hash {Hash}) is invalid and was not applied; keeping the current cluster settings ({Source}, hash {CurrentHash}). Problems: {Errors}",
                    path, hash, _status.Source, _status.Hash ?? "none", string.Join(" ", invalid.Errors));
                return false;

            default:
                return false;
        }
    }

    private void Apply(ClusterSettingsLoaded loaded, byte[] content, ClusterConfigSource source)
    {
        var previous = _status;
        var changed = ClusterSettingsLoader.ChangedSections(_appliedData, loaded.Data);
        provider.Apply(loaded.Data);
        _appliedData = loaded.Data;
        _status = new ClusterConfigStatus(source, loaded.Hash, loaded.Settings.SchemaVersion, timeProvider.GetUtcNow());

        logger.LogInformation(
            "Applied cluster settings from {Source} {Path}: hash {OldHash} -> {NewHash}; changed: {Sections}",
            source, loaded.Path, previous.Hash ?? "none", loaded.Hash, changed.Count == 0 ? "nothing" : string.Join(", ", changed));
        if (loaded.UnknownKeys.Count > 0)
        {
            logger.LogDebug("Ignored unknown keys in {Path}: {Keys}", loaded.Path, string.Join(", ", loaded.UnknownKeys));
        }

        if (loaded.IsNewerSchema)
        {
            logger.LogWarning(
                "{Path} has schemaVersion {SchemaVersion}, newer than this agent understands ({Supported}); applying the keys it knows and ignoring the rest. Upgrade this agent.",
                loaded.Path, loaded.Settings.SchemaVersion, ClusterSettings.CurrentSchemaVersion);
        }

        if (source == ClusterConfigSource.Shared)
        {
            WriteLastGood(content);
        }

        Applied?.Invoke(_status);
    }

    /// <summary>Atomic: a temp file beside it, then a move with overwrite.</summary>
    private void WriteLastGood(byte[] content)
    {
        var temp = $"{files.LastGoodPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(files.LastGoodPath)!);
            File.WriteAllBytes(temp, content);
            File.Move(temp, files.LastGoodPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot write the last-known-good cluster settings {Path}: {Error}", files.LastGoodPath, ex.Message);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>
    /// Creates cluster.json if it's missing, only while the root is available and its marker exists. Exclusive: the file
    /// is written to a temp name in <c>_config</c> and moved into place without overwrite, so of two hosts racing exactly
    /// one wins and the other reads the winner's file.
    /// </summary>
    private void EnsureSharedExists(string root, string path)
    {
        if (File.Exists(path) || !File.Exists(VhdRootMarker.PathFor(root)))
        {
            return;
        }

        string seed;
        string origin;
        if (settings.Legacy.Any && settings.Legacy.Json is { } legacy)
        {
            if (ClusterSettingsLoader.FromJson(settings.Path, ClusterSettingsLoader.Utf8(legacy)).Value is ClusterSettingsInvalid invalid)
            {
                var problem = string.Join(" ", invalid.Errors);
                if (_seedProblem != problem)
                {
                    _seedProblem = problem;
                    logger.LogError(
                        "Not creating {Path}: the cluster sections still in {SettingsPath} ({Sections}) are invalid, and seeding from defaults would drop them. Fix them or create cluster.json by hand. Problems: {Errors}",
                        path, settings.Path, string.Join(", ", settings.Legacy.Names), problem);
                }

                return;
            }

            seed = legacy + Environment.NewLine;
            origin = $"the cluster sections in {settings.Path} ({string.Join(", ", settings.Legacy.Names)})";
        }
        else
        {
            seed = ClusterSettingsLoader.DefaultDocument();
            origin = "built-in defaults";
        }

        var folder = Path.GetDirectoryName(path)!;
        var temp = Path.Combine(folder, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (!Directory.Exists(folder))
            {
                folderCreator.Create(folder);
            }

            File.WriteAllBytes(temp, ClusterSettingsLoader.Utf8(seed));
            File.Move(temp, path, overwrite: false);
            logger.LogInformation("Created the shared cluster settings {Path} from {Origin}", path, origin);
        }
        catch (IOException) when (File.Exists(path))
        {
            logger.LogDebug("Another host created {Path} first; using its file", path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot create {Path}: {Error}", path, ex.Message);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Delays between read attempts of an existing cluster.json that can't be opened right now.</summary>
    internal static readonly TimeSpan[] ReadRetryDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(400)];

    /// <summary>
    /// Reads the file, retrying briefly (under a second in all) while it exists but can't be opened: a file just created
    /// by another host is often held for a moment by an antivirus or backup scanner (a sharing violation or access
    /// denied). Without the retry a host would start with no settings until the next poll. Other errors, and the last
    /// attempt's, are thrown to the caller.
    /// </summary>
    private static byte[] ReadBriefly(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException and not FileNotFoundException and not DirectoryNotFoundException or UnauthorizedAccessException
                && attempt < ReadRetryDelays.Length)
            {
                Thread.Sleep(ReadRetryDelays[attempt] * (0.5 + Random.Shared.NextDouble() / 2));
            }
        }
    }

    /// <summary>Once cluster.json exists, cluster sections left in the local agent.json are ignored (never edited).</summary>
    private void WarnAboutLocalSections(string sharedPath)
    {
        if (_legacyWarned || !settings.Legacy.Any || !File.Exists(sharedPath))
        {
            return;
        }

        _legacyWarned = true;
        logger.LogWarning(
            "{SettingsPath} still contains cluster sections ({Sections}). They are ignored: the shared {SharedPath} is used instead. Remove them from the local file to avoid confusion.",
            settings.Path, string.Join(", ", settings.Legacy.Names), sharedPath);
    }

    private void WarnNoConfig() =>
        logger.LogWarning(
            "No cluster settings: the shared cluster.json is unreachable or invalid and there is no valid last-known-good copy ({Path}). The handshake works, but every create/attach/detach/resize/delete is refused (clusterConfigUnavailable) and the reconciler does nothing until cluster.json is valid.",
            files.LastGoodPath);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
