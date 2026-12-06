using System.Text;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary>What a snapshot (and the other <c>support</c> verbs) runs against; tests supply fakes.</summary>
/// <param name="HostName">This host's short name (<c>Environment.MachineName</c>).</param>
/// <param name="DataDirectory"><c>%ProgramData%\HyperVolume</c>.</param>
/// <param name="FolderCreator">Creates folders with the protected SYSTEM + Administrators DACL at creation.</param>
/// <param name="FileCreator">Creates pack zips with that DACL at creation.</param>
public sealed record SupportEnvironment(
    string SettingsPath,
    string HostName,
    string DataDirectory,
    TimeProvider Time,
    SupportSystem System,
    IHyperVHost HyperV,
    IPoolKeyAclVerifier Acl,
    IPoolFolderCreator FolderCreator,
    IRestrictedFileCreator FileCreator,
    IDiskSpaceProbe DiskSpace)
{
    /// <summary>The volume file stat (tests fake I/O errors).</summary>
    public Func<string, VolumeFileStat> Stat { get; init; } = VolumeFiles.Stat;

    /// <summary>How long the VHDX root gets to answer (amendment 6).</summary>
    public TimeSpan RootTimeout { get; init; } = SupportTarget.RootTimeout;

    /// <summary>After a collector's time is up, how long it gets to stop by itself (the logs collector closes its zip).</summary>
    public TimeSpan CooperativeGrace { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long <c>Directory.Move</c> of the finished snapshot is retried (antivirus holds files briefly).</summary>
    public TimeSpan MoveRetry { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Holds a folder open without delete sharing while it is written (review S4; tests record it).</summary>
    public Func<string, IDisposable> HoldFolder { get; init; } = SupportFiles.HoldFolder;

    /// <summary>The collectors, in order (null = <see cref="SupportSnapshot.DefaultCollectors"/>).</summary>
    public IReadOnlyList<ISupportCollector>? Collectors { get; init; }
}

/// <summary>The snapshot was written to <see cref="Folder"/>.</summary>
public sealed record SnapshotWritten(
    string Folder, string Target, string? FallbackReason, long SizeBytes, IReadOnlyList<CollectorRecord> Collectors, int ScrubbedKeys,
    IReadOnlyList<FileRecord> ScrubbedFiles, IReadOnlyList<string> Warnings);

/// <summary>Nothing was written.</summary>
public sealed record SnapshotRefused(string Reason, int ExitCode, IReadOnlyList<string> Warnings);

/// <summary>Everything was collected, but the staging folder couldn't be renamed: it stays <c>.partial</c>.</summary>
public sealed record SnapshotLeftPartial(string Folder, string Reason);

public union SnapshotOutcome(SnapshotWritten, SnapshotRefused, SnapshotLeftPartial);

/// <summary>
/// <c>support snapshot</c>'s orchestration: the root check and target choice, the space check, the staging folder
/// (<c>.&lt;name&gt;.partial</c>, restricted at creation), each collector with its own timeout, try/catch and sealed
/// output, the targeted volumes' files, <c>summary.txt</c>, <c>README.txt</c> and <c>manifest.json</c> (everything
/// written through the key scrubber), then the move to the final name. Never fails as a whole because one collector
/// failed. Read-only towards the system: only its own folder is written.
/// </summary>
public sealed class SupportSnapshot(SupportEnvironment environment)
{
    /// <summary>Warn when <c>_support</c> holds more than this many snapshots or bytes (amendment 21).</summary>
    public const int WarnSnapshots = 50;

    public const long WarnBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>The space estimate's fixed part (everything but the logs).</summary>
    public const long BaseEstimateBytes = 5L * 1024 * 1024;

    /// <summary>Every collector, in the order they run (later ones use earlier ones' facts).</summary>
    public static IReadOnlyList<ISupportCollector> DefaultCollectors() =>
    [
        new HostOsCollector(),
        new HostHotfixesCollector(),
        new HostHardwareCollector(),
        new HostStorageCollector(),
        new HostNetworkCollector(),
        new HostTimeCollector(),
        new HostDotnetCollector(),
        new HyperVHostCollector(),
        new HyperVVmsCollector(),
        new HyperVGuestServicesCollector(),
        new ClusterCollector(),
        new AgentServiceCollector(),
        new AgentInstallCollector(),
        new AgentSettingsCollector(),
        new HyperVolumeConfigCollector(),
        new HyperVolumePoolsCollector(),
        new HyperVolumeViewCollector(),
        new HyperVolumeKeysCollector(),
        new HyperVolumeAclsCollector(),
        .. EventLogCollector.All,
        new LogsCollector(),
    ];

    public async Task<SnapshotOutcome> RunAsync(SupportOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var env = environment;
        var started = env.Time.GetUtcNow();
        var warnings = new List<string>();
        var settings = SettingsLoader.Load(env.SettingsPath);
        var root = await SupportTarget.CheckRootAsync(settings, env.RootTimeout, env.Time).ConfigureAwait(false);

        SupportTargetChosen target;
        switch (SupportTarget.Choose(root, options.Out, env.DataDirectory, env.FolderCreator, env.Acl).Value)
        {
            case SupportTargetChosen chosen:
                target = chosen;
                break;
            case SupportTargetRefused refused:
                return new SnapshotRefused(refused.Reason, refused.ExitCode, warnings);
            default:
                return new SnapshotRefused("no target", 1, warnings);
        }

        // The scrubber's keys: in memory only. On a thread with a limit, as the root may hang mid-way.
        var keys = await LoadKeysAsync(env, root).ConfigureAwait(false);
        warnings.AddRange(keys.Warnings());

        var context = new SupportContext
        {
            HostName = env.HostName,
            Time = env.Time,
            Options = options,
            SettingsPath = env.SettingsPath,
            Settings = settings,
            Root = root,
            System = env.System,
            HyperV = new ReadOnlyHyperVHost(env.HyperV),
            Acl = env.Acl,
            DiskSpace = env.DiskSpace,
            Scrubber = keys.Scrubber,
            DataDirectory = env.DataDirectory,
            Stat = env.Stat,
            StartedUtc = started,
        };
        var collectors = env.Collectors ?? DefaultCollectors();

        // Plan 07: the shared-volume metadata collector only when VhdRoot\_shared exists (no _shared → manifest unchanged).
        if (env.Collectors is null && await SharedVolumesCollector.IfPresentAsync(root.Usable, env.RootTimeout, env.Time).ConfigureAwait(false) is { Count: > 0 } shared)
        {
            collectors = [.. collectors, .. shared];
        }

        if (target.Kind == SupportTargetKind.Share && SpaceProblem(context, root.Usable!, collectors) is { } space)
        {
            return new SnapshotRefused(space, 1, warnings);
        }

        if (target.Kind == SupportTargetKind.Share)
        {
            warnings.AddRange(SizeWarnings(target.Folder));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var host = SupportPaths.HostPart(env.HostName);
        if (CreateStaging(target.Folder, host, started) is not { } created)
        {
            return new SnapshotRefused($"a new snapshot folder couldn't be created in {target.Folder}", 1, warnings);
        }

        var (name, staging, problem) = created;
        if (problem is not null)
        {
            return new SnapshotRefused(problem, 1, warnings);
        }

        var hold = env.HoldFolder(staging);
        try
        {
            var writer = new SupportWriter(staging, keys.Scrubber);
            var records = new List<CollectorRecord>();
            var masked = new List<MaskedFileRecord>();
            var notes = new List<string>();
            if (target.FallbackReason is { } fallback)
            {
                notes.Add($"not written to the share: {fallback}");
            }

            string[] forbidden = root.Path is { } rootPath ? [VolumeFiles.KeysFolderPath(rootPath)] : [];
            foreach (var collector in collectors)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = await RunAsync(collector, context, staging, forbidden, writer, masked, notes, cancellationToken).ConfigureAwait(false);

                // Error texts reach the manifest, summary.txt and the console: scrubbed like everything else (amendment 9).
                records.Add(record.Error is { } text ? record with { Error = keys.Scrubber.Scrub(text).Text } : record);
            }

            cancellationToken.ThrowIfCancellationRequested();
            foreach (var key in options.TargetVolumes)
            {
                writer.WriteText($"view/{LogsCollector.VolumeFileName(key)}", VolumeText(context, key));
            }

            var keyWarnings = keys.Warnings().ToList();
            writer.WriteText("summary.txt", SupportSummary.Render(new SummaryInput(
                env.HostName, started, AgentInfo.Version, target.Kind, target.FallbackReason, root, context.Facts, records,
                writer.Hits, keyWarnings, options.TargetVolumes)));
            writer.WriteText("README.txt", SupportReadme.Render(env.HostName, started, target.Kind, keys.Scrubber.KeyCount, keyWarnings));
            var manifest = new SupportManifest(
                SupportManifest.CurrentFormatVersion, AgentInfo.Version, env.HostName, started, env.Time.GetUtcNow(), target.Kind, target.FallbackReason,
                new SupportManifestOptions(options.LogDays, options.NoLogs, options.NoEventLog, (int)options.CollectorTimeout.TotalSeconds, options.AllVms,
                    [.. options.TargetVolumes.Select(v => v.ToString())]),
                records, [.. writer.Files], masked,
                new ScrubberRecord(keys.Scrubber.KeyCount, keys.PoolsLoaded, keys.SkippedPools, keys.Rejected, keys.Problem, keys.LegacyNotUsed), notes);
            writer.WriteText(SupportManifest.FileName, SupportJson.Serialize(manifest));

            // Released just before the move: the move needs the folder free.
            hold.Dispose();
            var final = Path.Combine(target.Folder, name);
            if (await MoveAsync(staging, final).ConfigureAwait(false) is { } moveProblem)
            {
                return new SnapshotLeftPartial(staging, keys.Scrubber.Scrub(moveProblem).Text);
            }

            return new SnapshotWritten(final, target.Kind, target.FallbackReason is { } reason ? keys.Scrubber.Scrub(reason).Text : null,
                writer.Files.Sum(f => f.SizeBytes), records, writer.Hits, [.. writer.Files.Where(f => f.ScrubbedKeys > 0)],
                [.. warnings.Select(w => keys.Scrubber.Scrub(w).Text)]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Ctrl+C (C1): nothing half-made is left behind; the caller reports it.
            hold.Dispose();
            SupportStore.DeleteFolder(staging);
            throw;
        }
        finally
        {
            hold.Dispose();
        }
    }

    /// <summary>The scrubber's keys, on a thread with a limit (the root may hang); a timeout means none, and says so.</summary>
    internal static async Task<SupportKeyLoad> LoadKeysAsync(SupportEnvironment env, SupportRoot root)
    {
        var keyLoad = Task.Run(() => SupportKeys.Load(root.Usable, env.Acl, root.Problem));
        try
        {
            return await keyLoad.WaitAsync(env.RootTimeout * 3, env.Time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = keyLoad.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return new SupportKeyLoad(KeyScrubber.None, 0, [], 0,
                $"the key files didn't answer within {(env.RootTimeout * 3).TotalSeconds:0} s: no pool key was loaded, so nothing was scrubbed for keys");
        }
    }

    /// <summary>Runs one collector with its timeout; writes what it produced (or, after a timeout, what it kept).</summary>
    private async Task<CollectorRecord> RunAsync(
        ISupportCollector collector, SupportContext context, string staging, IReadOnlyList<string> forbidden, SupportWriter writer,
        List<MaskedFileRecord> masked, List<string> notes, CancellationToken cancellationToken)
    {
        var time = environment.Time;
        var output = new SupportOutput(staging, forbidden: forbidden, files: environment.FileCreator);
        TimeSpan timeout;
        try
        {
            timeout = collector.Timeout(context);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            timeout = context.Options.CollectorTimeout;
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var start = time.GetTimestamp();

        // The deadline exists before the collector starts, so a hung synchronous call can't delay it. Ctrl+C ends the wait too.
        using var stopWaiting = new CancellationTokenSource();
        var deadline = Task.Delay(timeout, time, stopWaiting.Token);
        var interrupted = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var work = Task.Run(() => collector.CollectAsync(context, output, cancel.Token), CancellationToken.None);
        var first = await Task.WhenAny(work, deadline, interrupted).ConfigureAwait(false);
        await stopWaiting.CancelAsync().ConfigureAwait(false);
        if (first == interrupted)
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            output.Seal();
            _ = work.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            foreach (var (_, temp) in output.Streams)
            {
                TryDelete(temp);
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        var timedOut = first != work;
        var abandoned = false;
        if (timedOut)
        {
            await cancel.CancelAsync().ConfigureAwait(false);
            if (environment.CooperativeGrace > TimeSpan.Zero)
            {
                await Task.WhenAny(work, Task.Delay(environment.CooperativeGrace, time, CancellationToken.None)).ConfigureAwait(false);
            }

            abandoned = !work.IsCompleted;
            if (abandoned)
            {
                _ = work.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        output.Seal();
        var duration = (long)time.GetElapsedTime(start).TotalMilliseconds;
        var status = timedOut ? CollectorStatus.TimedOut
            : work.IsFaulted || work.IsCanceled ? CollectorStatus.Failed
            : output.SkipReason is not null ? CollectorStatus.Skipped
            : CollectorStatus.Ok;
        var error = status switch
        {
            CollectorStatus.TimedOut => $"timed out after {timeout.TotalSeconds:0} s{(abandoned ? "; its work was still running and is abandoned until the process exits" : "")}",
            CollectorStatus.Failed => work.IsCanceled ? "cancelled" : Describe(work.Exception),
            CollectorStatus.Skipped => output.SkipReason,
            _ => null,
        };

        var files = new List<string>();
        foreach (var (path, text, keep) in output.Documents.Where(d => !timedOut || d.Keep))
        {
            writer.WriteText(path, text);
            files.Add(path);
        }

        foreach (var (stream, temp) in output.Streams)
        {
            if (abandoned)
            {
                // Still open by an abandoned thread (or half written): never kept. It was never in the staging folder, and
                // was opened sharing delete, so it can't block the final move either way (C7).
                if (!TryDelete(temp))
                {
                    notes.Add($"{collector.Name}: {stream} couldn't be removed after the timeout (still open); it was never part of the snapshot");
                }

                continue;
            }

            if (File.Exists(temp))
            {
                var full = SupportWriter.FullPath(staging, stream);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.Move(temp, full);
                writer.Record(stream, new FileInfo(full).Length, output.StreamHits(stream));
                files.Add(stream);
            }
        }

        masked.AddRange(output.Masked.Where(m => m.Path is null || files.Contains(m.Path)));
        notes.AddRange(output.Notes.Select(n => $"{collector.Name}: {n}"));
        if (!abandoned)
        {
            context.Facts.Merge(output.Facts);
        }

        return new CollectorRecord(collector.Name, status, duration, error, files, abandoned);
    }

    private static string Describe(AggregateException? exception)
    {
        var inner = exception?.InnerExceptions is [var single] ? single : exception;
        return inner is null ? "unknown failure" : $"{inner.GetType().Name}: {inner.Message}";
    }

    /// <summary>
    /// Refused when the estimate (logs ÷ 5 + 5 MB) doesn't fit in the CSV's free space above <c>Capacity:ReservePercent</c>
    /// (decision 8): the snapshot must never be what pushes the CSV into the reserve the VMs' disks rely on.
    /// </summary>
    private static string? SpaceProblem(SupportContext context, string root, IReadOnlyList<ISupportCollector> collectors)
    {
        var logs = collectors.OfType<LogsCollector>().FirstOrDefault()?.Select(context).Sum(f => f.Length) ?? 0;
        var estimate = (logs / 5) + BaseEstimateBytes;
        switch (context.DiskSpace.Measure(root).Value)
        {
            case DiskSpace space:
                var available = space.FreeBytes - PoolCapacity.ReserveFor(space.TotalBytes, context.Cluster.Capacity.ReservePercent);
                return estimate <= available
                    ? null
                    : $"not enough space on the VHDX root's volume above its {context.Cluster.Capacity.ReservePercent}% reserve: the snapshot needs about {SupportText.Size(estimate)}, {SupportText.Size(Math.Max(0, available))} is available. Use --out <folder> to write it elsewhere, or --log-days <n> / --no-logs to make it smaller.";
            case DiskSpaceUnavailable unavailable:
                return $"the free space on the VHDX root's volume couldn't be measured ({unavailable.Reason}); use --out <folder> to write the snapshot elsewhere.";
            default:
                return "the free space on the VHDX root's volume couldn't be measured; use --out <folder>.";
        }
    }

    private static IEnumerable<string> SizeWarnings(string folder)
    {
        var listing = SupportStore.List(folder, SupportTargetKind.Share);
        var bytes = listing.TotalBytes;
        var count = listing.Snapshots.Count + listing.Leftovers.Count;
        if (count > WarnSnapshots || bytes > WarnBytes)
        {
            yield return $"{folder} holds {listing.Snapshots.Count} snapshot(s) and {listing.Leftovers.Count} leftover file(s), {SupportText.Size(bytes)}: remove old ones with 'HyperVolume.Agent.exe support clean --older-than <days> --confirm'.";
        }
    }

    /// <summary>
    /// Creates the staging folder <c>.&lt;name&gt;.partial</c> with the protected DACL at creation, taking the next
    /// <c>-N</c> when the name (or its staging form) exists, and checks what it got: a reparse point or an ACL other than
    /// SYSTEM + Administrators only (someone raced to create it first) is refused.
    /// </summary>
    private (string Name, string Staging, string? Problem)? CreateStaging(string folder, string host, DateTimeOffset now)
    {
        for (var sequence = 1; sequence <= SupportPaths.MaxSequence; sequence++)
        {
            var name = SupportPaths.NameFor(host, now, sequence);
            var staging = Path.Combine(folder, SupportPaths.PartialNameFor(name));
            if (Directory.Exists(Path.Combine(folder, name)) || Directory.Exists(staging) || File.Exists(staging))
            {
                continue;
            }

            try
            {
                environment.FolderCreator.Create(staging);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (name, staging, $"the snapshot folder {staging} couldn't be created: {ex.Message}");
            }

            return SupportTarget.Untrusted(staging, environment.Acl) is { } untrusted
                ? (name, staging, $"the new snapshot folder {staging} can't be trusted ({untrusted}); nothing was written to it")
                : (name, staging, null);
        }

        return null;
    }

    /// <summary>Renames the staging folder, retried with jitter for <see cref="SupportEnvironment.MoveRetry"/>. Null when done.</summary>
    private async Task<string?> MoveAsync(string staging, string final)
    {
        var until = environment.Time.GetTimestamp();
        var deadline = environment.MoveRetry;
        var attempt = 0;
        while (true)
        {
            try
            {
                Directory.Move(staging, final);
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (environment.Time.GetElapsedTime(until) >= deadline)
                {
                    return ex.Message;
                }

                attempt++;
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(50, 250) * Math.Min(attempt, 4)), environment.Time).ConfigureAwait(false);
            }
        }
    }

    /// <summary><c>view\volume-&lt;name&gt;.txt</c>: the volume's full view entry and the agent log lines naming it.</summary>
    private static string VolumeText(SupportContext context, VolumeKey key)
    {
        var text = new StringBuilder($"# {key} as {context.HostName} saw it\n\n");
        var row = context.Facts.Get<HostViewResult>()?.Volumes.Volumes.FirstOrDefault(v => v.Pool == key.Pool && v.Name == key.Name);
        text.Append(row is null ? "(not in this host's view)\n" : SupportJson.Serialize(new VolumesDocument(HostView.FormatVersion, context.HostName,
            context.StartedUtc, null, null, true, [row], [])) + "\n");
        text.Append("\n# Agent log lines naming it\n");
        var lines = context.Facts.Get<VolumeLogLinesFact>()?.Lines.GetValueOrDefault(key.ToString());
        text.Append(lines is null ? "(the logs weren't collected)\n" : lines.Count == 0 ? "(none)\n" : string.Concat(lines.Select(l => l + "\n")));
        return text.ToString();
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
