using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// A cross-host file race whose outcome rests on a Windows file-system guarantee that .NET on Linux only emulates, so on
/// Linux the race itself is not what the product runs on: there <c>FileShare.None</c> is an advisory <c>flock</c> taken
/// after <c>open</c> (a racer can open a just-created file before its creator locks it) and
/// <c>File.Move(overwrite: false)</c> is a check then a <c>rename</c> (two racers can both "win"). Skipped elsewhere,
/// with the reason, rather than weakened to pass on the emulation.
/// </summary>
public sealed class WindowsFileRaceFactAttribute : FactAttribute
{
    public WindowsFileRaceFactAttribute(string needs)
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = $"Windows-only: needs {needs}; .NET on Linux only emulates it.";
        }
    }
}

/// <summary>
/// Needs Windows and an elevated process (as <c>build.ps1</c> and CI's <c>windows</c> job run): a <c>Global\</c> named
/// object with an Administrators-only DACL. Skipped elsewhere, with the reason.
/// </summary>
public sealed class WindowsElevatedFactAttribute : FactAttribute
{
    public WindowsElevatedFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Windows-only.";
        }
        else if (!new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                     .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
        {
            Skip = "Needs an elevated (administrator) process, as build.ps1 and CI run.";
        }
    }

    /// <summary>Also skip when the process runs as LocalSystem (objects it creates are owned by SYSTEM).</summary>
    public bool SkipAsLocalSystem
    {
        get;
        set
        {
            field = value;
            if (value && Skip is null && OperatingSystem.IsWindows()
                && System.Security.Principal.WindowsIdentity.GetCurrent().User is { } user
                && user.IsWellKnown(System.Security.Principal.WellKnownSidType.LocalSystemSid))
            {
                Skip = "Running as LocalSystem: a mutex this process creates is owned by SYSTEM, which is trusted.";
            }
        }
    }
}

/// <summary>
/// Clock under test control: wall clock (<see cref="GetUtcNow"/>) and monotonic clock (<see cref="GetTimestamp"/>, in
/// ticks). <see cref="Advance"/> moves both; <see cref="StepWallClock"/> moves only the wall clock, like a time-sync
/// correction. Timers and delays run on real time, unless <see cref="ControlsTimers"/>: then they fire only from
/// <see cref="Advance"/>, on the calling thread, when the monotonic clock reaches them.
/// </summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = start;
    private long _timestamp = TimeSpan.TicksPerDay;

    /// <summary>Timers (CancellationTokenSource deadlines, Task.Delay, WaitAsync timeouts) follow <see cref="Advance"/>.</summary>
    public bool ControlsTimers { get; init; }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (!ControlsTimers)
        {
            return base.CreateTimer(callback, state, dueTime, period);
        }

        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private void FireDueTimers()
    {
        while (true)
        {
            ManualTimer? due;
            lock (_timers)
            {
                due = _timers.Where(t => t.DueAt <= _timestamp).OrderBy(t => t.DueAt).FirstOrDefault();
                if (due is null)
                {
                    return;
                }

                due.DueAt = due.Period > TimeSpan.Zero ? due.DueAt + due.Period.Ticks : long.MaxValue;
            }

            due.Fire();
        }
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        /// <summary>Monotonic ticks when it fires next; <see cref="long.MaxValue"/> when stopped. Guarded by the owner's list.</summary>
        public long DueAt { get; set; } = long.MaxValue;

        public TimeSpan Period { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._timers)
            {
                if (!owner._timers.Contains(this))
                {
                    owner._timers.Add(this);
                }

                DueAt = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : owner._timestamp + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._timers)
            {
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Timers waiting to fire (with <see cref="ControlsTimers"/>): a test can tell a delay has started before advancing.</summary>
    public int PendingTimers
    {
        get
        {
            lock (_timers)
            {
                return _timers.Count(t => t.DueAt != long.MaxValue);
            }
        }
    }

    public static ManualTimeProvider AtDefaultStart() => new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    public override DateTimeOffset GetUtcNow() => _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _timestamp;

    public void Advance(TimeSpan by)
    {
        lock (_timers)
        {
            _now += by;
            _timestamp += by.Ticks;
        }

        if (ControlsTimers)
        {
            FireDueTimers();
        }
    }

    /// <summary>Steps the wall clock only (backwards with a negative value); the monotonic clock doesn't move.</summary>
    public void StepWallClock(TimeSpan by) => _now += by;
}

/// <summary>VHDX root state with a settable availability.</summary>
public sealed class FakeRootState(string? path, bool available = true) : IVhdRootState
{
    public bool Available { get; set; } = available;

    public string? Path => path;

    public StorageMarker? Marker { get; set; }

    public VhdRootCheck Current => Available && path is not null ? new VhdRootReady(path, Marker) : new VhdRootUnavailable(path, "offline (test)");

    public bool IsAvailable => Current.Value is VhdRootReady;

    public DateTimeOffset? LastChecked => DateTimeOffset.UnixEpoch;

    public Task WhenFirstChecked => Task.CompletedTask;

    public VhdRootCheck RequireAvailable() => Current;
}

/// <summary>In-memory Hyper-V: a mutable list of VMs; RemoveDisk drops the disk from the VM.</summary>
public sealed class FakeHyperVHost : IHyperVHost
{
    public const long DefaultVirtualSize = 10L * 1024 * 1024 * 1024;

    private readonly List<VirtualMachine> _vms = [];

    public List<(Guid VmId, AttachedVirtualDisk Disk)> Removed { get; } = [];

    /// <summary>Removals of checkpoint disks that the fake refused (should never happen).</summary>
    public List<(Guid VmId, AttachedVirtualDisk Disk)> RemoveRefusals { get; } = [];

    public string? QueryError { get; set; }

    public string? RemoveError { get; set; }

    /// <summary>Runs when a removal fails with <see cref="RemoveError"/> (e.g. the VM starts meanwhile, as in a failover).</summary>
    public Action<Guid>? OnRemoveError { get; set; }

    /// <summary>Paths whose next N size reads fail with a Hyper-V error, then succeed.</summary>
    public Dictionary<string, int> TransientSizeErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paths whose size reads time out.</summary>
    public HashSet<string> SizeTimeouts { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Virtual sizes by path (case-insensitive); unknown paths get <see cref="DefaultVirtualSize"/>.</summary>
    public Dictionary<string, long> VirtualSizes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> SizeErrors { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int SizeQueries { get; private set; }

    public VirtualMachine AddVm(string name, VmState state, params AttachedVirtualDisk[] disks) => AddVm(name, state, notes: null, disks);

    public VirtualMachine AddVm(string name, VmState state, string? notes, params AttachedVirtualDisk[] disks)
    {
        var vm = new VirtualMachine(Guid.NewGuid(), name, state, state == VmState.Off ? (ushort)3 : (ushort)2, disks, notes);
        _vms.Add(vm);
        return vm;
    }

    public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken)
    {
        SizeQueries++;
        if (TransientSizeErrors.TryGetValue(path, out var left) && left > 0)
        {
            TransientSizeErrors[path] = left - 1;
            return Task.FromResult<VirtualDiskSizeResult>(new HyperVError("returned 32768 (test)", "returned 32768"));
        }

        if (SizeTimeouts.Contains(path))
        {
            return Task.FromResult<VirtualDiskSizeResult>(HyperVError.Timeout("size read timed out (test)"));
        }

        return Task.FromResult<VirtualDiskSizeResult>(SizeErrors.Contains(path)
            ? new HyperVError("size unavailable (test)")
            : new VirtualDiskSize(VirtualSizes.GetValueOrDefault(path, DefaultVirtualSize)));
    }

    /// <summary>Differencing disks: child path → parent path (case-insensitive). Anything else is a dynamic disk.</summary>
    public Dictionary<string, string> Parents { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int InfoQueries { get; private set; }

    /// <summary>Checkpoints per VM; VMs not listed have none, with checkpoints Disabled.</summary>
    public Dictionary<Guid, VmCheckpoints> Checkpoints { get; } = [];

    public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken)
    {
        InfoQueries++;
        if (SizeErrors.Contains(path))
        {
            return Task.FromResult<VirtualDiskInfoResult>(new HyperVError("disk info unavailable (test)"));
        }

        var size = VirtualSizes.GetValueOrDefault(path, DefaultVirtualSize);
        var diskId = DiskIds.TryGetValue(path, out var set) ? set : DiskIdFor(path);
        return Task.FromResult<VirtualDiskInfoResult>(Parents.TryGetValue(path, out var parent)
            ? new VirtualDiskInfo(path, VirtualDiskType.Differencing, parent, size, diskId)
            : new VirtualDiskInfo(path, VirtualDiskType.Dynamic, null, size, diskId));
    }

    /// <summary>Virtual disk IDs to report instead of <see cref="DiskIdFor"/> (null = Hyper-V reports none).</summary>
    public Dictionary<string, string?> DiskIds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fake's default virtual disk ID for a file: a GUID derived from its path, Hyper-V style (uppercase, braces).</summary>
    public static string DiskIdFor(string path) =>
        new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(path.ToUpperInvariant()))).ToString("B").ToUpperInvariant();

    /// <summary>Replaces a VM's disks (e.g. a checkpoint taken or merged), keeping everything else.</summary>
    public void SetDisks(Guid vmId, params AttachedVirtualDisk[] disks)
    {
        var index = _vms.FindIndex(v => v.Id == vmId);
        _vms[index] = _vms[index] with { Disks = disks };
    }

    public void SetState(Guid vmId, VmState state)
    {
        var index = _vms.FindIndex(v => v.Id == vmId);
        _vms[index] = _vms[index] with { State = state, EnabledState = state == VmState.Off ? (ushort)3 : (ushort)2 };
    }

    public void SetStopAction(Guid vmId, VmAutomaticStopAction stopAction)
    {
        var index = _vms.FindIndex(v => v.Id == vmId);
        _vms[index] = _vms[index] with { StopAction = stopAction };
    }

    /// <summary>Takes a VM off this host (deleted, or migrated away).</summary>
    public void RemoveVm(Guid vmId) => _vms.RemoveAll(v => v.Id == vmId);

    /// <summary>Puts a VM <see cref="RemoveVm"/> took away back (same ID), as when it migrates back to this host.</summary>
    public void RestoreVm(VirtualMachine vm) => _vms.Add(vm);

    public static AttachedVirtualDisk Disk(string path, int controller = 0, int location = 1) =>
        new(path, controller, location, new DiskWmiReference($"disk-{location}", $"drive-{location}"), ControllerVmbusIdFor(controller));

    /// <summary>The VMBus ID the fake gives SCSI controller <paramref name="controller"/> (same on every VM).</summary>
    public static Guid ControllerVmbusIdFor(int controller) => new($"39163581-238b-4ddc-bff0-{controller:x12}");

    /// <summary>Controllers whose VMBus ID Hyper-V doesn't report: disks attached there get a null ID.</summary>
    public HashSet<int> UnresolvableControllers { get; } = [];

    /// <summary>Changes what AttachDiskAsync returns (not what the VM listing shows), to prove callers read back.</summary>
    public Func<AttachedVirtualDisk, AttachedVirtualDisk>? MisreportAttach { get; set; }

    public VirtualMachine Get(Guid vmId) => _vms.Single(v => v.Id == vmId);

    /// <summary>One-shot: runs after the next VM listing is taken (so that listing is stale), then clears itself.</summary>
    public Func<Task>? AfterNextVmQuery { get; set; }

    public int VmQueries { get; private set; }

    public async Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
    {
        VmQueries++;
        VirtualMachineQueryResult result = QueryError is { } error
            ? new HyperVError(error)
            : new VirtualMachineList([.. _vms.Select(vm => vm with { Scsi = SlotUsageOf(vm), Checkpoints = Checkpoints.GetValueOrDefault(vm.Id, VmCheckpoints.None) })]);
        if (AfterNextVmQuery is { } hook)
        {
            AfterNextVmQuery = null;
            await hook();
        }

        return result;
    }

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken)
    {
        if (RemoveError is { } error)
        {
            OnRemoveError?.Invoke(vmId);
            return Task.FromResult<DiskRemovalResult>(new HyperVError(error));
        }

        // Same guard as CimHyperVHost: removing a checkpoint disk loses its data. Recorded so tests can prove nobody asked.
        if (CheckpointFiles.IsCheckpointDiskPath(disk.Path))
        {
            RemoveRefusals.Add((vmId, disk));
            return Task.FromResult<DiskRemovalResult>(new HyperVError($"Refusing to remove checkpoint disk {disk.Path} (test)"));
        }

        var index = _vms.FindIndex(v => v.Id == vmId);
        _vms[index] = _vms[index] with { Disks = [.. _vms[index].Disks.Where(d => d != disk)] };
        Removed.Add((vmId, disk));
        return Task.FromResult<DiskRemovalResult>(new DiskRemoved());
    }

    public List<(string Path, long Size)> Created { get; } = [];

    public List<(Guid VmId, AttachedVirtualDisk Disk)> Attached { get; } = [];

    public List<(string Path, long Size)> Resized { get; } = [];

    public string? CreateError { get; set; }

    public string? AttachError { get; set; }

    public string? ResizeError { get; set; }

    /// <summary>SCSI controllers per VM and locations per controller (the real limit is 64).</summary>
    public int ControllersPerVm { get; set; } = 1;

    public int LocationsPerController { get; set; } = 64;

    /// <summary>Slots taken by something that isn't a managed disk (OS disk, DVD drive), per VM.</summary>
    public Dictionary<Guid, List<(int Controller, int Location)>> OtherDevices { get; } = [];

    /// <summary>One-shot: runs while the next create is in progress (before the file exists), then clears itself.</summary>
    public Func<Task>? DuringNextCreate { get; set; }

    /// <summary>Writes an empty file (so File.Exists works) and records its virtual size.</summary>
    public async Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        if (CreateError is { } error)
        {
            return new HyperVError(error);
        }

        if (DuringNextCreate is { } hook)
        {
            DuringNextCreate = null;
            await hook();
        }

        File.WriteAllText(path, "");
        VirtualSizes[path] = sizeBytes;
        Created.Add((path, sizeBytes));
        return new VirtualDiskCreated(path, sizeBytes);
    }

    /// <summary>Delay between scanning for a free slot and taking it (like the real WMI round trips), to expose races.</summary>
    public TimeSpan AttachDelay { get; set; }

    private HashSet<(int Controller, int Location)> Occupied(VirtualMachine vm) =>
        vm.Disks.Select(d => (d.ControllerNumber, d.ControllerLocation))
            .Concat(OtherDevices.GetValueOrDefault(vm.Id) ?? [])
            .Where(o => o.Item1 < ControllersPerVm && o.Item2 < LocationsPerController)
            .ToHashSet();

    /// <summary>Slot usage as the real host reports it: devices on existing controllers.</summary>
    public ScsiSlotUsage SlotUsageOf(VirtualMachine vm) => new(ControllersPerVm, Occupied(vm).Count);

    public async Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken)
    {
        if (AttachError is { } error)
        {
            return new HyperVError(error);
        }

        var occupied = Occupied(Get(vmId));
        for (var controller = 0; controller < ControllersPerVm; controller++)
        {
            for (var location = 0; location < LocationsPerController; location++)
            {
                if (!occupied.Contains((controller, location)))
                {
                    if (AttachDelay > TimeSpan.Zero)
                    {
                        await Task.Delay(AttachDelay, cancellationToken);
                    }

                    var disk = Disk(path, controller, location);
                    if (UnresolvableControllers.Contains(controller))
                    {
                        disk = disk with { ControllerVmbusId = null };
                    }

                    var index = _vms.FindIndex(v => v.Id == vmId);
                    _vms[index] = _vms[index] with { Disks = [.. _vms[index].Disks, disk] };
                    Attached.Add((vmId, disk));
                    return MisreportAttach is { } misreport ? misreport(disk) : disk;
                }
            }
        }

        return new NoFreeScsiSlot(ControllersPerVm, occupied.Count);
    }

    public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken)
    {
        if (ResizeError is { } error)
        {
            return Task.FromResult<DiskResizeResult>(new HyperVError(error));
        }

        VirtualSizes[path] = sizeBytes;
        Resized.Add((path, sizeBytes));
        if (File.Exists(path))
        {
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(1)); // Hyper-V rewrites the header
        }

        return Task.FromResult<DiskResizeResult>(new VirtualDiskResized(path, sizeBytes));
    }
}

/// <summary>A volume of settable size and free space (default 1 TiB with 500 GiB free).</summary>
public sealed class FakeDiskSpace : IDiskSpaceProbe
{
    public const long GiB = 1024L * 1024 * 1024;

    public long TotalBytes { get; set; } = 1024 * GiB;

    public long FreeBytes { get; set; } = 500 * GiB;

    public string? Error { get; set; }

    public DiskSpaceResult Measure(string path) =>
        Error is { } error ? new DiskSpaceUnavailable(error) : new DiskSpace(TotalBytes, FreeBytes);
}

/// <summary>Creates pool folders without the restricted ACL (which would lock the test runner out of its own temp folder).</summary>
public sealed class PlainPoolFolderCreator : IPoolFolderCreator
{
    public List<string> Created { get; } = [];

    public void Create(string path)
    {
        Directory.CreateDirectory(path);
        Created.Add(path);
    }
}

public static class TestPools
{
    public static PoolCatalog Catalog(PoolsOptions? pools = null, ReconcilerOptions? reconciler = null) =>
        new(Opt.Of(pools ?? new PoolsOptions()), Opt.Of(reconciler ?? new ReconcilerOptions()));
}

public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception = null);

/// <summary>A <see cref="ListLogger{T}"/> that can also pass everything on to a real logger.</summary>
public interface IForwardingListLogger
{
    /// <summary>From now on, every entry also goes to <paramref name="factory"/>'s logger for the same category.</summary>
    void ForwardTo(ILoggerFactory factory);
}

/// <summary>Captures log output for assertions (and, after <see cref="ForwardTo"/>, also writes it to a real logger).</summary>
public sealed class ListLogger<T> : ILogger<T>, IForwardingListLogger
{
    private readonly List<LogEntry> _entries = [];
    private ILogger? _forward;

    public void ForwardTo(ILoggerFactory factory) => _forward = factory.CreateLogger<T>();

    public IReadOnlyList<LogEntry> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => _forward?.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
        {
            _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        _forward?.Log(logLevel, eventId, state, exception, formatter);
    }
}

/// <summary>A unique temp folder, deleted on dispose.</summary>
public sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hypervolume-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary><see cref="IOptionsMonitor{T}"/> with a settable value; <see cref="Set"/> raises the change callbacks.</summary>
public sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    private readonly List<Action<T, string?>> _listeners = [];

    public T CurrentValue { get; private set; } = value;

    public T Get(string? name) => CurrentValue;

    public IDisposable OnChange(Action<T, string?> listener)
    {
        lock (_listeners)
        {
            _listeners.Add(listener);
        }

        return new Unsubscribe(() =>
        {
            lock (_listeners)
            {
                _listeners.Remove(listener);
            }
        });
    }

    public void Set(T value)
    {
        CurrentValue = value;
        Action<T, string?>[] listeners;
        lock (_listeners)
        {
            listeners = [.. _listeners];
        }

        foreach (var listener in listeners)
        {
            listener(value, Options.DefaultName);
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}

public static class Opt
{
    public static TestOptionsMonitor<T> Of<T>(T value) => new(value);
}

/// <summary>Cluster config state under test control; configured (shared, hash "test") unless told otherwise.</summary>
public sealed class FakeClusterConfig : IClusterConfigState
{
    public static readonly ClusterConfigStatus Shared =
        new(ClusterConfigSource.Shared, "test", ClusterSettings.CurrentSchemaVersion, new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    public ClusterConfigStatus Current { get; set; } = Shared;

    public Task WhenFirstLoaded => Task.CompletedTask;

    public event Action<ClusterConfigStatus>? Applied;

    public void Raise() => Applied?.Invoke(Current);
}

public sealed class FakeHostSync : IHostSyncState
{
    public HostSyncFindings Current { get; set; } = HostSyncFindings.None;
}

public static class TestCluster
{
    public static FakeClusterConfig Configured => new();
}

/// <summary>ACL check under test control (the real one needs Windows ACLs).</summary>
public sealed class FakeAclVerifier : IPoolKeyAclVerifier
{
    public PoolKeyAclResult Result { get; set; } = new PoolKeyAclRestricted();

    public List<string> Checked { get; } = [];

    /// <summary>The <c>_keys</c> folder's verdict.</summary>
    public PoolKeyAclResult FolderResult { get; set; } = new PoolKeyAclRestricted();

    /// <summary>Folders given to <see cref="VerifyKeysFolder"/>.</summary>
    public List<string> FoldersChecked { get; } = [];

    /// <summary>Key files checked through an open handle (a subset of <see cref="Checked"/>).</summary>
    public List<string> CheckedByHandle { get; } = [];

    /// <summary>
    /// When set, a key file's verdict depends on the file actually inspected: its content (read through the handle, or
    /// by path) decides, instead of <see cref="Result"/>. Models "the attacker's file has the attacker's ACL".
    /// </summary>
    public Func<string, PoolKeyAclResult>? ByContent { get; set; }

    /// <summary>Runs inside every <c>_keys</c> folder check (e.g. to swap files between the read and the file check).</summary>
    public Action<string>? DuringFolderCheck { get; set; }

    public PoolKeyAclResult Verify(string path)
    {
        lock (Checked)
        {
            Checked.Add(path);
        }

        return ByContent is { } byContent ? byContent(File.ReadAllText(path)) : Result;
    }

    public PoolKeyAclResult Verify(FileStream file)
    {
        lock (Checked)
        {
            Checked.Add(file.Name);
            CheckedByHandle.Add(file.Name);
        }

        if (ByContent is not { } byContent)
        {
            return Result;
        }

        file.Position = 0;
        using var reader = new StreamReader(file, leaveOpen: true);
        return byContent(reader.ReadToEnd());
    }

    public PoolKeyAclResult VerifyKeysFolder(string path)
    {
        lock (FoldersChecked)
        {
            FoldersChecked.Add(path);
        }

        DuringFolderCheck?.Invoke(path);
        return FolderResult;
    }
}

public static class TestKeys
{
    public static PoolKeyStore Store(TimeProvider? timeProvider = null, ILogger<PoolKeyStore>? logger = null, IPoolKeyAclVerifier? acl = null) =>
        new(acl ?? new FakeAclVerifier(), new PlainPoolFolderCreator(), timeProvider ?? TimeProvider.System, logger ?? new ListLogger<PoolKeyStore>());

    /// <summary>The key in the pool's key file <c>_keys\&lt;pool folder&gt;.json</c> (which must exist and be valid).</summary>
    public static string KeyIn(string poolPath) =>
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(poolPath).Value).Key.AuthKey;

    /// <summary>Creates the pool's key file (and <c>_keys</c>) as <c>auth init</c> would.</summary>
    public static void Write(string poolPath)
    {
        Directory.CreateDirectory(PoolKeyFiles.KeysFolderFor(poolPath));
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, DateTimeOffset.UtcNow).Value);
    }
}

public static class TestCallers
{
    /// <summary>Stands in for a VM whose pool the inventory doesn't know (unknown or refused).</summary>
    public const string NoPool = "(no pool)";

    /// <summary>
    /// The context <see cref="RequestDispatcher"/> builds once a request is authorised: the VM's pool from the current
    /// inventory. Handlers fail closed on a context that was never authorised, so tests that call them directly use this.
    /// </summary>
    public static CallerContext Authorised(IVolumeInventory inventory, Guid vmId) =>
        new(vmId, inventory.Current?.Vms.GetValueOrDefault(vmId)?.Assignment.Value is PoolAssigned assigned ? assigned.Pool.Name : NoPool);
}
