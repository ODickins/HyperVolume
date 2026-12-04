using System.Collections.Concurrent;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support;

/// <summary><c>support snapshot</c>'s options.</summary>
/// <param name="Out"><c>--out &lt;dir&gt;</c>: write the snapshot folder inside it (it must exist).</param>
/// <param name="LogDays"><c>--log-days n</c>: logs last written within n days; event logs from n days back (default 7).</param>
/// <param name="Timeout"><c>--timeout s</c>: the small collectors' timeout (default 30 s).</param>
/// <param name="AllVms"><c>--all-vms</c>: per-VM detail for every VM on the host, not only HyperVolume's (amendment 7).</param>
/// <param name="Volumes"><c>--volume [--pool]</c>: volumes put first in <c>summary.txt</c>, with their log lines.</param>
public sealed record SupportOptions(
    string? Out = null,
    int? LogDays = null,
    bool NoLogs = false,
    bool NoEventLog = false,
    TimeSpan? Timeout = null,
    bool AllVms = false,
    IReadOnlyList<VolumeKey>? Volumes = null)
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    public const int DefaultEventLogDays = 7;

    public TimeSpan CollectorTimeout => Timeout ?? DefaultTimeout;

    public IReadOnlyList<VolumeKey> TargetVolumes => Volumes ?? [];
}

/// <summary>
/// The VHDX root as the snapshot found it (amendment 6): <see cref="Path"/> from agent.json (null when none is
/// configured); <see cref="Available"/> when the folder and its marker could be read within the time allowed.
/// <see cref="TimedOut"/>: it didn't answer, so nothing touches it again (a hung CSV would hang every collector).
/// </summary>
public sealed record SupportRoot(string? Path, bool Available, string? Problem, StorageMarker? Marker = null, bool TimedOut = false)
{
    /// <summary>The root's path when it may be read.</summary>
    public string? Usable => Available ? Path : null;
}

/// <summary>The VMs whose detail the snapshot may include (amendment 7), and how many others there are.</summary>
/// <param name="Listing">The one fresh listing for the whole snapshot (null with <see cref="Problem"/> when it failed).</param>
public sealed record VmScope(
    IReadOnlyList<VirtualMachine>? Listing, IReadOnlyList<VirtualMachine> InScope, int Others, DateTimeOffset ListedAtUtc, string? Problem)
{
    public bool Includes(Guid vmId) => InScope.Any(v => v.Id == vmId);
}

/// <summary>What collectors found that later ones and <c>summary.txt</c> use (in memory only).</summary>
public sealed class SupportFacts
{
    private readonly ConcurrentDictionary<Type, object> _facts = new();

    public T? Get<T>()
        where T : class => _facts.TryGetValue(typeof(T), out var value) ? (T)value : null;

    internal void Merge(IReadOnlyDictionary<Type, object> facts)
    {
        foreach (var (type, value) in facts)
        {
            _facts[type] = value;
        }
    }
}

/// <summary>
/// Everything a collector reads from: the host's name and clock, the options, agent.json, the root's state, the
/// cluster settings, Hyper-V (read-only, cached), the Windows interfaces, the key scrubber and the facts found so far.
/// </summary>
public sealed class SupportContext
{
    private readonly Lazy<(ClusterSettings Settings, string Source, string? Note, ClusterSettingsLoadResult? Shared)> _cluster;
    private readonly object _gate = new();
    private Task<VmScope>? _scope;

    public SupportContext()
    {
        _cluster = new(LoadCluster, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>This host's short name (<c>Environment.MachineName</c>).</summary>
    public required string HostName { get; init; }

    public required TimeProvider Time { get; init; }

    public required SupportOptions Options { get; init; }

    public required string SettingsPath { get; init; }

    public required SettingsLoadResult Settings { get; init; }

    public required SupportRoot Root { get; init; }

    public required SupportSystem System { get; init; }

    /// <summary>Hyper-V, read-only (<see cref="ReadOnlyHyperVHost"/>): every changing call throws.</summary>
    public required IHyperVHost HyperV { get; init; }

    public required IPoolKeyAclVerifier Acl { get; init; }

    public required IDiskSpaceProbe DiskSpace { get; init; }

    public required KeyScrubber Scrubber { get; init; }

    /// <summary><c>%ProgramData%\HyperVolume</c> (agent.json's default folder; the MSI's data folder).</summary>
    public required string DataDirectory { get; init; }

    /// <summary>The volume file stat (tests fake I/O errors).</summary>
    public Func<string, VolumeFileStat> Stat { get; init; } = VolumeFiles.Stat;

    public SupportFacts Facts { get; } = new();

    /// <summary>When the snapshot started (every collector's "now" for its own file is its own read of <see cref="Time"/>).</summary>
    public DateTimeOffset StartedUtc { get; init; }

    public AgentSettings AgentSettings => Settings.Value is SettingsLoaded loaded ? loaded.Settings : AgentSettings.Defaults();

    /// <summary>The cluster settings in effect for the snapshot's rules: the shared file if valid, else last-known-good, else defaults.</summary>
    public ClusterSettings Cluster => _cluster.Value.Settings;

    /// <summary>Where <see cref="Cluster"/> came from (<c>cluster.json</c>, <c>cluster.lastgood.json</c>, <c>defaults</c>).</summary>
    public string ClusterSource => _cluster.Value.Source;

    /// <summary>Why <see cref="Cluster"/> isn't the shared file, if it isn't.</summary>
    public string? ClusterNote => _cluster.Value.Note;

    /// <summary>The shared cluster.json's load result (null when the root can't be read).</summary>
    public ClusterSettingsLoadResult? SharedCluster => _cluster.Value.Shared;

    public PoolCatalog Catalog => PoolCatalog.For(Cluster.Pools, Cluster.Reconciler);

    /// <summary>The one VM listing for the whole snapshot and the VMs in scope (amendment 7). Computed once.</summary>
    public Task<VmScope> VmScopeAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _scope ??= Task.Run(ListAsync, CancellationToken.None);
        }

        return _scope.WaitAsync(cancellationToken);
    }

    private async Task<VmScope> ListAsync()
    {
        // One deadline for the one listing (C5): a hung listing is cached as "didn't answer", so the collectors that need
        // it don't each wait out their whole budget.
        var listing = HyperV.GetVirtualMachinesAsync(CancellationToken.None);
        VirtualMachineQueryResult result;
        try
        {
            result = await listing.WaitAsync(Options.CollectorTimeout, Time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = listing.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            result = new HyperVError($"the VM listing didn't answer within {Options.CollectorTimeout.TotalSeconds:0} s");
        }

        var at = Time.GetUtcNow();
        if (result.Value is not VirtualMachineList list)
        {
            return new VmScope(null, [], 0, at, result.Value is HyperVError e ? e.Message : "the VMs couldn't be listed");
        }

        var allowed = new VmNamePatterns(Cluster.Reconciler.EffectiveAllowedVmNamePatterns);
        var catalog = Catalog;
        var root = Root.Usable;
        var inScope = list.Machines
            .Where(vm => Options.AllVms
                || allowed.IsAllowed(vm.Name)
                || catalog.Assign(vm.Name, vm.Notes).Value is PoolAssigned
                || (root is not null && vm.Disks.Any(d => IsUnderRoot(root, d.Path))))
            .ToList();
        return new VmScope(list.Machines, inScope, list.Machines.Count - inScope.Count, at, null);
    }

    /// <summary>True when <paramref name="path"/> is inside <paramref name="root"/> (after normalising both).</summary>
    public static bool IsUnderRoot(string root, string path)
    {
        var normalisedRoot = VolumeFiles.NormalisePath(root);
        var normalisedPath = VolumeFiles.NormalisePath(path);
        return normalisedRoot is not null && normalisedPath is not null
            && normalisedPath.StartsWith(normalisedRoot + global::System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private (ClusterSettings, string, string?, ClusterSettingsLoadResult?) LoadCluster()
    {
        ClusterSettingsLoadResult? shared = null;
        string? note = null;
        if (Root.Usable is { } root)
        {
            // Read sharing read, write and delete, never through a reparse point or into _keys, validated from memory (C6, S3).
            var path = ClusterConfigManager.SharedPath(root);
            var configFolder = VolumeFiles.ConfigFolderPath(root);
            var read = SupportFiles.FolderProblem(configFolder) is { } folderProblem
                ? new SharedRead(null, $"{VolumeFiles.ConfigFolder}: {folderProblem}")
                : SupportFiles.ReadShared(path, configFolder, [VolumeFiles.KeysFolderPath(root)]);
            shared = read.Content is { } content
                ? ClusterSettingsLoader.FromJson(path, content)
                : read.Missing ? null : new ClusterSettingsInvalid(path, null, [$"'{path}' couldn't be read: {read.Problem}"]);
            note = "the shared cluster.json doesn't exist";
            switch (shared?.Value)
            {
                case ClusterSettingsLoaded loaded:
                    return (loaded.Settings, ClusterConfigManager.FileName, null, shared);
                case ClusterSettingsInvalid invalid:
                    note = $"the shared cluster.json can't be used ({string.Join(" ", invalid.Errors)})";
                    break;
            }
        }
        else
        {
            note = "the VHDX root isn't available";
        }

        var lastGood = ClusterConfigFiles.BesideSettings(SettingsPath).LastGoodPath;
        if (SupportFiles.ReadShared(lastGood).Content is { } lastGoodContent && ClusterSettingsLoader.FromJson(lastGood, lastGoodContent).Value is ClusterSettingsLoaded good)
        {
            return (good.Settings, ClusterConfigFiles.LastGoodFileName, $"{note}; the rules below use cluster.lastgood.json", shared);
        }

        return (ClusterSettings.Defaults(), "defaults", $"{note}; the rules below use the defaults", shared);
    }
}

/// <summary>
/// Hyper-V for the snapshot: read calls only (every changing call throws, so the snapshot can't modify a VM or a disk
/// even by mistake), and each file's disk info asked once for the whole run (amendment 3), whichever collector asks.
/// </summary>
public sealed class ReadOnlyHyperVHost(IHyperVHost inner) : IHyperVHost
{
    private readonly ConcurrentDictionary<string, Task<VirtualDiskInfoResult>> _info = new(StringComparer.OrdinalIgnoreCase);

    public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken) => inner.GetVirtualMachinesAsync(cancellationToken);

    public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) =>
        _info.GetOrAdd(VolumeFiles.NormalisePath(path) ?? path, p => inner.GetVirtualDiskInfoAsync(p, CancellationToken.None)).WaitAsync(cancellationToken);

    public async Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) =>
        (await GetVirtualDiskInfoAsync(path, cancellationToken).ConfigureAwait(false)).Value switch
        {
            VirtualDiskInfo info => new VirtualDiskSize(info.VirtualSizeBytes),
            HyperVError error => error,
            _ => new HyperVError("no result"),
        };

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => throw ReadOnly();

    public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => throw ReadOnly();

    private static InvalidOperationException ReadOnly() => new("support snapshot is read-only: it never changes a VM or a disk.");
}
