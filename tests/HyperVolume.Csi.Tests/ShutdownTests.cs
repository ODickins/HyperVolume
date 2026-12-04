extern alias driver;

using System.Diagnostics;
using System.Net.Sockets;
using Csi.V1;
using driver::HyperVolume.Csi.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace HyperVolume.Csi.Tests;

/// <summary>SIGTERM: stop accepting, let in-flight calls and detached operations finish within the shutdown timeout.</summary>
public sealed class ShutdownTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task Stop_WaitsForADetachedOperation()
    {
        // A bounded shutdown timeout, so a failure here can't hold the run for the default 110 s.
        await using var driver = await RunningDriver.StartAsync(_folder, "node", "--shutdown-timeout", "30");
        var operation = new TaskCompletionSource();
        _ = driver.App.Services.GetRequiredService<DetachedOperations>().Track(operation.Task);

        var stopping = driver.App.StopAsync();

        // Node mode stops several hosted services before the drain starts: wait for its log line, not a fixed time.
        await AgentHarness.Eventually(
            () => driver.Logs.Entries.Any(e => e.Contains("Waiting for 1 detached operation", StringComparison.Ordinal)), "the drain to start");
        Assert.False(stopping.IsCompleted);

        operation.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [LinuxFact]
    public async Task Stop_StopsAccepting_BeforeWaitingForDetachedOperations()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");
        var operation = new TaskCompletionSource();
        _ = driver.App.Services.GetRequiredService<DetachedOperations>().Track(operation.Task);

        var stopping = driver.App.StopAsync();
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await Assert.ThrowsAsync<SocketException>(() => socket.ConnectAsync(new UnixDomainSocketEndPoint(driver.SocketPath)));

        operation.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [LinuxFact]
    public async Task Stop_GivesUpOnDetachedOperations_AtTheShutdownTimeout()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer", "--shutdown-timeout", "1");
        var stuck = new TaskCompletionSource();
        _ = driver.App.Services.GetRequiredService<DetachedOperations>().Track(stuck.Task);

        var watch = Stopwatch.StartNew();
        await driver.App.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(5));
        Assert.Contains(driver.Logs.Entries, e => e.Contains("Shutdown timeout reached with 1 detached operation", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task OperationsTrackedWhileWaiting_AreWaitedFor()
    {
        var operations = new DetachedOperations();
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        _ = operations.Track(first.Task);

        var idle = operations.WhenIdleAsync(CancellationToken.None);
        _ = operations.Track(second.Task);
        first.SetResult();
        await Task.Delay(100);
        Assert.False(idle.IsCompleted);

        second.SetException(new InvalidOperationException("failed operations count as finished"));
        await idle.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, operations.Count);
    }

    [LinuxFact]
    public async Task CompletedOperations_AreForgotten()
    {
        var operations = new DetachedOperations();

        await operations.Track(Task.Delay(10));

        Assert.Equal(0, operations.Count);
    }

    [LinuxFact]
    public async Task NoDetachedOperations_StopIsPrompt()
    {
        var driver = await RunningDriver.StartAsync(_folder, "node");
        Assert.True((await new Identity.IdentityClient(driver.Channel).ProbeAsync(new ProbeRequest())).Ready);

        var watch = Stopwatch.StartNew();
        await driver.DisposeAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Stop took {watch.Elapsed}.");
    }
}
