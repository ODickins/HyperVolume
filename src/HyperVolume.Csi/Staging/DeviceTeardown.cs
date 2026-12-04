using HyperVolume.Csi.Devices;

namespace HyperVolume.Csi.Staging;

/// <summary>
/// The guest half of unstage's teardown (design §7 step 5), shared with NodeStage's best-effort detach so both remove a
/// disk the same way: <c>blockdev --flushbufs</c>, then <c>device/delete</c> after re-checking the SCSI address still
/// leads to the same major:minor. <c>detachVolume</c> follows, by the caller.
/// </summary>
public sealed class DeviceTeardown(IDeviceInspector inspector, IBlockDeviceLocator locator)
{
    /// <summary>Null when the guest device is flushed and deleted; else why not (nothing more was done).</summary>
    public async Task<string?> FlushAndDeleteAsync(BlockDevice device, CancellationToken cancellationToken)
    {
        if ((await inspector.FlushBuffersAsync(device.DevicePath, cancellationToken).ConfigureAwait(false)).Value is FlushFailed flush)
        {
            return $"flushing {device.DevicePath} failed: {flush.Reason}";
        }

        return locator.Delete(device).Value switch
        {
            DeviceDeleted => null,
            DeviceDeleteRefused refused => $"device/delete of {device.DevicePath} refused: {refused.Reason}",
            DeviceDeleteFailed failed => $"device/delete of {device.DevicePath} failed: {failed.Reason}",
            _ => "device/delete: no result",
        };
    }
}
