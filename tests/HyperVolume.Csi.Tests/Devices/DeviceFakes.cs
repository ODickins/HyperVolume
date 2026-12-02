extern alias driver;

using System.Collections.Concurrent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;
using Microsoft.Extensions.Hosting;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>Records every call; answers from a per-tool script (default: exit 0, no output).</summary>
public sealed class FakeExec : IExec
{
    private readonly ConcurrentDictionary<string, Func<IReadOnlyList<string>, CancellationToken, Task<ExecResult>>> _answers = new();

    public ConcurrentQueue<(string Tool, string[] Arguments)> Calls { get; } = new();

    /// <summary>Called before answering (e.g. to check what is held while a tool runs).</summary>
    public Action<string>? OnRun { get; set; }

    public void Answer(string tool, int exitCode, string stdout = "", string stderr = "") =>
        _answers[tool] = (_, _) => Task.FromResult<ExecResult>(new ExecCompleted(exitCode, stdout, stderr));

    public void Answer(string tool, ExecResult result) => _answers[tool] = (_, _) => Task.FromResult(result);

    public void Answer(string tool, Func<IReadOnlyList<string>, CancellationToken, Task<ExecResult>> answer) => _answers[tool] = answer;

    public Task<ExecResult> RunAsync(string tool, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Calls.Enqueue((tool, [.. arguments]));
        OnRun?.Invoke(tool);
        return _answers.TryGetValue(tool, out var answer)
            ? answer(arguments, cancellationToken)
            : Task.FromResult<ExecResult>(new ExecCompleted(0, "", ""));
    }
}

public sealed class FakeLifetime : IHostApplicationLifetime, IDisposable
{
    private readonly CancellationTokenSource _started = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _stopped = new();

    public CancellationToken ApplicationStarted => _started.Token;

    public CancellationToken ApplicationStopping => _stopping.Token;

    public CancellationToken ApplicationStopped => _stopped.Token;

    public void StopApplication() => _stopping.Cancel();

    public void Dispose()
    {
        _started.Dispose();
        _stopping.Dispose();
        _stopped.Dispose();
    }
}

/// <summary>A fake <see cref="IBlockDeviceIo"/>: one scripted open result per call.</summary>
public sealed class FakeBlockDeviceIo : IBlockDeviceIo
{
    public Func<string, ExclusiveOpenResult> Open { get; set; } = _ => new FakeDevice(1024L * 1024 * 1024, EdgeCheck.Zero);

    public List<string> Opened { get; } = [];

    public ExclusiveOpenResult OpenExclusive(string devicePath)
    {
        Opened.Add(devicePath);
        return Open(devicePath);
    }
}

public sealed class FakeDevice(DeviceSizeResult size, EdgeCheck edges) : IExclusiveDevice
{
    public FakeDevice(long size, EdgeCheck edges)
        : this(new DeviceSize(size), edges)
    {
    }

    public bool Disposed { get; private set; }

    public long? EdgesReadWithSize { get; private set; }

    public DeviceSizeResult GetSize() => size;

    public EdgeCheck ReadEdges(long size)
    {
        EdgesReadWithSize = size;
        return edges;
    }

    public void Dispose() => Disposed = true;
}
