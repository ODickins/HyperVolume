extern alias driver;

using driver::HyperVolume.Csi.Agent;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using static HyperVolume.Csi.Tests.AgentHarness;

namespace HyperVolume.Csi.Tests;

/// <summary>The readiness loop and its handshake cache; node-mode-only wiring.</summary>
public sealed class AgentReadinessTests : IAsyncLifetime
{
    private AgentHarness _h = null!;
    private AgentHandshakeCache _cache = null!;
    private AgentReadinessLoop _loop = null!;

    public Task InitializeAsync()
    {
        _h = Start();
        _cache = new AgentHandshakeCache();
        _loop = new AgentReadinessLoop(_h.Client, _cache, _h.Options, _h.Clock, NullLogger<AgentReadinessLoop>.Instance);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _loop.StopAsync(CancellationToken.None);
        _loop.Dispose();
        await _h.DisposeAsync();
    }

    private async Task NextAttempt(long attempts)
    {
        await _h.Advance(_h.Options.ReadinessInterval);
        await Eventually(() => _loop.Attempts == attempts, $"readiness attempt {attempts}");
    }

    [LinuxFact]
    public async Task Loop_HandshakesAtStart_AndEvery30s_CachingTheHandshake()
    {
        _h.Model.AttachDirectly(_h.Model.AddVolume(PoolName, "pvc-1", 1 << 30), VmA);
        Assert.False(_cache.IsReady);

        await _loop.StartAsync(CancellationToken.None);
        await Eventually(() => _loop.Attempts == 1, "the first handshake");

        Assert.True(_cache.IsReady);
        var current = _cache.Current!;
        Assert.Equal(VmA, current.VmId);
        Assert.Equal(_h.Model.StorageId, current.StorageId);
        Assert.True(current.InventoryReady);
        Assert.Equal(60, current.MaxManagedVolumes);
        Assert.Equal(1, current.ManagedAttachedCount);
        Assert.Equal("pvc-1", Assert.Single(current.AttachedDisks).Name);
        Assert.Empty(current.Warnings);
        Assert.Equal(_h.Clock.GetUtcNow(), current.ReceivedAtUtc);

        _h.Model.Vms[VmA].HasCheckpoints = true;
        await NextAttempt(2);
        Assert.Equal(HandshakeWarningCode.HasCheckpoints, Assert.Single(_cache.Current!.Warnings).Code);
        Assert.Equal(_h.Clock.GetUtcNow(), _cache.Current!.ReceivedAtUtc);
    }

    [LinuxFact]
    public async Task Failures_MakeItNotReady_KeepingTheLastGoodHandshake_ThenItRecovers()
    {
        await _loop.StartAsync(CancellationToken.None);
        await Eventually(() => _loop.Attempts == 1, "the first handshake");
        var good = _cache.Current;

        // The agent goes away.
        _h.Transport.Fail = true;
        _h.Server.DropAllConnections();
        await NextAttempt(2);
        Assert.False(_cache.IsReady);
        Assert.Contains("connect", _cache.Readiness.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Same(good, _cache.Current);

        _h.Transport.Fail = false;
        await NextAttempt(3);
        Assert.True(_cache.IsReady);
        Assert.NotSame(good, _cache.Current);
    }

    [LinuxFact]
    public async Task InventoryNotReady_OrRootUnavailable_OrWrongKey_IsNotReady()
    {
        _h.Model.Vms[VmA].InventoryReady = false;
        await _loop.StartAsync(CancellationToken.None);
        await Eventually(() => _loop.Attempts == 1, "the first handshake");
        Assert.False(_cache.IsReady);
        Assert.Contains("notReady", _cache.Readiness.Reason, StringComparison.OrdinalIgnoreCase);

        _h.Model.Vms[VmA].InventoryReady = true;
        _h.Model.RootAvailable = false;
        await NextAttempt(2);
        Assert.Contains("VhdRootUnavailable", _cache.Readiness.Reason, StringComparison.Ordinal);

        _h.Model.RootAvailable = true;
        _h.Model.Pools[PoolName].Key = "rotated-key";
        await NextAttempt(3);
        Assert.Contains("hypervolume-auth", _cache.Readiness.Reason, StringComparison.Ordinal);
        Assert.Null(_cache.Current);
    }

    [LinuxFact]
    public void Cache_HandshakeWithoutStorageId_IsNotReady()
    {
        var handshake = new HandshakeResponse
        {
            AgentVersion = "1", HostName = "h", HostFqdn = "h", CallerVmId = VmA, VhdRootAvailable = true, InventoryReady = true,
            AttachedDisks = [], StorageId = null,
        };

        var readiness = _cache.Record(handshake, DateTimeOffset.UnixEpoch);

        Assert.False(readiness.IsReady);
        Assert.Contains("storage ID", readiness.Reason, StringComparison.Ordinal);
        Assert.NotNull(_cache.Current);
    }
}

/// <summary>Which services each mode registers.</summary>
public sealed class AgentWiringTests : IDisposable
{
    private readonly TempFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [LinuxFact]
    public async Task ResizerMode_RegistersNoAgentClient_KeyReaderOrReadinessLoop()
    {
        await using var driver = await RunningDriver.StartAsync(_folder, "resizer", "--key-file", _folder.File("never-read"));
        var services = driver.App.Services;

        Assert.Null(services.GetService<IAgentClient>());
        Assert.Null(services.GetService<AgentConnectionPool>());
        Assert.Null(services.GetService<AgentKeyReader>());
        Assert.Null(services.GetService<IAgentTransport>());
        Assert.Null(services.GetService<AgentHandshakeCache>());
        Assert.DoesNotContain(services.GetServices<IHostedService>(), s => s is AgentReadinessLoop);
    }

    [LinuxFact]
    public async Task NodeMode_ReachesTheAgent_AndBecomesReady()
    {
        var model = new FakeAgentModel(TimeProvider.System);
        model.AddPool(PoolName, Key);
        model.AddVm(VmA, "node-a", PoolName);
        await using var agent = new FakeAgentServer(model, TimeProvider.System, _folder.Path);
        var socket = agent.Listen(VmA);
        var keyFile = _folder.File("authKey");
        await File.WriteAllTextAsync(keyFile, Key + "\n");

        await using var driver = await RunningDriver.StartAsync(
            _folder, "node", services => services.AddSingleton<IAgentTransport>(new UnixSocketAgentTransport(socket)), "--key-file", keyFile);
        var cache = driver.App.Services.GetRequiredService<AgentHandshakeCache>();

        await Eventually(() => cache.IsReady, "the readiness loop's first handshake");
        Assert.Equal(VmA, cache.Current!.VmId);
        Assert.IsType<VsockAgentTransport>(driver.App.Services.GetServices<IAgentTransport>().First());
        Assert.Contains(driver.App.Services.GetServices<IHostedService>(), s => s is AgentReadinessLoop);
    }
}
