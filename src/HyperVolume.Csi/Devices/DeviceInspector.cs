using System.Runtime.InteropServices;
using HyperVolume.Csi.Rules;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32.SafeHandles;

namespace HyperVolume.Csi.Devices;

/// <summary>
/// The device held open with <c>O_RDONLY|O_EXCL</c>: while this is open nothing can mount or claim it. Dispose to close
/// (just before mkfs or mount).
/// </summary>
public interface IExclusiveDevice : IDisposable
{
    /// <summary><c>BLKGETSIZE64</c> on the held fd.</summary>
    DeviceSizeResult GetSize();

    /// <summary>The first and last 1 MiB (or the whole device when smaller), read with <c>O_DIRECT</c> through the held fd.</summary>
    EdgeCheck ReadEdges(long size);
}

/// <summary><c>open(O_EXCL)</c> failed with <c>EBUSY</c>: mounted in some namespace, or held (holders, dm, md, …).</summary>
public sealed record DeviceBusy;

/// <summary><c>open</c> failed for another reason (ENOENT, EIO, …).</summary>
public sealed record DeviceOpenFailed(int Errno, string Reason);

public union ExclusiveOpenResult(IExclusiveDevice, DeviceBusy, DeviceOpenFailed);

/// <summary>The P/Invoke layer under <see cref="DeviceInspector"/> (a seam so the mapping to <see cref="FormatInputs"/> is testable).</summary>
public interface IBlockDeviceIo
{
    ExclusiveOpenResult OpenExclusive(string devicePath);
}

/// <summary>The device isn't busy (the exclusive open succeeded and was closed again).</summary>
public sealed record DeviceNotBusy;

/// <summary>The busy check couldn't be made (the device couldn't be opened for another reason).</summary>
public sealed record BusyCheckFailed(string Reason);

public union BusyCheckResult(DeviceNotBusy, DeviceBusy, BusyCheckFailed);

public static class BusyCheckResultExtensions
{
    /// <summary>For <see cref="UnstageFacts.BusyCheckPassed"/>: only a successful exclusive open passes.</summary>
    public static bool Passed(this BusyCheckResult result) => result.Value is DeviceNotBusy;
}

/// <summary>The device is held exclusively and every format check has been made on it.</summary>
/// <param name="Inputs">Exactly what <see cref="FormatRules.Decide"/> takes.</param>
/// <param name="Hold">The exclusive fd; close it (dispose) just before mkfs or mount.</param>
public sealed record DeviceInspected(FormatInputs Inputs, IDisposable Hold) : IDisposable
{
    public void Dispose() => Hold.Dispose();
}

public union InspectResult(DeviceInspected, DeviceBusy);

public sealed record Flushed;

public sealed record FlushFailed(string Reason);

public union FlushResult(Flushed, FlushFailed);

/// <summary>Design §7 steps 6–7: the busy check and the format checks, made on one exclusively held fd.</summary>
public interface IDeviceInspector
{
    /// <summary>
    /// Opens <paramref name="devicePath"/> <c>O_RDONLY|O_EXCL</c> (busy → <see cref="DeviceBusy"/>) and, holding it,
    /// reads the size, the edges, and runs <c>blkid -p -o export</c> and <c>wipefs -n -J</c> (they open without
    /// <c>O_EXCL</c>, so they still work). Only cancellation throws.
    /// </summary>
    Task<InspectResult> InspectAsync(string devicePath, long expectedSizeBytes, string fsType, CancellationToken cancellationToken);

    /// <summary>The unstage busy check: exclusive open, then close at once.</summary>
    BusyCheckResult CheckBusy(string devicePath);

    /// <summary><c>blockdev --flushbufs &lt;dev&gt;</c>.</summary>
    Task<FlushResult> FlushBuffersAsync(string devicePath, CancellationToken cancellationToken);
}

public sealed class DeviceInspector(IBlockDeviceIo io, IExec exec, IHostApplicationLifetime lifetime) : IDeviceInspector
{
    public static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(30);

    /// <summary>What a tool that didn't complete counts as: an exit code neither rule accepts.</summary>
    private static readonly ToolOutput NotRun = new(-1, "");

    public async Task<InspectResult> InspectAsync(string devicePath, long expectedSizeBytes, string fsType, CancellationToken cancellationToken)
    {
        switch (io.OpenExclusive(devicePath).Value)
        {
            case DeviceBusy busy:
                return busy;
            case DeviceOpenFailed failed:
                return new DeviceInspected(
                    new FormatInputs(new DeviceUnreadable(failed.Reason), expectedSizeBytes, EdgeCheck.Unreadable, NotRun, NotRun, fsType, ShutdownStarted),
                    NoHold.Instance);
            case IExclusiveDevice device:
                try
                {
                    var size = device.GetSize();
                    if (size.Value is not DeviceSize { Bytes: var bytes })
                    {
                        return new DeviceInspected(
                            new FormatInputs(size, expectedSizeBytes, EdgeCheck.Unreadable, NotRun, NotRun, fsType, ShutdownStarted), device);
                    }

                    var edges = device.ReadEdges(bytes);
                    var blkid = await RunToolAsync(KnownTools.Blkid, ["-p", "-o", "export", devicePath], cancellationToken).ConfigureAwait(false);
                    var wipefs = await RunToolAsync(KnownTools.Wipefs, ["-n", "-J", devicePath], cancellationToken).ConfigureAwait(false);
                    return new DeviceInspected(new FormatInputs(size, expectedSizeBytes, edges, blkid, wipefs, fsType, ShutdownStarted), device);
                }
                catch
                {
                    device.Dispose();
                    throw;
                }

            default:
                throw new InvalidOperationException("Unknown open result.");
        }
    }

    public BusyCheckResult CheckBusy(string devicePath)
    {
        switch (io.OpenExclusive(devicePath).Value)
        {
            case IExclusiveDevice device:
                device.Dispose();
                return new DeviceNotBusy();
            case DeviceBusy busy:
                return busy;
            case DeviceOpenFailed failed:
                return new BusyCheckFailed(failed.Reason);
            default:
                throw new InvalidOperationException("Unknown open result.");
        }
    }

    public async Task<FlushResult> FlushBuffersAsync(string devicePath, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(KnownTools.Blockdev, ["--flushbufs", devicePath], ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new Flushed() : new FlushFailed(result.Describe(KnownTools.Blockdev));
    }

    private bool ShutdownStarted => lifetime.ApplicationStopping.IsCancellationRequested;

    private async Task<ToolOutput> RunToolAsync(string tool, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(tool, arguments, ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted completed ? new ToolOutput(completed.ExitCode, completed.Stdout) : NotRun;
    }

    private sealed class NoHold : IDisposable
    {
        public static readonly NoHold Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary><see cref="IBlockDeviceIo"/> through libc: one fd opened <c>O_RDONLY|O_EXCL|O_CLOEXEC|O_DIRECT</c>.</summary>
public sealed class LinuxBlockDeviceIo : IBlockDeviceIo
{
    /// <summary>How much of each end of the device is checked for data.</summary>
    public const int EdgeBytes = 1024 * 1024;

    /// <summary><c>O_DIRECT</c> buffer alignment (covers 512 and 4096-byte logical blocks).</summary>
    private const int Alignment = 4096;

    public ExclusiveOpenResult OpenExclusive(string devicePath)
    {
        // O_EXCL on a block device = an exclusive claim: EBUSY while any mount (in any namespace) or holder has it.
        var handle = LinuxNative.Open(
            devicePath, LinuxNative.O_RDONLY | LinuxNative.O_EXCL | LinuxNative.O_CLOEXEC | LinuxNative.O_DIRECT, out var errno);
        if (handle is null)
        {
            return errno == LinuxNative.EBUSY ? new DeviceBusy() : new DeviceOpenFailed(errno, LinuxNative.Describe(errno));
        }

        return new ExclusiveDevice(handle);
    }

    private sealed class ExclusiveDevice(SafeFileHandle handle) : IExclusiveDevice
    {
        public DeviceSizeResult GetSize() =>
            LinuxNative.TryGetSize(handle, out var size, out var errno)
                ? new DeviceSize(size)
                : new DeviceUnreadable($"BLKGETSIZE64: {LinuxNative.Describe(errno)}");

        public unsafe EdgeCheck ReadEdges(long size)
        {
            if (size <= 0)
            {
                return EdgeCheck.Unreadable;
            }

            var length = (int)Math.Min(EdgeBytes, size);
            var buffer = (byte*)NativeMemory.AlignedAlloc(EdgeBytes, Alignment);
            try
            {
                foreach (var offset in new[] { 0, size - length })
                {
                    if (!LinuxNative.TryReadExactly(handle, buffer, length, offset, out _))
                    {
                        return EdgeCheck.Unreadable;
                    }

                    if (new ReadOnlySpan<byte>(buffer, length).IndexOfAnyExcept((byte)0) >= 0)
                    {
                        return EdgeCheck.HasData;
                    }
                }

                return EdgeCheck.Zero;
            }
            finally
            {
                NativeMemory.AlignedFree(buffer);
            }
        }

        public void Dispose() => handle.Dispose();
    }
}
