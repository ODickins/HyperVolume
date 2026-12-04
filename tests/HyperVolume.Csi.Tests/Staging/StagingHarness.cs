extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Hosting;
using driver::HyperVolume.Csi.Rules;
using driver::HyperVolume.Csi.Staging;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Devices;
using Microsoft.Extensions.Logging;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Staging;

/// <summary>
/// The node orchestration against the fake agent (real client and pool, VM A) and the fake guest, inspector, formatter,
/// mounter and identity probe; real <see cref="VolumeLocks"/> (flock on a temp plugin dir) and <see cref="VolumeOperations"/>.
/// Device and size waits run on <see cref="Time"/>, virtual time that moves only by the waits' own polls, so their
/// outcome depends on the number of looks, never on how fast the machine runs.
/// </summary>
public sealed class StagingHarness : IAsyncDisposable
{
    public static readonly StageTimings FastTimings = new(
        TimeSpan.FromSeconds(5),
        new DeviceWaitOptions(TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(20)),
        TimeSpan.FromMilliseconds(400));

    private readonly ILoggerFactory _loggers;

    private StagingHarness(DiskIdentityPolicy policy)
    {
        Agent = AgentHarness.Start();
        Guest = new FakeGuest(Agent.Model, AgentHarness.VmA, Mounter);
        Inspector = new FakeInspector(Guest, Mounter, Lifetime);
        Formatter = new FakeFormatter(Inspector, Lifetime);
        Probe = new FakeIdentityProbe(Guest);
        PluginDir = Directory.CreateDirectory(Folder.File("plugin")).FullName;
        Locks = new VolumeLocks(PluginDir, TimeProvider.System, TimeSpan.FromMilliseconds(100));
        Operations = new VolumeOperations(Locks, Detached);
        _loggers = LoggerFactory.Create(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Teardown = new DeviceTeardown(Inspector, Guest);
        Stager = new NodeStager(
            Agent.Client, Cache, Guest, Inspector, Formatter, Mounter, Probe, Teardown, Operations, policy, FastTimings, Time,
            _loggers.CreateLogger<NodeStager>());
        Unstager = new NodeUnstager(
            Agent.Client, Guest, Inspector, Mounter, Teardown, Operations, Time, _loggers.CreateLogger<NodeUnstager>(),
            new DeviceWaitOptions(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20)));
        Expander = new NodeExpander(
            Agent.Client, Guest, Mounter, Grower, Operations, FastExpandTimings, Time, _loggers.CreateLogger<NodeExpander>(), Refusals);
    }

    /// <summary>What the expander reported as refused expansions (the PVC events).</summary>
    public RecordingRefusals Refusals { get; } = new();

    public sealed class RecordingRefusals : IExpansionRefusals
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(string VolumeId, string PersistentVolume, string Code, long Target, string Message)> _calls = new();

        public IReadOnlyList<(string VolumeId, string PersistentVolume, string Code, long Target, string Message)> Calls => [.. _calls];

        public void Refused(string volumeId, string persistentVolume, string agentCode, long targetBytes, string message) =>
            _calls.Enqueue((volumeId, persistentVolume, agentCode, targetBytes, message));
    }

    public static readonly ExpandTimings FastExpandTimings = new(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20));

    /// <summary>The stager's, unstager's and expander's clock (not the locks' or the agent client's).</summary>
    public SteppingTimeProvider Time { get; } = new();

    public FakeGrower Grower { get; } = new();

    public NodeExpander Expander { get; }

    public AgentHarness Agent { get; }

    public FakeAgentModel Model => Agent.Model;

    public TempFolder Folder { get; } = new();

    public FakeMounter Mounter { get; } = new();

    public FakeGuest Guest { get; }

    public FakeInspector Inspector { get; }

    public FakeFormatter Formatter { get; }

    public FakeIdentityProbe Probe { get; }

    public FakeLifetime Lifetime { get; } = new();

    public AgentHandshakeCache Cache { get; } = new();

    public DetachedOperations Detached { get; } = new();

    public string PluginDir { get; }

    public VolumeLocks Locks { get; }

    public VolumeOperations Operations { get; }

    public DeviceTeardown Teardown { get; }

    public NodeStager Stager { get; }

    public NodeUnstager Unstager { get; }

    public Task<CsiStatus> Unstage(string volumeId, string staging) => Unstager.UnstageAsync(volumeId, staging, CancellationToken.None);

    public CapturingLoggerProvider Logs { get; } = new();

    public string StorageId => Model.StorageId!.Value.ToString("D");

    public static StagingHarness Start(DiskIdentityPolicy policy = DiskIdentityPolicy.Warn) => new(policy);

    public ILogger<T> Logger<T>() => _loggers.CreateLogger<T>();

    public string VolumeId(string name) => $"{StorageId}/{name}";

    public FakeVolume AddVolume(string name, long size = 1L << 30) => Model.AddVolume(AgentHarness.PoolName, name, size);

    public string Staging(string name = "staging")
    {
        var path = Folder.File(name);
        Directory.CreateDirectory(path);
        return path;
    }

    public async Task RefreshHandshake() => Cache.Record(await Agent.Client.HandshakeAsync(), DateTimeOffset.UtcNow);

    public Task<CsiStatus> Stage(string volumeId, string staging, V1.VolumeCapability? capability = null) =>
        Stager.StageAsync(new StageRequest(volumeId, staging, capability ?? NodePublisherTests.Capability()), CancellationToken.None);

    public int Requests(string type) => Agent.Received(type).Count;

    public string DevicePath(string name) => Guest.DevicePathOf(name);

    public async ValueTask DisposeAsync()
    {
        Formatter.Gate?.TrySetResult();
        await Detached.WhenIdleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await Agent.DisposeAsync();
        _loggers.Dispose();
        Lifetime.Dispose();
        Folder.Dispose();
    }
}
