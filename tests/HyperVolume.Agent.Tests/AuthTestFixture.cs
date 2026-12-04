using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Handlers;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Hosting;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Sockets;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// A whole request path (session → dispatcher → authoriser → handlers) over a real temp VHDX root with a marker, an
/// inventory under test control, a manual clock and captured logs.
/// </summary>
public sealed class AuthTestFixture : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly Dictionary<Guid, VmSnapshot> _vms = [];

    /// <param name="controlsTimers">
    /// The clock also drives timers (the key store's load timeout included), so a timeout fires only when a test
    /// advances the clock past it, never by real time.
    /// </param>
    /// <param name="logsTo">Every logger of the fixture also writes to this factory's loggers (the real service pipeline).</param>
    public AuthTestFixture(bool controlsTimers = false, Microsoft.Extensions.Logging.ILoggerFactory? logsTo = null)
    {
        if (logsTo is not null)
        {
            foreach (var logger in AllLoggers.Cast<IForwardingListLogger>())
            {
                logger.ForwardTo(logsTo);
            }
        }

        Clock = new ManualTimeProvider(ManualTimeProvider.AtDefaultStart().GetUtcNow()) { ControlsTimers = controlsTimers };
        Root = _temp.Path;
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        RootState = new FakeRootState(Root);
        Keys = new PoolKeyStore(Acl, KeysFolderCreator, Clock, KeyLog);
        Folders = new PoolFolders(RootState, new PlainPoolFolderCreator(), Keys, FoldersLog);
        Reads = new ScriptedInventory(Inventory);
        Authoriser = new RequestAuthoriser(Reads, RootState, Folders, Keys, Clock, AuthoriserLog);

        var hyperV = HyperV;
        var leases = new LeaseStore(RootState, Opt.Of(new LeasesOptions()), new HostIdentity(), Clock, LeasesLog);
        var sizes = new VirtualDiskSizeCache(hyperV);
        var capacity = new PoolCapacity(new FakeDiskSpace(), Opt.Of(new CapacityOptions()), sizes);
        var handshake = new HandshakeHandler(RootState, Reads, Folders, new HostIdentity(), TestCluster.Configured, new FakeHostSync());
        var volumes = new VolumeRequestHandler(RootState, Reads, Folders, hyperV, leases, new VolumeLocks(), new PoolLocks(), new PoolQuotaLock(QuotaLockLog),
            new LivePoolSettings(TestPools.Catalog(new PoolsOptions(), new ReconcilerOptions()), TestCluster.Configured, LiveSettingsLog), new VmLocks(),
            capacity, Opt.Of(new CapacityOptions()), TestCluster.Configured, Clock, VolumesLog);
        var pools = new PoolRequestHandler(new CallerPools(Reads, RootState, Folders), capacity, leases, sizes, new CheckpointInspector(hyperV), hyperV, Clock, PoolsLog);
        Dispatcher = new RequestDispatcher(Authoriser, handshake, volumes, pools, new ProtocolErrorLog(Clock), DispatcherLog);
    }

    public string Root { get; }

    public ManualTimeProvider Clock { get; }

    public FakeRootState RootState { get; }

    public FakeAclVerifier Acl { get; } = new();

    /// <summary>Creates <c>_keys</c> for the key store (records what it created).</summary>
    public PlainPoolFolderCreator KeysFolderCreator { get; } = new();

    /// <summary><c>&lt;Root&gt;\_keys</c>.</summary>
    public string KeysFolder => VolumeFiles.KeysFolderPath(Root);

    public FakeHyperVHost HyperV { get; } = new();

    public VolumeInventory Inventory { get; } = new();

    /// <summary>What the authoriser and handlers read: <see cref="Inventory"/>, unless a test scripts the next reads.</summary>
    public ScriptedInventory Reads { get; }

    public ListLogger<PoolKeyStore> KeyLog { get; } = new();

    public ListLogger<RequestAuthoriser> AuthoriserLog { get; } = new();

    public ListLogger<RequestDispatcher> DispatcherLog { get; } = new();

    public ListLogger<ConnectionSession> SessionLog { get; } = new();

    public ListLogger<ConnectionAdmission> AdmissionLog { get; } = new();

    public ListLogger<PoolFolders> FoldersLog { get; } = new();

    public ListLogger<LeaseStore> LeasesLog { get; } = new();

    public ListLogger<PoolQuotaLock> QuotaLockLog { get; } = new();

    public ListLogger<VolumeRequestHandler> VolumesLog { get; } = new();

    public ListLogger<PoolRequestHandler> PoolsLog { get; } = new();

    public ListLogger<HyperVSocketListener> ListenerLog { get; } = new();

    public ListLogger<LivePoolSettings> LiveSettingsLog { get; } = new();

    public PoolKeyStore Keys { get; }

    public PoolFolders Folders { get; }

    public RequestAuthoriser Authoriser { get; }

    public RequestDispatcher Dispatcher { get; }

    public static PoolInfo Pool(string name) => new(name, IsDefault: false, QuotaGB: null);

    public static PoolInfo DefaultPool => PoolInfo.Default(null);

    public string PoolPath(PoolInfo pool) => VolumeFiles.PoolPath(Root, pool.Name);

    /// <summary>Adds a running VM in <paramref name="pool"/> to the inventory and returns its ID.</summary>
    public Guid AddVm(string name, PoolInfo pool)
    {
        var id = Guid.NewGuid();
        AddVm(id, name, new PoolAssigned(pool, PoolSource.Tag));
        return id;
    }

    public void AddVm(Guid id, string name, PoolAssignment assignment)
    {
        _vms[id] = new VmSnapshot(id, name, VmState.Running, assignment, new ScsiSlotUsage(1, 0), VmCheckpoints.None);
        Inventory.Publish(new VolumeInventorySnapshot(Clock.GetUtcNow(), Root, [], new Dictionary<string, PoolUsage>(), new Dictionary<Guid, VmSnapshot>(_vms)));
    }

    /// <summary>The pool's current key, creating its folder and key file first if needed.</summary>
    public string KeyFor(PoolInfo pool)
    {
        Assert.IsType<PoolFolderReady>(Folders.Ensure(pool).Value);
        return TestKeys.KeyIn(PoolPath(pool));
    }

    /// <param name="timeProvider">The session's deadlines (default: real time; a <see cref="ManualTimeProvider"/> with <c>ControlsTimers</c> makes them deterministic).</param>
    public ConnectionSession Session(ConnectionLimits? limits = null, TimeProvider? timeProvider = null) =>
        new(Dispatcher, limits ?? ConnectionLimits.Default, timeProvider ?? TimeProvider.System, SessionLog);

    /// <summary>
    /// The real listener's admission and serving path (<see cref="HyperVSocketListener.Accept"/>) over this fixture's
    /// session, without a socket: tests hand it <see cref="FakeClient"/>s.
    /// </summary>
    internal (HyperVSocketListener Listener, ConnectionAdmission Admission) Listener(int maxConnectionsPerVm = AgentOptions.DefaultMaxConnectionsPerVm, ConnectionLimits? limits = null)
    {
        var options = new AgentOptions { MaxConnectionsPerVm = maxConnectionsPerVm };
        var admission = new ConnectionAdmission(options, limits ?? ConnectionLimits.Default, Clock, AdmissionLog);
        return (new HyperVSocketListener(options, Session(limits), admission, ListenerLog), admission);
    }

    /// <summary>
    /// Sends one line through the dispatcher (no session) and decodes the response. Every reply is checked against the
    /// disclosure rule (<see cref="WireDisclosure"/>).
    /// </summary>
    public async Task<AgentResponse> SendAsync(string json, Guid vmId) =>
        WireDisclosure.Check(await Dispatcher.DispatchAsync(Encoding.UTF8.GetBytes(json), new CallerContext(vmId), CancellationToken.None), Root);

    /// <summary>
    /// Every logger this fixture creates (all are <see cref="ListLogger{T}"/> properties; none is created inline), found
    /// by reflection so a logger added later can't be missed by the "never log a key" checks.
    /// </summary>
    public IReadOnlyList<object> AllLoggers =>
        [.. GetType().GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(ListLogger<>))
            .Select(p => p.GetValue(this)!)];

    /// <summary>All captured agent log messages, from every logger in <see cref="AllLoggers"/>.</summary>
    public IEnumerable<string> AllLogMessages =>
        AllLoggers.SelectMany(l => (IReadOnlyList<LogEntry>)l.GetType().GetProperty(nameof(ListLogger<object>.Entries))!.GetValue(l)!)
            .Select(e => e.Message);

    public static string WithKey(string type, string? key, string extra = "") =>
        key is null
            ? $$"""{"type":"{{type}}"{{extra}}}"""
            : $$"""{"type":"{{type}}","authKey":{{JsonSerializer.Serialize(key)}}{{extra}}}""";

    public void Dispose() => _temp.Dispose();
}

/// <summary>Serves queued snapshots first (one per read), then the real inventory: a reconcile landing between two reads.</summary>
public sealed class ScriptedInventory(IVolumeInventory inner) : IVolumeInventory
{
    public Queue<VolumeInventorySnapshot?> NextReads { get; } = new();

    public VolumeInventorySnapshot? Current => NextReads.TryDequeue(out var next) ? next : inner.Current;
}
