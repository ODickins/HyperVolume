using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HyperVolume.Agent.Tests;

/// <summary>Clock under test control. Timers and delays still run on real time.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public static ManualTimeProvider AtDefaultStart() => new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>VHDX root state with a settable availability.</summary>
public sealed class FakeRootState(string? path, bool available = true) : IVhdRootState
{
    public bool Available { get; set; } = available;

    public string? Path => path;

    public VhdRootCheck Current => Available && path is not null ? new VhdRootReady(path) : new VhdRootUnavailable(path, "offline (test)");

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

    public string? QueryError { get; set; }

    public string? RemoveError { get; set; }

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
        return Task.FromResult<VirtualDiskSizeResult>(SizeErrors.Contains(path)
            ? new HyperVError("size unavailable (test)")
            : new VirtualDiskSize(VirtualSizes.GetValueOrDefault(path, DefaultVirtualSize)));
    }

    public static AttachedVirtualDisk Disk(string path, int controller = 0, int location = 1) =>
        new(path, controller, location, new DiskWmiReference($"disk-{location}", $"drive-{location}"));

    public VirtualMachine Get(Guid vmId) => _vms.Single(v => v.Id == vmId);

    public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<VirtualMachineQueryResult>(QueryError is { } error ? new HyperVError(error) : new VirtualMachineList([.. _vms]));

    public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken)
    {
        if (RemoveError is { } error)
        {
            return Task.FromResult<DiskRemovalResult>(new HyperVError(error));
        }

        var index = _vms.FindIndex(v => v.Id == vmId);
        _vms[index] = _vms[index] with { Disks = [.. _vms[index].Disks.Where(d => d != disk)] };
        Removed.Add((vmId, disk));
        return Task.FromResult<DiskRemovalResult>(new DiskRemoved());
    }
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
        new(Options.Create(pools ?? new PoolsOptions()), reconciler ?? new ReconcilerOptions());
}

public sealed record LogEntry(LogLevel Level, string Message);

/// <summary>Captures log output for assertions.</summary>
public sealed class ListLogger<T> : ILogger<T>
{
    private readonly List<LogEntry> _entries = [];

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
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
        {
            _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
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
