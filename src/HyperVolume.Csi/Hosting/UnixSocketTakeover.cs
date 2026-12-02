using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Hosting;

/// <summary>Nothing was at the socket path.</summary>
public sealed record SocketPathFree;

/// <summary>A socket file was there but nothing answered on it (a previous process died); it was removed.</summary>
public sealed record StaleSocketRemoved;

/// <summary>
/// A listener answered on the path (a terminating pod of the previous DaemonSet revision). It is left in place until
/// <see cref="UnixSocketTakeover.Publish"/> atomically replaces it, because kubelet must reach the new process. The old
/// listener keeps serving the calls it already has.
/// </summary>
public sealed record LiveSocketFound;

/// <summary>The path can't be used (a directory, or the file or its folder can't be removed or created).</summary>
public sealed record SocketPathUnusable(string Reason);

public union SocketPreparationResult(SocketPathFree, StaleSocketRemoved, LiveSocketFound, SocketPathUnusable);

/// <summary>
/// Takes over the CSI socket path (design §7). Kestrel binds a private sibling path (<see cref="BindPathFor"/>) and
/// <see cref="Publish"/> renames it onto the CSI path once listening. The rename replaces a live predecessor's socket
/// atomically, and it also matters at exit: .NET deletes a Unix socket's file when the socket that bound it closes, so a
/// terminating driver that had bound the CSI path itself would delete its successor's socket file. Bound this way it
/// deletes only its own, long-gone private path. The published file is left behind at exit; the next start removes it
/// as stale.
/// </summary>
public static class UnixSocketTakeover
{
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Length of the <c>.xxxxxxxx</c> suffix of the private bind path.</summary>
    public const int BindSuffixLength = 9;

    public static string BindPathFor(string socketPath) =>
        $"{socketPath}.{RandomNumberGenerator.GetHexString(BindSuffixLength - 1, lowercase: true)}";

    public static async Task<SocketPreparationResult> PrepareAsync(string path, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        if (Directory.Exists(path))
        {
            return new SocketPathUnusable($"'{path}' is a directory.");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SocketPathUnusable($"Cannot create the folder for '{path}': {e.Message}");
        }

        // File.Exists is false for a dangling symlink, which rename would still replace; treat it as stale.
        if (!File.Exists(path) && new FileInfo(path).LinkTarget is null)
        {
            return new SocketPathFree();
        }

        if (await AnswersAsync(path, connectTimeout, cancellationToken))
        {
            return new LiveSocketFound();
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SocketPathUnusable($"Cannot remove the stale '{path}': {e.Message}");
        }

        return new StaleSocketRemoved();
    }

    /// <summary>Atomically renames the listening socket at <paramref name="bindPath"/> onto <paramref name="socketPath"/>.</summary>
    public static void Publish(string bindPath, string socketPath) => File.Move(bindPath, socketPath, overwrite: true);

    private static async Task<bool> AnswersAsync(string path, TimeSpan connectTimeout, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(connectTimeout);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Accepted into a full backlog but never served: something holds it, so treat it as live.
            return true;
        }
    }
}

/// <summary>Where Kestrel binds and where the socket is published.</summary>
public sealed record UnixSocketBinding(string SocketPath, string BindPath);

/// <summary>
/// Clears the CSI path before any hosted service starts (so before Kestrel binds the private path), and publishes the
/// socket once every hosted service has started.
/// </summary>
public sealed class UnixSocketPreparation(UnixSocketBinding binding, ILogger<UnixSocketPreparation> logger) : IHostedLifecycleService
{
    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        switch ((await UnixSocketTakeover.PrepareAsync(binding.SocketPath, UnixSocketTakeover.DefaultConnectTimeout, cancellationToken)).Value)
        {
            case StaleSocketRemoved:
                logger.LogInformation("Removed a stale socket at {SocketPath}", binding.SocketPath);
                break;
            case LiveSocketFound:
                logger.LogWarning("Another process is listening on {SocketPath}; taking the path over (expected while a previous driver pod terminates)", binding.SocketPath);
                break;
            case SocketPathUnusable unusable:
                throw new InvalidOperationException($"Cannot listen on {binding.SocketPath}: {unusable.Reason}");
        }
    }

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        UnixSocketTakeover.Publish(binding.BindPath, binding.SocketPath);
        logger.LogInformation("Serving CSI on {SocketPath}", binding.SocketPath);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
