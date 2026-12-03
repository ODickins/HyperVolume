extern alias driver;

using System.Collections.Concurrent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Devices;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// The guest's view of the fake agent's attachments, behind <see cref="IBlockDeviceLocator"/>: a volume attached to
/// <see cref="VmId"/> in the <see cref="FakeAgentModel"/> is a block device at the VM's controller VMBus ID + location,
/// <c>/dev/sdX</c> with a stable major:minor per volume, unless the test hides it. <c>device/delete</c> hides it until
/// a targeted rescan of its LUN (as the kernel does); detaching it in the model removes it.
/// </summary>
public sealed class FakeGuest : IBlockDeviceLocator
{
    private readonly FakeAgentModel _model;
    private readonly FakeMounter _mounter;
    private readonly ConcurrentDictionary<string, int> _index = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(Guid, int), bool> _deleted = new();

    public FakeGuest(FakeAgentModel model, Guid vmId, FakeMounter mounter)
    {
        _model = model;
        VmId = vmId;
        _mounter = mounter;
    }

    public Guid VmId { get; }

    public ConcurrentQueue<string> Calls { get; } = new();

    /// <summary>Locate calls (per volume) that still report the LUN absent: a hot-add the guest hasn't seen yet.</summary>
    public ConcurrentDictionary<string, int> HiddenFor { get; } = new(StringComparer.Ordinal);

    /// <summary>Volumes the guest never sees (until removed from here).</summary>
    public ConcurrentDictionary<string, bool> NeverAppears { get; } = new(StringComparer.Ordinal);

    /// <summary>Guest-visible size per volume when it differs from the model's (an expand not seen yet, or the wrong disk).</summary>
    public ConcurrentDictionary<string, long> SizeOverride { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether <see cref="RescanDevice"/> makes the guest see the model's size.</summary>
    public bool RescanDeviceFixesSize { get; set; } = true;

    public string? FailDelete { get; set; }

    public string? FailRescan { get; set; }

    public LocateResult Locate(Guid vmbusId, int lun)
    {
        Calls.Enqueue($"locate {lun}");
        if (VolumeAt(vmbusId, lun) is not { } volume || _deleted.ContainsKey((vmbusId, lun)) || NeverAppears.ContainsKey(volume.Name))
        {
            return new DeviceNotLocated(LocateFailureKind.LunAbsent, $"no SCSI device for LUN {lun} (test)", 0);
        }

        if (HiddenFor.TryGetValue(volume.Name, out var hidden) && hidden > 0)
        {
            HiddenFor[volume.Name] = hidden - 1;
            return new DeviceNotLocated(LocateFailureKind.LunAbsent, $"LUN {lun} not visible yet (test)", 0);
        }

        var device = DeviceFor(volume, lun);
        _mounter.Devices[device.DevicePath] = device.Number;
        return device;
    }

    public RescanResult Rescan(Guid vmbusId, int lun)
    {
        Calls.Enqueue($"rescan {lun}");
        if (FailRescan is { } reason)
        {
            return new RescanFailed(reason);
        }

        _deleted.TryRemove((vmbusId, lun), out _);
        return new Rescanned(0);
    }

    public DeviceDeleteResult Delete(BlockDevice device)
    {
        Calls.Enqueue($"delete {device.Name}");
        if (FailDelete is { } reason)
        {
            return new DeviceDeleteFailed(reason);
        }

        var vmbus = ControllerOf(device);
        if (vmbus is null || Locate(vmbus.Value, device.Lun).Value is not BlockDevice current || current.Number != device.Number)
        {
            return new DeviceDeleteRefused("the SCSI address no longer holds that device (test)");
        }

        _deleted[(vmbus.Value, device.Lun)] = true;
        return new DeviceDeleted();
    }

    public DeviceSizeResult ReadSize(BlockDevice device) =>
        VolumeOf(device) is { } volume ? new DeviceSize(SizeOf(volume)) : new DeviceUnreadable("no such device (test)");

    public RescanResult RescanDevice(BlockDevice device)
    {
        Calls.Enqueue($"rescan-device {device.Name}");
        if (RescanDeviceFixesSize && VolumeOf(device) is { } volume)
        {
            SizeOverride.TryRemove(volume.Name, out _);
        }

        return new Rescanned(device.ScsiHost);
    }

    public long SizeOf(FakeVolume volume) => SizeOverride.TryGetValue(volume.Name, out var size) ? size : volume.SizeBytes;

    /// <summary>The volume a device path belongs to (by its stable name), attached or not.</summary>
    public FakeVolume? VolumeOf(string devicePath)
    {
        lock (_model.Gate)
        {
            return _model.Volumes.Values.FirstOrDefault(v => DevicePathOf(v.Name) == devicePath);
        }
    }

    public FakeVolume? VolumeOf(BlockDevice device) => VolumeOf(device.DevicePath);

    public string DevicePathOf(string volumeName) => "/dev/sd" + (char)('b' + _index.GetOrAdd(volumeName, _ => _index.Count));

    public DeviceNumber NumberOf(string volumeName) => new(8, (uint)(16 * (_index.GetOrAdd(volumeName, _ => _index.Count) + 1)));

    private BlockDevice DeviceFor(FakeVolume volume, int lun)
    {
        var path = DevicePathOf(volume.Name);
        return new BlockDevice(path[5..], path, NumberOf(volume.Name), volume.ControllerNumber, lun);
    }

    private FakeVolume? VolumeAt(Guid vmbusId, int lun)
    {
        lock (_model.Gate)
        {
            var vm = _model.Vms[VmId];
            return _model.Volumes.Values.FirstOrDefault(v =>
                v.AttachedTo == VmId && v.ControllerLocation == lun && vm.ControllerVmbusId(v.ControllerNumber) == vmbusId);
        }
    }

    private Guid? ControllerOf(BlockDevice device)
    {
        lock (_model.Gate)
        {
            return _model.Vms[VmId].ControllerVmbusId(device.ScsiHost);
        }
    }
}

public enum DiskContent
{
    Blank,
    Xfs,
    Ext4,

    /// <summary>Data in the first MiB, no signature (an interrupted mkfs).</summary>
    UnknownData,
}

/// <summary>
/// <see cref="IDeviceInspector"/> over a per-device content model: builds the <see cref="FormatInputs"/> the real
/// inspector would (the real <see cref="FormatRules"/> decides), tracks the exclusive hold, and is busy while the device
/// is held, mounted in the fake host table, or forced busy.
/// </summary>
public sealed class FakeInspector(FakeGuest guest, FakeMounter mounter, FakeLifetime lifetime) : IDeviceInspector
{
    private readonly ConcurrentDictionary<string, int> _held = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, DiskContent> Content { get; } = new(StringComparer.Ordinal);

    public ConcurrentDictionary<string, bool> ForcedBusy { get; } = new(StringComparer.Ordinal);

    public bool BlkidFails { get; set; }

    public string? FailFlush { get; set; }

    public ConcurrentQueue<string> Calls { get; } = new();

    public int Held(string devicePath) => _held.GetValueOrDefault(devicePath);

    public bool IsBusy(string devicePath) =>
        ForcedBusy.ContainsKey(devicePath) || Held(devicePath) > 0
        || (mounter.Devices.TryGetValue(devicePath, out var number) && mounter.Entries.Any(e => e.Device == number));

    public Task<InspectResult> InspectAsync(string devicePath, long expectedSizeBytes, string fsType, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"inspect {devicePath}");
        if (IsBusy(devicePath))
        {
            return Task.FromResult<InspectResult>(new DeviceBusy());
        }

        _held.AddOrUpdate(devicePath, 1, (_, n) => n + 1);
        var size = guest.VolumeOf(devicePath) is { } volume ? (DeviceSizeResult)new DeviceSize(guest.SizeOf(volume)) : new DeviceUnreadable("gone (test)");
        var content = Content.GetValueOrDefault(devicePath, DiskContent.Blank);
        var (edges, blkid) = content switch
        {
            DiskContent.Xfs => (EdgeCheck.HasData, new ToolOutput(0, "DEVNAME=" + devicePath + "\nTYPE=xfs\nUSAGE=filesystem\n")),
            DiskContent.Ext4 => (EdgeCheck.HasData, new ToolOutput(0, "DEVNAME=" + devicePath + "\nTYPE=ext4\nUSAGE=filesystem\n")),
            DiskContent.UnknownData => (EdgeCheck.HasData, new ToolOutput(2, "")),
            _ => (EdgeCheck.Zero, new ToolOutput(2, "")),
        };
        if (BlkidFails)
        {
            blkid = new ToolOutput(4, "");
        }

        var inputs = new FormatInputs(size, expectedSizeBytes, edges, blkid, new ToolOutput(0, """{"signatures": []}"""), fsType,
            lifetime.ApplicationStopping.IsCancellationRequested);
        return Task.FromResult<InspectResult>(new DeviceInspected(inputs, new Release(() => _held.AddOrUpdate(devicePath, 0, (_, n) => n - 1))));
    }

    public BusyCheckResult CheckBusy(string devicePath)
    {
        Calls.Enqueue($"busy-check {devicePath}");
        return IsBusy(devicePath) ? new DeviceBusy() : new DeviceNotBusy();
    }

    public Task<FlushResult> FlushBuffersAsync(string devicePath, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"flush {devicePath}");
        return Task.FromResult<FlushResult>(FailFlush is { } reason ? new FlushFailed(reason) : new Flushed());
    }

    private sealed class Release(Action release) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                release();
            }
        }
    }
}

/// <summary>mkfs on the content model; refuses once stopping (like the real one); can be held at a gate.</summary>
public sealed class FakeFormatter(FakeInspector inspector, FakeLifetime lifetime) : IFormatter
{
    public ConcurrentQueue<string> Calls { get; } = new();

    public string? Fail { get; set; }

    /// <summary>When set, mkfs waits for it (to hold an operation in flight).</summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>Set when mkfs ran while the inspector still held the device (must never happen).</summary>
    public bool RanWhileHeld { get; private set; }

    public async Task<FormatResult> FormatAsync(string devicePath, string fsType, CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new FormatRefusedShuttingDown();
        }

        Calls.Enqueue($"mkfs.{fsType} {devicePath}");
        RanWhileHeld |= inspector.Held(devicePath) > 0;
        if (Gate is { } gate)
        {
            await gate.Task.ConfigureAwait(false);
        }

        if (Fail is { } reason)
        {
            return new FormatFailed(reason);
        }

        inspector.Content[devicePath] = fsType == "ext4" ? DiskContent.Ext4 : DiskContent.Xfs;
        return new Formatted(fsType);
    }
}

public enum ProbeAnswer
{
    /// <summary>The device shows the volume's own disk ID (as text, like a T10 wwid).</summary>
    Match,

    /// <summary>Nothing readable.</summary>
    Absent,

    /// <summary>Another disk's GUID as text: a positive mismatch.</summary>
    Mismatch,

    /// <summary>Only a binary NAA ID that doesn't hold the GUID: not found, never a mismatch.</summary>
    OpaqueBinary,
}

public sealed class FakeIdentityProbe(FakeGuest guest) : IDiskIdentityProbe
{
    public ProbeAnswer Answer { get; set; } = ProbeAnswer.Match;

    public int Reads { get; private set; }

    public IReadOnlyList<IdentitySource> Read(BlockDevice device)
    {
        Reads++;
        var id = guest.VolumeOf(device)?.VirtualDiskId;
        return Answer switch
        {
            ProbeAnswer.Match when id is not null && Guid.TryParse(id, out var guid) => [new IdentitySource("wwid", "t10.MSFT    " + guid.ToString("D"), null)],
            ProbeAnswer.Mismatch => [new IdentitySource("wwid", "t10.MSFT    0f1e2d3c-4b5a-4978-8695-a4b3c2d1e0f9", null)],
            ProbeAnswer.OpaqueBinary => [new IdentitySource("vpd_pg83 naa", null, Convert.FromHexString("600224801a2b3c4d5e6f708192a3b4c5"))],
            _ => [],
        };
    }
}

/// <summary>Records each grow (fs, device, mount point); fails when <see cref="Fail"/> is set.</summary>
public sealed class FakeGrower : IFilesystemGrower
{
    public ConcurrentQueue<(string FsType, string Device, string MountPoint)> Calls { get; } = new();

    public string? Fail { get; set; }

    public Task<GrowResult> GrowAsync(string fsType, string devicePath, string mountPoint, CancellationToken cancellationToken)
    {
        Calls.Enqueue((fsType, devicePath, mountPoint));
        return Task.FromResult<GrowResult>(Fail is { } reason ? new GrowFailed(reason) : new Grown(fsType));
    }
}

/// <summary>
/// Virtual time for the node orchestration's waits: the clock never moves on its own, and every timer (a
/// <c>Task.Delay</c> poll) fires at once on the thread pool, moving the clock forward by its due time first. So a
/// device or size wait sees exactly <c>budget / poll interval</c> looks, however slowly the machine runs: what a test
/// observes depends on how many looks it took, never on scheduling (CI run 47088720904).
/// </summary>
public sealed class SteppingTimeProvider : TimeProvider
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override DateTimeOffset GetUtcNow() => Start + TimeSpan.FromTicks(GetTimestamp());

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        new SteppingTimer(this, callback, state, dueTime);

    private sealed class SteppingTimer : ITimer
    {
        private readonly SteppingTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;
        private int _generation;

        public SteppingTimer(SteppingTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            Change(dueTime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>One shot per <see cref="Change"/> (the waits under test never use a period); a later change or dispose cancels it.</summary>
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            var generation = Interlocked.Increment(ref _generation);
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                return true;
            }

            var step = dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime;
            ThreadPool.UnsafeQueueUserWorkItem(_ =>
            {
                if (Volatile.Read(ref _generation) != generation)
                {
                    return;
                }

                Interlocked.Add(ref _owner._ticks, step.Ticks);
                _callback(_state);
            }, null);
            return true;
        }

        public void Dispose() => Interlocked.Increment(ref _generation);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
