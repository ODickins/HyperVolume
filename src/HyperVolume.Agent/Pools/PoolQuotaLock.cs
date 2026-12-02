using System.Diagnostics;

namespace HyperVolume.Agent.Pools;

/// <summary>This host holds the pool's quota lock until <see cref="Handle"/> is disposed.</summary>
public sealed record PoolQuotaLockHeld(IDisposable Handle);

/// <summary>Another host (or a stuck handle) held the lock for the whole timeout.</summary>
public sealed record PoolQuotaLockBusy(string Reason);

public union PoolQuotaLockResult(PoolQuotaLockHeld, PoolQuotaLockBusy);

/// <summary>
/// Cross-host lock around "add up the pool, then create or resize", so two hosts can't both fit into the same quota
/// headroom. It is an open handle on <c>&lt;pool&gt;\_quota.lock</c> with <see cref="FileShare.None"/>: the file system
/// (the CSV, cluster-wide) decides who holds it, exactly as for lease files. Nothing to expire: if the agent or the
/// host dies, the handle goes and so does the lock. <see cref="FileOptions.DeleteOnClose"/> removes the file on release.
/// The <c>_</c> prefix is reserved and <c>.lock</c> is neither a disk nor a lease, so the reconciler ignores it.
/// Take the in-process <see cref="Volumes.PoolLocks"/> lock first.
/// </summary>
public sealed class PoolQuotaLock(ILogger<PoolQuotaLock> logger)
{
    public const string FileName = Volumes.VolumeFiles.QuotaLockFileName;

    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);

    /// <summary>How long to keep trying before reporting busy (the caller then answers <c>notReady</c>).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    public async Task<PoolQuotaLockResult> AcquireAsync(string poolPath, CancellationToken cancellationToken)
    {
        var path = Path.Combine(poolPath, FileName);
        var elapsed = Stopwatch.StartNew();
        string? lastError = null;
        while (true)
        {
            try
            {
                var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.OpenOrCreate,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    Options = FileOptions.DeleteOnClose,
                });
                return new PoolQuotaLockHeld(stream);
            }
            catch (IOException ex) when (ex.HResult is SharingViolation or LockViolation)
            {
                lastError = "held by another host";
            }
            catch (UnauthorizedAccessException ex)
            {
                // Also what a file pending deletion (just released elsewhere) looks like; retry like a busy lock.
                lastError = ex.Message;
            }

            if (elapsed.Elapsed >= Timeout)
            {
                logger.LogWarning("Pool quota lock {Path} still busy after {Timeout}: {Reason}", path, Timeout, lastError);
                return new PoolQuotaLockBusy($"the pool's quota lock is busy ({lastError}); retry");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(25, 150)), cancellationToken).ConfigureAwait(false);
        }
    }
}
