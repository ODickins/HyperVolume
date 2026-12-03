extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Provisioning;
using driver::HyperVolume.Csi.Rules;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Tests.Staging;
using Microsoft.Extensions.Logging;
using V1 = driver::Csi.V1;

namespace HyperVolume.Csi.Tests.Provisioning;

/// <summary>
/// <see cref="VolumeProvisioner"/> against the fake agent (real client and pool, VM A, the harness's manual clock), with
/// its own handshake cache filled by <see cref="RefreshHandshake"/>. <see cref="ForVmB"/> gives a second "node" (own
/// pool, cache and provisioner on VM B's socket) for the distributed delete.
/// </summary>
public sealed class ProvisioningHarness : IAsyncDisposable
{
    private readonly ILoggerFactory _loggers;
    private readonly List<IAsyncDisposable> _extra = [];

    private ProvisioningHarness()
    {
        Agent = AgentHarness.Start();
        _loggers = LoggerFactory.Create(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        Provisioner = new VolumeProvisioner(Agent.Client, Cache, _loggers.CreateLogger<VolumeProvisioner>());
    }

    public AgentHarness Agent { get; }

    public FakeAgentModel Model => Agent.Model;

    public AgentHandshakeCache Cache { get; } = new();

    public VolumeProvisioner Provisioner { get; }

    public CapturingLoggerProvider Logs { get; } = new();

    public string StorageId => Model.StorageId!.Value.ToString("D");

    public static async Task<ProvisioningHarness> StartAsync(bool ready = true)
    {
        var harness = new ProvisioningHarness();
        if (ready)
        {
            await harness.RefreshHandshake();
        }

        return harness;
    }

    public async Task RefreshHandshake() => Cache.Record(await Agent.Client.HandshakeAsync(), DateTimeOffset.UtcNow);

    /// <summary>A second node on VM B: its own client, pool, handshake cache and provisioner.</summary>
    public async Task<VolumeProvisioner> ForVmB()
    {
        var (_, pool, client) = Agent.ClientFor(new UnixSocketAgentTransport(Agent.SocketB));
        _extra.Add(pool);
        var cache = new AgentHandshakeCache();
        cache.Record(await client.HandshakeAsync(), DateTimeOffset.UtcNow);
        return new VolumeProvisioner(client, cache, _loggers.CreateLogger<VolumeProvisioner>());
    }

    public string VolumeId(string name) => $"{StorageId}/{name}";

    public FakeVolume AddVolume(string name, long size = 1L << 30) => Model.AddVolume(AgentHarness.PoolName, name, size);

    public FakeVolume? Volume(string name) => Model.Volume(AgentHarness.PoolName, name);

    public int Requests(string type) => Agent.Received(type).Count;

    public static V1.VolumeCapability Capability(
        V1.VolumeCapability.Types.AccessMode.Types.Mode mode = V1.VolumeCapability.Types.AccessMode.Types.Mode.SingleNodeWriter,
        string fsType = "xfs",
        params string[] flags) => NodePublisherTests.Capability(mode, fsType, flags);

    public static CreateRequest Request(
        string name = "pvc-a",
        long required = 0,
        long limit = 0,
        IReadOnlyCollection<V1.VolumeCapability>? capabilities = null,
        IReadOnlyCollection<string>? parameters = null,
        IReadOnlyCollection<string>? mutableParameters = null,
        bool contentSource = false,
        V1.TopologyRequirement? topology = null) =>
        new(name, required, limit, capabilities ?? [Capability()], parameters ?? [], mutableParameters ?? [], contentSource, topology);

    public Task<CreateVolumeResult> Create(CreateRequest request) => Provisioner.CreateAsync(request, CancellationToken.None);

    public static CsiStatus StatusOf(CreateVolumeResult result) => result.Value switch
    {
        CsiStatus status => status,
        ProvisionedVolume => CsiStatus.Ok,
        _ => throw new InvalidOperationException(),
    };

    public static ProvisionedVolume Provisioned(CreateVolumeResult result) =>
        result.Value as ProvisionedVolume ?? throw new Xunit.Sdk.XunitException($"Expected a volume, got {StatusOf(result)}.");

    public async ValueTask DisposeAsync()
    {
        foreach (var extra in _extra)
        {
            await extra.DisposeAsync();
        }

        await Agent.DisposeAsync();
        _loggers.Dispose();
    }
}
