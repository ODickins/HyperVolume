using System.Collections.Concurrent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Ocfs2.O2cb;

public sealed record OpDone;

public sealed record OpFailed(string Reason, bool ShuttingDown = false);

public union OpResult(OpDone, OpFailed);

/// <summary>
/// The o2cb operations on devices (plan 07 D11): <c>Format</c>, <c>Mount</c>, the online grow, and the reads
/// (<c>debugfs.ocfs2</c> stats/slotmap/hb, <c>blkid</c>), all through the driver's own <see cref="IExec"/>. The
/// existing <c>IMounter.MountAsync</c> refuses ocfs2 and is never called for it.
/// </summary>
public interface IOcfs2Operations
{
    /// <summary>mkfs.ocfs2 with the pinned arguments; serialised per device; never started once shutdown began.</summary>
    Task<OpResult> FormatAsync(string device, bool heartbeat, int slots, string clusterName, string uuid, string label, CancellationToken cancellationToken);

    Task<OpResult> WipeAsync(string device, CancellationToken cancellationToken);

    Task<OpResult> MountAsync(string device, string target, IReadOnlyList<string> flags, CancellationToken cancellationToken);

    /// <summary><c>tunefs.ocfs2 -S</c> to exactly <paramref name="sizeBytes"/>.</summary>
    Task<OpResult> TunefsGrowAsync(string device, long sizeBytes, CancellationToken cancellationToken);

    Task<long?> FilesystemSizeAsync(string device, CancellationToken cancellationToken);

    Task<int?> MaxSlotsAsync(string device, CancellationToken cancellationToken);

    Task<IReadOnlyList<int>?> SlotmapAsync(string device, CancellationToken cancellationToken);

    Task<HeartbeatSample?> HeartbeatAsync(string device, CancellationToken cancellationToken);

    Task<string?> FsUuidAsync(string device, CancellationToken cancellationToken);
}

public sealed class Ocfs2Operations(IExec exec, DetachedOperations detached, IHostApplicationLifetime lifetime, ILogger<Ocfs2Operations> logger) : IOcfs2Operations
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _formatting = new(StringComparer.Ordinal);

    public async Task<OpResult> FormatAsync(string device, bool heartbeat, int slots, string clusterName, string uuid, string label, CancellationToken cancellationToken)
    {
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return new OpFailed("the driver is shutting down; mkfs wasn't started", ShuttingDown: true);
        }

        var gate = _formatting.GetOrAdd(device, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var arguments = heartbeat ? Ocfs2Commands.MkfsHeartbeat(device, clusterName, uuid) : Ocfs2Commands.MkfsData(device, slots, clusterName, uuid, label);
            logger.LogInformation("Formatting {Device} as OCFS2 ({Kind}, {Slots} slots, UUID {Uuid})", device, heartbeat ? "heartbeat" : "data", heartbeat ? 1 : slots, uuid);

            // mkfs runs detached from the caller (a gRPC cancellation must never kill it halfway); the drain waits for it.
            var run = exec.RunAsync(Ocfs2Tools.MkfsOcfs2, arguments, Ocfs2Commands.MkfsTimeout, CancellationToken.None);
            _ = detached.Track(run);
            var result = await run.WaitAsync(cancellationToken).ConfigureAwait(false);
            return result.Value is ExecCompleted { ExitCode: 0 } ? new OpDone() : new OpFailed(result.Describe(Ocfs2Tools.MkfsOcfs2));
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<OpResult> WipeAsync(string device, CancellationToken cancellationToken) =>
        RunAsync(Ocfs2Tools.Wipefs, Ocfs2Commands.WipeAll(device), cancellationToken);

    public Task<OpResult> MountAsync(string device, string target, IReadOnlyList<string> flags, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(target);
        return RunAsync(Ocfs2Tools.Mount, Ocfs2Commands.MountData(device, target, Ocfs2CapabilityRules.MountOptionString(flags)), cancellationToken);
    }

    public Task<OpResult> TunefsGrowAsync(string device, long sizeBytes, CancellationToken cancellationToken) =>
        RunAsync(Ocfs2Tools.TunefsOcfs2, Ocfs2Commands.TunefsGrow(device, sizeBytes), cancellationToken);

    public async Task<long?> FilesystemSizeAsync(string device, CancellationToken cancellationToken) =>
        await DebugfsAsync(device, "stats", cancellationToken).ConfigureAwait(false) is { } output ? Ocfs2Commands.ParseFilesystemSize(output) : null;

    public async Task<int?> MaxSlotsAsync(string device, CancellationToken cancellationToken) =>
        await DebugfsAsync(device, "stats", cancellationToken).ConfigureAwait(false) is { } output ? Ocfs2Commands.ParseMaxSlots(output) : null;

    public async Task<IReadOnlyList<int>?> SlotmapAsync(string device, CancellationToken cancellationToken) =>
        await DebugfsAsync(device, "slotmap", cancellationToken).ConfigureAwait(false) is { } output ? Ocfs2Commands.ParseSlotmap(output) : null;

    public async Task<HeartbeatSample?> HeartbeatAsync(string device, CancellationToken cancellationToken) =>
        await DebugfsAsync(device, "hb", cancellationToken).ConfigureAwait(false) is { } output && Ocfs2Commands.ParseHeartbeat(output) is { } slots
            ? new HeartbeatSample(slots)
            : null;

    public async Task<string?> FsUuidAsync(string device, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(Ocfs2Tools.Blkid, Ocfs2Commands.Blkid(device), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } completed && BlkidExport.Parse(completed.Stdout).Value is BlkidProbe probe
            && probe.Values.TryGetValue("UUID", out var uuid) ? uuid : null;
    }

    private async Task<string?> DebugfsAsync(string device, string command, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(Ocfs2Tools.DebugfsOcfs2, Ocfs2Commands.Debugfs(device, command), Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        if (result.Value is ExecCompleted { ExitCode: 0 } completed)
        {
            return completed.Stdout;
        }

        logger.LogDebug("debugfs.ocfs2 -R {Command} {Device}: {Result}", command, device, result.Describe(Ocfs2Tools.DebugfsOcfs2));
        return null;
    }

    private async Task<OpResult> RunAsync(string tool, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var result = await exec.RunAsync(tool, arguments, Ocfs2Commands.ToolTimeout, cancellationToken).ConfigureAwait(false);
        return result.Value is ExecCompleted { ExitCode: 0 } ? new OpDone() : new OpFailed(result.Describe(tool));
    }
}
