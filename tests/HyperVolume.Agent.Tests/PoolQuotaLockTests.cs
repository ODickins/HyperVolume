using HyperVolume.Agent.Pools;

namespace HyperVolume.Agent.Tests;

public sealed class PoolQuotaLockTests : IDisposable
{
    private readonly TempDirectory _pool = new();

    public void Dispose() => _pool.Dispose();

    private static PoolQuotaLock Lock(int timeoutMs = 150) => new(new ListLogger<PoolQuotaLock>()) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };

    private string LockPath => Path.Combine(_pool.Path, PoolQuotaLock.FileName);

    [Fact]
    public async Task Acquire_CreatesLockFile_AndReleaseDeletesIt()
    {
        var held = Assert.IsType<PoolQuotaLockHeld>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);
        Assert.True(File.Exists(LockPath));

        held.Handle.Dispose();

        Assert.False(File.Exists(LockPath));
    }

    [Fact]
    public async Task SecondHolder_IsBusyUntilTheFirstReleases()
    {
        var first = Assert.IsType<PoolQuotaLockHeld>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);

        Assert.IsType<PoolQuotaLockBusy>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);

        first.Handle.Dispose();
        var second = Assert.IsType<PoolQuotaLockHeld>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);
        second.Handle.Dispose();
    }

    [Fact]
    public async Task Waiter_GetsTheLockWhenReleasedWithinTheTimeout()
    {
        var first = Assert.IsType<PoolQuotaLockHeld>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);

        var waiting = Lock(timeoutMs: 30_000).AcquireAsync(_pool.Path, CancellationToken.None); // ends once released; generous for a busy runner
        await Task.Delay(100);
        first.Handle.Dispose();

        var second = Assert.IsType<PoolQuotaLockHeld>((await waiting).Value);
        second.Handle.Dispose();
    }

    [Fact]
    public async Task LeftoverLockFileWithNoHandle_IsNotALock()
    {
        // e.g. a crash where DeleteOnClose didn't get to run: no handle, no lock.
        File.WriteAllText(LockPath, "");

        var held = Assert.IsType<PoolQuotaLockHeld>((await Lock().AcquireAsync(_pool.Path, CancellationToken.None)).Value);
        held.Handle.Dispose();
    }
}
