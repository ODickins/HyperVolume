using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Sockets;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

public class ConnectionSessionTests
{
    private static readonly Guid CallerVmId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    /// <summary>Reads scripted input, records output. Optionally never ends (to test idle timeout).</summary>
    private sealed class ScriptedDuplexStream(byte[] input, bool hangAtEnd) : Stream
    {
        private readonly MemoryStream _input = new(input);

        public MemoryStream Output { get; } = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _input.ReadAsync(buffer, cancellationToken);
            if (read == 0 && hangAtEnd)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return read;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            Output.WriteAsync(buffer, cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static ConnectionSession CreateSession(bool rootAvailable = true, ConnectionLimits? limits = null)
    {
        var root = new FakeRootState(@"C:\ClusterStorage\Volume1\hypervolume", rootAvailable);
        var folders = new PoolFolders(root, new PlainPoolFolderCreator(), new ListLogger<PoolFolders>());
        var handshake = new HandshakeHandler(root, new VolumeInventory(), folders, new HostIdentity(), TestCluster.Configured, new FakeHostSync());
        var hyperV = new FakeHyperVHost();
        var leases = new LeaseStore(root, Opt.Of(new LeasesOptions()), new HostIdentity(), TimeProvider.System, new ListLogger<LeaseStore>());
        var volumes = new VolumeRequestHandler(root, new VolumeInventory(), folders, hyperV, leases, new VolumeLocks(), new PoolLocks(), new PoolQuotaLock(new ListLogger<PoolQuotaLock>()), new VmLocks(),
            new PoolCapacity(new FakeDiskSpace(), Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(hyperV)), Opt.Of(new CapacityOptions()), TestCluster.Configured, TimeProvider.System, new ListLogger<VolumeRequestHandler>());
        var pools = new PoolRequestHandler(new CallerPools(new VolumeInventory(), root, folders), new PoolCapacity(new FakeDiskSpace(), Opt.Of(new CapacityOptions()), new VirtualDiskSizeCache(hyperV)),
            leases, new VirtualDiskSizeCache(hyperV), new CheckpointInspector(hyperV), TimeProvider.System, new ListLogger<PoolRequestHandler>());
        var dispatcher = new RequestDispatcher(handshake, volumes, pools, new ListLogger<RequestDispatcher>());
        return new ConnectionSession(dispatcher, limits ?? ConnectionLimits.Default, new ListLogger<ConnectionSession>());
    }

    private static async Task<List<JsonElement>> Converse(string input, ConnectionSession? session = null, bool hangAtEnd = false)
    {
        var stream = new ScriptedDuplexStream(Encoding.UTF8.GetBytes(input), hangAtEnd);

        await (session ?? CreateSession()).RunAsync(stream, new CallerContext(CallerVmId), CancellationToken.None);

        var text = Encoding.UTF8.GetString(stream.Output.ToArray());
        Assert.EndsWith("\n", text, StringComparison.Ordinal);
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();
    }

    [Fact]
    public async Task Handshake_ReturnsHostAndCallerDetails()
    {
        var response = Assert.Single(await Converse("{\"type\":\"handshake\"}\n"));

        Assert.Equal("handshake", response.GetProperty("type").GetString());
        Assert.Equal(ProtocolInfo.Version, response.GetProperty("protocolVersion").GetInt32());
        Assert.Equal(AgentInfo.Version, response.GetProperty("agentVersion").GetString());
        Assert.Equal(Environment.MachineName, response.GetProperty("hostName").GetString());
        Assert.False(string.IsNullOrEmpty(response.GetProperty("hostFqdn").GetString()));
        Assert.Equal(CallerVmId, response.GetProperty("callerVmId").GetGuid());
        Assert.False(response.TryGetProperty("vhdRoot", out _));
        Assert.False(response.GetProperty("inventoryReady").GetBoolean());
        Assert.Equal(JsonValueKind.Null, response.GetProperty("pool").ValueKind);
        Assert.True(response.GetProperty("vhdRootAvailable").GetBoolean());
        Assert.Equal(0, response.GetProperty("attachedDisks").GetArrayLength());
    }

    [Fact]
    public async Task Handshake_ReportsRootUnavailable()
    {
        var response = Assert.Single(await Converse("{\"type\":\"handshake\"}\n", CreateSession(rootAvailable: false)));

        Assert.False(response.GetProperty("vhdRootAvailable").GetBoolean());
    }

    [Fact]
    public async Task CallerVmId_ComesFromSocketNotFromMessage()
    {
        var response = Assert.Single(await Converse(
            "{\"type\":\"handshake\",\"callerVmId\":\"99999999-9999-9999-9999-999999999999\",\"vmId\":\"99999999-9999-9999-9999-999999999999\"}\n"));

        Assert.Equal(CallerVmId, response.GetProperty("callerVmId").GetGuid());
    }

    [Fact]
    public async Task UnknownType_GetsErrorAndConnectionStaysOpen()
    {
        var responses = await Converse("{\"type\":\"deleteEverything\"}\nnot json\n\n{\"type\":\"handshake\"}\n");

        Assert.Equal(3, responses.Count);
        Assert.Equal("unknownType", responses[0].GetProperty("code").GetString());
        Assert.Equal(ProtocolInfo.Version, responses[0].GetProperty("protocolVersion").GetInt32());
        Assert.Equal("invalidJson", responses[1].GetProperty("code").GetString());
        Assert.Equal("handshake", responses[2].GetProperty("type").GetString());
    }

    [Fact]
    public async Task OversizedMessage_GetsErrorThenClose()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromSeconds(30), MaxMessageBytes: 64));

        var responses = await Converse(new string('x', 200) + "\n{\"type\":\"handshake\"}\n", session);

        var only = Assert.Single(responses);
        Assert.Equal("messageTooLarge", only.GetProperty("code").GetString());
    }

    [Fact]
    public async Task IdleConnection_IsClosedAfterTimeout()
    {
        var session = CreateSession(limits: new ConnectionLimits(TimeSpan.FromMilliseconds(200), ProtocolInfo.MaxMessageBytes));

        var run = Converse("{\"type\":\"handshake\"}\n", session, hangAtEnd: true);

        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Single(await run);
    }

    [Fact]
    public async Task WindowsLineEndings_AreAccepted()
    {
        Assert.Single(await Converse("{\"type\":\"handshake\"}\r\n"));
    }
}
