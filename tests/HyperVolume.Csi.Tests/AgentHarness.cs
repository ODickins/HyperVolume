extern alias driver;

using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Csi.Tests;

/// <summary>
/// A fake agent on Unix sockets (one per VM) and a real <see cref="AgentClient"/> + <see cref="AgentConnectionPool"/>
/// connected to VM A's socket, all on one <see cref="ManualTimeProvider"/>. Time only moves when a test calls
/// <see cref="Advance"/>; async work then completes in real time, so tests wait for what they expect with
/// <see cref="Eventually"/>.
/// </summary>
public sealed class AgentHarness : IAsyncDisposable
{
    public const string PoolName = "team-a";
    public const string Key = "k3y-6f1d0c2a9b8e4d7f5a3c";

    public static readonly Guid VmA = Guid.Parse("9fb76e3e-96b6-475b-b29f-fc92db5d87a1");
    public static readonly Guid VmB = Guid.Parse("2c0f6a3d-1e5b-4d8a-9c7f-3b6e1a2d4f58");
    public static readonly Guid RefusedVm = Guid.Parse("7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");

    private readonly ILoggerFactory _loggers;

    private AgentHarness(Func<AgentClientOptions, AgentClientOptions>? configure)
    {
        Clock = ManualTimeProvider.AtDefaultStart();
        Model = new FakeAgentModel(Clock);
        Model.AddPool(PoolName, Key);
        Model.AddPool("team-b", "other-pool-key");
        Model.AddVm(VmA, "node-a", PoolName);
        Model.AddVm(VmB, "node-b", PoolName);
        Model.AddVm(RefusedVm, "stray", null).Refusal = PoolRefusalReason.NoPool;
        Server = new FakeAgentServer(Model, Clock, Folder.Path);
        SocketA = Server.Listen(VmA);
        SocketB = Server.Listen(VmB);
        SocketRefused = Server.Listen(RefusedVm);

        KeyFile = Folder.File("authKey");
        File.WriteAllText(KeyFile, Key + "\n");

        Options = (configure ?? (o => o))(new AgentClientOptions { ResendJitter = TimeSpan.Zero, Random = () => 1.0 });
        _loggers = LoggerFactory.Create(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Transport = new CountingTransport(new UnixSocketAgentTransport(SocketA));
        (Keys, Pool, Client) = ClientFor(Transport);
    }

    public TempFolder Folder { get; } = new();

    public ManualTimeProvider Clock { get; }

    public FakeAgentModel Model { get; }

    public FakeAgentServer Server { get; }

    public string SocketA { get; }

    public string SocketB { get; }

    public string SocketRefused { get; }

    public string KeyFile { get; }

    public AgentClientOptions Options { get; }

    public CapturingLoggerProvider Logs { get; } = new();

    public CountingTransport Transport { get; }

    public AgentKeyReader Keys { get; }

    public AgentConnectionPool Pool { get; }

    public AgentClient Client { get; }

    public static AgentHarness Start(Func<AgentClientOptions, AgentClientOptions>? configure = null) => new(configure);

    /// <summary>Another client (own pool and key reader) for <paramref name="transport"/>, e.g. VM B's socket.</summary>
    public (AgentKeyReader Keys, AgentConnectionPool Pool, AgentClient Client) ClientFor(IAgentTransport transport)
    {
        var keys = new AgentKeyReader(KeyFile, Clock, Options.InvalidKeyRetryInterval);
        var pool = new AgentConnectionPool(transport, keys, Options, Clock, _loggers.CreateLogger<AgentConnectionPool>());
        return (keys, pool, new AgentClient(pool, Options));
    }

    /// <summary>Requests the fake received of <paramref name="type"/> (all when null).</summary>
    public IReadOnlyList<FakeRequestRecord> Received(string? type = null) =>
        [.. Server.Requests.Where(r => type is null || r.Type == type)];

    /// <summary>Moves the shared clock (fires due timers in order) and gives the async work it starts a moment.</summary>
    public async Task Advance(TimeSpan by)
    {
        Clock.Advance(by);
        await Task.Delay(30);
    }

    /// <summary>Advances in <paramref name="step"/>s, waiting for the pool to settle after each, up to <paramref name="total"/>.</summary>
    public async Task AdvanceInSteps(TimeSpan total, TimeSpan step)
    {
        for (var done = TimeSpan.Zero; done < total; done += step)
        {
            await Advance(step < total - done ? step : total - done);
            await Eventually(() => Pool.Status is { Busy: 0, Opening: false }, "the pool to settle");
        }
    }

    /// <remarks>The default cap is generous for a busy CI runner; the wait ends as soon as the condition holds.</remarks>
    public static async Task Eventually(Func<bool> condition, string what, int timeoutMs = 30_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new Xunit.Sdk.XunitException($"Timed out waiting for {what}.");
            }

            await Task.Delay(5);
        }
    }

    /// <summary>Waits for <paramref name="task"/>, failing the test instead of hanging.</summary>
    public static async Task<T> Within<T>(Task<T> task, int timeoutMs = 30_000) => await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));

    public async ValueTask DisposeAsync()
    {
        await Pool.DisposeAsync();
        await Server.DisposeAsync();
        _loggers.Dispose();
        Folder.Dispose();
    }
}

/// <summary>Counts connect attempts and can make them fail without touching the agent.</summary>
public sealed class CountingTransport(IAgentTransport inner) : IAgentTransport
{
    private int _attempts;

    public int Attempts => Volatile.Read(ref _attempts);

    public bool Fail { get; set; }

    public string Description => inner.Description;

    public Task<AgentConnectResult> ConnectAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _attempts);
        return Fail ? Task.FromResult<AgentConnectResult>(new AgentConnectFailed("connect refused (test)")) : inner.ConnectAsync(cancellationToken);
    }
}
