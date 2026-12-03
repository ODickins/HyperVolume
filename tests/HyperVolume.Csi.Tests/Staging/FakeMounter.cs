extern alias driver;

using System.Collections.Concurrent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// An in-memory host mount table behind <see cref="IMounter"/>. Device paths map to numbers through
/// <see cref="Devices"/> (the fake locator registers them). Paths are compared as given (tests use one spelling).
/// </summary>
public sealed class FakeMounter : IMounter
{
    private readonly Lock _gate = new();
    private readonly List<MountEntry> _entries = [];

    /// <summary>Device path → major:minor, for mounts of a device.</summary>
    public ConcurrentDictionary<string, DeviceNumber> Devices { get; } = new(StringComparer.Ordinal);

    public ConcurrentQueue<string> Calls { get; } = new();

    public bool TableUnavailable { get; set; }

    public string? FailMount { get; set; }

    public string? FailBind { get; set; }

    public string? FailUnmount { get; set; }

    /// <summary>The bind mount "succeeds" but never shows in the host table (no mount propagation).</summary>
    public bool BindInvisible { get; set; }

    /// <summary>Called when <see cref="MountAsync"/> runs (e.g. to check what is held while it does).</summary>
    public Action<string, string>? OnMount { get; set; }

    public IReadOnlyList<MountEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>Adds a mount directly (a test's starting state).</summary>
    public void Add(string target, DeviceNumber device, string fsType = "xfs", string options = "rw,relatime")
    {
        lock (_gate)
        {
            _entries.Add(new MountEntry(target, "/dev/test", device, fsType, options, "shared"));
        }
    }

    public MountEntry? TopAt(string target)
    {
        lock (_gate)
        {
            return _entries.LastOrDefault(e => e.Target == target);
        }
    }

    public Task<MountTableResult> ReadHostMountsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<MountTableResult>(TableUnavailable ? new MountTableUnavailable("findmnt failed (test)") : new MountTable(Entries));

    public Task<MountResult> MountAsync(string devicePath, string target, string fsType, IReadOnlyList<string> extraOptions, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"mount {fsType} {devicePath} {target} [{string.Join(',', extraOptions)}]");
        OnMount?.Invoke(devicePath, target);
        if (FailMount is { } reason)
        {
            return Done(new MountFailed(reason));
        }

        if (!Devices.TryGetValue(devicePath, out var device))
        {
            return Done(new MountFailed($"mount: {devicePath}: no such device (test)"));
        }

        Add(target, device, fsType, string.Join(',', new[] { "rw", "relatime" }.Concat(extraOptions)));
        return Done(new MountDone());
    }

    public Task<MountResult> BindMountAsync(string source, string target, bool readOnly, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"bind {source} {target} {(readOnly ? "ro" : "rw")}");
        if (FailBind is { } reason)
        {
            return Done(new MountFailed(reason));
        }

        if (TopAt(source) is not { } mounted)
        {
            return Done(new MountFailed($"{source} isn't mounted (test)"));
        }

        if (!BindInvisible)
        {
            Add(target, mounted.Device!.Value, mounted.FsType, readOnly ? "ro,relatime" : "rw,relatime");
        }

        return Done(new MountDone());
    }

    public Task<MountResult> UnmountAsync(string target, CancellationToken cancellationToken)
    {
        Calls.Enqueue($"umount {target}");
        if (TableUnavailable)
        {
            return Done(new MountFailed("findmnt failed (test)"));
        }

        lock (_gate)
        {
            var index = _entries.FindLastIndex(e => e.Target == target);
            if (index < 0)
            {
                return Done(new MountDone());
            }

            if (FailUnmount is { } reason)
            {
                return Done(new MountFailed(reason));
            }

            _entries.RemoveAt(index);
            return Done(_entries.Any(e => e.Target == target) ? new MountFailed($"{target} is still a mount point (test)") : new MountDone());
        }
    }

    public Task<MountPointResult> IsMountPointAsync(string target, CancellationToken cancellationToken) =>
        Task.FromResult<MountPointResult>(TableUnavailable
            ? new MountTableUnavailable("findmnt failed (test)")
            : TopAt(target) is { } top ? new MountPoint(top) : new NotAMountPoint());

    public Task<DeviceMountsResult> MountsOfAsync(DeviceNumber device, CancellationToken cancellationToken) =>
        Task.FromResult<DeviceMountsResult>(TableUnavailable
            ? new MountTableUnavailable("findmnt failed (test)")
            : new DeviceMounts([.. Entries.Where(e => e.Device == device)]));

    public Task<StagingObservationResult> ObserveStagingAsync(string stagingPath, CancellationToken cancellationToken) =>
        Task.FromResult<StagingObservationResult>(TableUnavailable
            ? new MountTableUnavailable("findmnt failed (test)")
            : TopAt(stagingPath) is { } top ? new StagingObservation(true, top.Device) : StagingObservation.NotMounted);

    private static Task<MountResult> Done(MountResult result) => Task.FromResult(result);
}
