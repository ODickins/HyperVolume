extern alias driver;

using System.Net.Sockets;
using Csi.V1;
using driver::HyperVolume.Csi.Hosting;

namespace HyperVolume.Csi.Tests;

/// <summary>Design §7: a stale socket is removed; a live one is taken over (a new DaemonSet pod replaces a terminating one).</summary>
public sealed class SocketTakeoverTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private Task<SocketPreparationResult> PrepareAsync(string path) =>
        UnixSocketTakeover.PrepareAsync(path, TimeSpan.FromSeconds(2), CancellationToken.None);

    [LinuxFact]
    public async Task NothingThere_IsFree_AndTheFolderIsCreated()
    {
        var path = Path.Combine(_folder.Path, "plugins", "csi.sock");

        Assert.IsType<SocketPathFree>((await PrepareAsync(path)).Value);
        Assert.True(Directory.Exists(Path.GetDirectoryName(path)));
    }

    [LinuxFact]
    public async Task DeadSocketFile_IsRemoved()
    {
        var path = _folder.File("csi.sock");
        CreateDeadSocketFile(path);

        Assert.IsType<StaleSocketRemoved>((await PrepareAsync(path)).Value);
        Assert.False(File.Exists(path));
    }

    [LinuxFact]
    public async Task LeftoverRegularFile_IsRemoved()
    {
        var path = _folder.File("csi.sock");
        await File.WriteAllTextAsync(path, string.Empty);

        Assert.IsType<StaleSocketRemoved>((await PrepareAsync(path)).Value);
        Assert.False(File.Exists(path));
    }

    [LinuxFact]
    public async Task LiveListener_IsFound_AndLeftForTheAtomicRename()
    {
        var path = _folder.File("csi.sock");
        using var listener = Listen(path);

        Assert.IsType<LiveSocketFound>((await PrepareAsync(path)).Value);
        Assert.True(File.Exists(path));
    }

    [LinuxFact]
    public async Task Directory_IsUnusable()
    {
        var path = _folder.File("csi.sock");
        Directory.CreateDirectory(path);

        Assert.IsType<SocketPathUnusable>((await PrepareAsync(path)).Value);
    }

    [LinuxFact]
    public async Task Driver_StartsOverADeadSocketFile()
    {
        CreateDeadSocketFile(_folder.File("csi.sock"));

        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");

        Assert.Equal("csi.hypervolume.io", (await new Identity.IdentityClient(driver.Channel).GetPluginInfoAsync(new GetPluginInfoRequest())).Name);
        Assert.Contains(driver.Logs.Entries, e => e.Contains("Removed a stale socket", StringComparison.Ordinal));
    }

    [LinuxFact]
    public async Task Driver_TakesOverALiveListener()
    {
        var path = _folder.File("csi.sock");
        using var predecessor = Listen(path);

        await using var driver = await RunningDriver.StartAsync(_folder, "resizer");

        Assert.Contains(driver.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal) && e.Contains("taking the path over", StringComparison.Ordinal));
        Assert.True((await new Identity.IdentityClient(driver.Channel).ProbeAsync(new ProbeRequest())).Ready);
    }

    /// <summary>
    /// The rollout case: the old driver keeps running (finishing in-flight calls) after the new one took the path, then
    /// exits. Its exit must not remove the new driver's socket (.NET deletes a Unix socket's bound file on close).
    /// </summary>
    [LinuxFact]
    public async Task PredecessorDriverExiting_LeavesTheNewDriverReachable()
    {
        var old = await RunningDriver.StartAsync(_folder, "resizer");
        await using var current = await RunningDriver.StartAsync(_folder, "resizer");

        await old.DisposeAsync();

        Assert.True(File.Exists(current.SocketPath));
        Assert.Equal(["csi.sock"], Directory.GetFileSystemEntries(_folder.Path).Select(Path.GetFileName).Where(n => n!.StartsWith("csi.sock", StringComparison.Ordinal)));
        using var fresh = RunningDriver.ChannelTo(current.SocketPath);
        Assert.True((await new Identity.IdentityClient(fresh).ProbeAsync(new ProbeRequest())).Ready);
    }

    [LinuxFact]
    public async Task Driver_RefusesToStart_WhenThePathIsADirectory()
    {
        Directory.CreateDirectory(_folder.File("csi.sock"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunningDriver.StartAsync(_folder, "resizer"));
        Assert.Contains("is a directory", error.Message, StringComparison.Ordinal);
    }

    private static Socket Listen(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(path));
        socket.Listen();
        return socket;
    }

    /// <summary>A socket file nobody listens on: bound elsewhere and renamed, so closing it doesn't delete it.</summary>
    private void CreateDeadSocketFile(string path)
    {
        var bound = _folder.File("dead.tmp");
        using (var socket = Listen(bound))
        {
            File.Move(bound, path);
        }

        Assert.True(File.Exists(path));
    }
}
