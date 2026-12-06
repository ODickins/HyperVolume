using System.Globalization;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Agent;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.Hosting;
using HyperVolume.Csi.Ocfs2.Kubernetes;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.O2cb;

/// <summary>The o2cb manager's timings (tests shrink them).</summary>
public sealed record O2cbTimings(
    TimeSpan PollInterval,
    TimeSpan LeaseInterval,
    TimeSpan BarrierGap,
    TimeSpan NodeStatusCache,
    TimeSpan SizePollInterval,
    TimeSpan NodeLockWait,
    DeviceWaitOptions DeviceWait)
{
    public static O2cbTimings Default { get; } = new(
        TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60),
        TimeSpan.FromSeconds(130), DeviceWaitOptions.Default);
}

/// <summary>
/// The o2cb manager's shared state: readiness (pre-flight and bring-up succeeded once in this process), the record as
/// applied, this node's entry and the heartbeat device. Read by NodeGetInfo, CreateVolume, NodeStage, Grow and /readyz.
/// </summary>
public sealed class O2cbState
{
    private readonly Lock _gate = new();
    private bool _ready;
    private bool _everReady;
    private string _reason = "The OCFS2 driver hasn't brought up o2cb yet.";

    public event Action? Changed;

    public bool IsReady
    {
        get
        {
            lock (_gate)
            {
                return _ready;
            }
        }
    }

    /// <summary>Bring-up succeeded at least once in this process (NodeGetInfo's condition).</summary>
    public bool EverReady
    {
        get
        {
            lock (_gate)
            {
                return _everReady;
            }
        }
    }

    public string Reason
    {
        get
        {
            lock (_gate)
            {
                return _reason;
            }
        }
    }

    public SharedClusterRecord? Record { get; private set; }

    /// <summary>
    /// The cluster record's name, set as soon as the record was read or created in this process (before adopt, and
    /// whether or not bring-up got ready): the only cluster the shutdown leave may tear down.
    /// </summary>
    public string? KnownClusterName { get; private set; }

    public void SetKnownClusterName(string clusterName)
    {
        lock (_gate)
        {
            KnownClusterName = clusterName;
        }
    }

    public SharedClusterNode? Me { get; private set; }

    public NodeIdentity? Identity { get; private set; }

    public string? StorageId { get; private set; }

    public string? HeartbeatDevice { get; private set; }

    public bool HeartbeatAttached { get; private set; }

    /// <summary>The record generation this node applied (published in its Lease).</summary>
    public long AppliedGeneration { get; private set; }

    /// <summary>The generation of the put that registered this node (the join barrier's requirement).</summary>
    public long RegisteredAtGeneration { get; set; }

    public DateTimeOffset? OwnSlotAdvancingSince { get; set; }

    public void SetReady(SharedClusterRecord record, SharedClusterNode me, NodeIdentity identity, string storageId, string? heartbeatDevice)
    {
        lock (_gate)
        {
            Record = record;
            Me = me;
            Identity = identity;
            StorageId = storageId;
            HeartbeatDevice = heartbeatDevice;
            HeartbeatAttached = true;
            AppliedGeneration = record.Generation;
            _ready = true;
            _everReady = true;
            _reason = "Ready.";
        }

        Changed?.Invoke();
    }

    public void Applied(SharedClusterRecord record)
    {
        lock (_gate)
        {
            Record = record;
            AppliedGeneration = record.Generation;
        }
    }

    public void SetHeartbeatAttached(bool attached, string? device = null)
    {
        lock (_gate)
        {
            HeartbeatAttached = attached;
            HeartbeatDevice = device ?? HeartbeatDevice;
        }
    }

    public void SetContext(NodeIdentity? identity, string? storageId)
    {
        lock (_gate)
        {
            Identity = identity ?? Identity;
            StorageId = storageId ?? StorageId;
        }
    }

    public void SetNotReady(string reason)
    {
        lock (_gate)
        {
            _ready = false;
            _reason = reason;
        }

        Changed?.Invoke();
    }
}

/// <summary>
/// The o2cb manager (plan 07 D11) in the node-mode process: takes the node-wide lock, then brings up (or adopts) the
/// kernel cluster, registers this node in the cluster record, creates/attaches the heartbeat volume, passes the join
/// barrier and starts the heartbeat; afterwards polls the record every 5 s (node additions applied online), renews the
/// per-node Lease every 10 s and rescans OCFS2 devices whose size grew elsewhere. Every configfs, unit and heartbeat-disk
/// change happens under the node lock.
/// </summary>
public sealed class O2cbManager(
    Ocfs2Options options,
    AgentHandshakeCache handshakes,
    ISharedAgentClient agent,
    IConfigfs configfs,
    INodeHost host,
    IOcfs2Operations operations,
    ClaimedFormat claimedFormat,
    IBlockDeviceLocator locator,
    INodeLeases leases,
    IOcfs2Events events,
    O2cbState state,
    Ocfs2Metrics metrics,
    O2cbTimings timings,
    TimeProvider time,
    ILogger<O2cbManager> logger) : BackgroundService, INodeSizeReporter
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _sizeOverrides = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private SharedNodeStatusResponse? _status;
    private long _statusAt;
    private bool _seedWarned;

    public NodeLock? NodeLock { get; private set; }

    /// <summary>Takes the node-wide lock if this process doesn't hold it yet (waits up to the lock wait).</summary>
    internal async Task<bool> TakeNodeLockAsync(CancellationToken cancellationToken)
    {
        NodeLock ??= await O2cb.NodeLock.AcquireAsync(options.NodeLockPath, timings.NodeLockWait, time, logger, cancellationToken).ConfigureAwait(false);
        return NodeLock is not null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (NodeLock is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TakeNodeLockAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (NodeLock is null)
            {
                state.SetNotReady($"another OCFS2 driver on this node still holds {options.NodeLockPath}");
            }
        }

        var nextLease = time.GetTimestamp();
        var nextSizePoll = time.GetTimestamp();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!state.IsReady)
                {
                    await TryBringUpAsync(stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await SteadyAsync(stoppingToken).ConfigureAwait(false);
                }

                if (time.GetTimestamp() >= nextLease)
                {
                    await PublishLeaseAsync(stoppingToken).ConfigureAwait(false);
                    nextLease = time.GetTimestamp() + (long)(timings.LeaseInterval.TotalSeconds * time.TimestampFrequency);
                }

                if (state.IsReady && time.GetTimestamp() >= nextSizePoll)
                {
                    await PollSizesAsync(stoppingToken).ConfigureAwait(false);
                    nextSizePoll = time.GetTimestamp() + (long)(timings.SizePollInterval.TotalSeconds * time.TimestampFrequency);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "The o2cb manager's cycle failed unexpectedly: {Error}", e.Message);
            }

            try
            {
                await Task.Delay(timings.PollInterval, time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One bring-up attempt; updates <see cref="O2cbState"/> and raises an event on a new reason.</summary>
    public async Task<string?> TryBringUpAsync(CancellationToken cancellationToken)
    {
        var reason = await BringUpAsync(cancellationToken).ConfigureAwait(false);
        if (reason is null)
        {
            metrics.SetReady(true);
            logger.LogInformation("OCFS2 is ready on this node: cluster {Cluster}, node number {Number}", state.Record?.ClusterName, state.Me?.Number);
            events.Report(Ocfs2EventReasons.Ready, $"OCFS2 is ready on this node (cluster {state.Record?.ClusterName}, node number {state.Me?.Number})", warning: false);
            return null;
        }

        metrics.SetReady(false);
        if (reason != state.Reason)
        {
            logger.LogWarning("OCFS2 isn't ready on this node: {Reason}", reason);
            events.Report(Ocfs2EventReasons.NotReady, "OCFS2 isn't ready on this node: " + reason);
        }

        state.SetNotReady(reason);
        return reason;
    }

    /// <summary>The bring-up (plan 07 D11, Bring-up); null when ready, else why not. Idempotent.</summary>
    internal async Task<string?> BringUpAsync(CancellationToken ct)
    {
        if (handshakes.Current is not { StorageId: { } storageGuid, InventoryReady: true } handshake || !handshakes.IsReady)
        {
            return "the agent isn't ready: " + handshakes.Readiness.Reason;
        }

        if (string.IsNullOrEmpty(options.NodeName))
        {
            return "the Kubernetes node name isn't known (NODE_NAME)";
        }

        var storageId = storageGuid.ToString("D");

        // 1. Pre-flight first: a VM that fails it never takes a node number.
        switch ((await NodeStatusAsync(storageId, force: !state.EverReady, ct).ConfigureAwait(false)).Value)
        {
            case SharedNodeStatusResponse status:
                var problems = PreflightRules.Check(status);
                if (problems.Count > 0)
                {
                    var text = string.Join("; ", problems);
                    events.Report(Ocfs2EventReasons.Preflight, "OCFS2 pre-flight failed: " + text);
                    return "pre-flight: " + text;
                }

                break;
            case SharedFailure failure:
                return "the agent's node status isn't available: " + Ocfs2ErrorMapping.Describe(failure);
        }

        // 2. Host modules, configfs, dlmfs.
        if ((await host.EnsureModulesAsync(ct).ConfigureAwait(false)).Value is HostStepFailed modules)
        {
            return modules.Reason;
        }

        if ((await host.EnsureFilesystemsAsync(ct).ConfigureAwait(false)).Value is HostStepFailed filesystems)
        {
            return filesystems.Reason;
        }

        // 3. Identity.
        string ip;
        switch (NodeIdentityRules.ChooseIp(options.NetworkCidr, host.Addresses(), options.HostIp).Value)
        {
            case IpChosen chosen:
                ip = chosen.Ip;
                break;
            case IpRefused refused:
                return refused.Reason;
            default:
                throw new InvalidOperationException();
        }

        var me = new NodeIdentity(host.Hostname, options.NodeName, handshake.VmId, ip);
        state.SetContext(me, storageId);
        if (ClusterRecordRules.NameProblem(me) is { } nameProblem)
        {
            // Checked before the record is read or created: the agent would refuse the put (clusterRecordChangeRefused).
            events.Report(Ocfs2EventReasons.Registration, "OCFS2 registration refused: " + nameProblem);
            return nameProblem;
        }

        // 4. The record (created from Helm's values if absent).
        var record = await ReadOrCreateRecordAsync(storageId, ct).ConfigureAwait(false);
        if (record.Value is string recordProblem)
        {
            return recordProblem;
        }

        var current = (SharedClusterRecord)record.Value!;
        state.SetKnownClusterName(current.ClusterName);
        if (!_seedWarned && ClusterRecordRules.SeedDifferences(current, options.Seed) is { Count: > 0 } differences)
        {
            _seedWarned = true;
            events.Report(Ocfs2EventReasons.RecordSeed,
                "The OCFS2 cluster record's fixed values differ from the Helm values (the record wins; change them with the offline reset): " + string.Join("; ", differences));
        }

        // 5. configfs: adopt, rebuild a stale cluster, or refuse.
        switch (AdoptRules.Decide(configfs.Read(), current, me).Value)
        {
            case ClusterNotAdoptable notAdoptable:
                return notAdoptable.Reason;
            case StaleCluster stale:
                logger.LogWarning("OCFS2 cluster {Cluster} is registered in configfs with no active heartbeat region (a leave stopped halfway): rebuilding it", stale.Cluster.Name);
                foreach (var path in LeaveRules.TeardownOrder(stale.Cluster))
                {
                    if (configfs.Rmdir(path).Value is ConfigfsFailed failed)
                    {
                        return $"the stale cluster can't be torn down: {failed.Reason}";
                    }
                }

                break;
            case AdoptCluster adopt:
                return await AdoptAsync(adopt, current, me, storageId, ct).ConfigureAwait(false);
        }

        // 6. Register (no heartbeat yet).
        SharedClusterNode? entry = null;
        for (var attempt = 0; attempt < 5 && entry is null; attempt++)
        {
            switch (ClusterRecordRules.Register(current, me, options.Seed).Value)
            {
                case AlreadyRegistered already:
                    entry = already.Entry;
                    if (state.RegisteredAtGeneration == 0)
                    {
                        state.RegisteredAtGeneration = current.Generation;
                    }

                    break;
                case PutRecord put:
                    logger.LogInformation("Cluster record: {Why}", put.Why);
                    switch ((await PutAsync(put.Record, put.ExpectedGeneration, storageId, ct).ConfigureAwait(false)).Value)
                    {
                        case SharedClusterRecord stored:
                            current = stored;
                            state.RegisteredAtGeneration = stored.Generation;
                            break;
                        case string problem:
                            return problem;
                    }

                    break;
                case RebindRequired rebind:
                    if (await CheckRebindAsync(rebind, current, storageId, ct).ConfigureAwait(false) is { } rebindProblem)
                    {
                        return rebindProblem;
                    }

                    switch ((await PutAsync(rebind.Record, rebind.ExpectedGeneration, storageId, ct).ConfigureAwait(false)).Value)
                    {
                        case SharedClusterRecord stored:
                            current = stored;
                            state.RegisteredAtGeneration = stored.Generation;
                            break;
                        case string problem:
                            var text = $"re-binding record entry {rebind.Entry.Hostname} (#{rebind.Entry.Number}) to this VM was refused ({problem}): an administrator approves it on a Hyper-V host with HyperVolume.Agent.exe shared ocfs2-rebind --hostname {rebind.Entry.Hostname} --confirm";
                            events.Report(Ocfs2EventReasons.Registration, text);
                            return text;
                    }

                    break;
                case RecordRegistrationRefused refused:
                    events.Report(Ocfs2EventReasons.Registration, "OCFS2 registration refused: " + refused.Reason);
                    return refused.Reason;
                case CreateRecord:
                    return "the cluster record vanished during registration";
            }
        }

        if (entry is null)
        {
            return "the cluster record kept changing during registration; retrying";
        }

        metrics.SetNodeNumber(entry.Number);
        if (ClusterRecordRules.NumbersRunningOut(current))
        {
            events.Report(Ocfs2EventReasons.NumbersRunningOut,
                $"{current.NextNodeNumber} of 255 o2cb node numbers are used; reclaim them with the offline reset (runbook §OCFS2)");
        }

        // 7. The heartbeat volume (the first node creates and formats it under the D7 claim).
        string heartbeatDevice;
        switch ((await EnsureHeartbeatAsync(current, storageId, ct).ConfigureAwait(false)).Value)
        {
            case HeartbeatReady ready:
                heartbeatDevice = ready.Device;
                current = ready.Record;
                break;
            case string problem:
                return problem;
            default:
                throw new InvalidOperationException();
        }

        // 8. cluster.conf + register-cluster (global heartbeat), then the record's timeouts.
        if ((await host.RegisterClusterAsync(current.ClusterName, Ocfs2Commands.RenderClusterConf(current), ct).ConfigureAwait(false)).Value is HostStepFailed register)
        {
            return register.Reason;
        }

        if (WriteTimeouts(current) is { } timeoutProblem)
        {
            return timeoutProblem;
        }

        // 9. The shutdown unit, before any data mount can exist.
        if ((await host.InstallShutdownUnitAsync(current.ClusterName, ct).ConfigureAwait(false)).Value is HostStepFailed unit)
        {
            return unit.Reason;
        }

        // 10. The join barrier.
        if (await BarrierAsync(heartbeatDevice, entry, current, ct).ConfigureAwait(false) is { } barrier)
        {
            return barrier;
        }

        // 11. Start the heartbeat.
        if ((await host.StartHeartbeatAsync(current.ClusterName, ct).ConfigureAwait(false)).Value is HostStepFailed start)
        {
            return start.Reason;
        }

        // 12. Nodes that registered while this one passed the barrier (both saw no live heartbeat): add them to our kernel
        // before reporting ready, so two near-simultaneous joiners still know each other.
        if ((await ReadRecordAsync(storageId, ct).ConfigureAwait(false)) is not { } latest)
        {
            return "the cluster record can't be read again after starting the heartbeat (to add nodes that registered meanwhile); retrying";
        }

        if (ApplyAdditions(latest, MissingFromConfigfs(latest), me.Hostname) is { } lateProblem)
        {
            return lateProblem;
        }

        if (latest.Generation != current.Generation)
        {
            await host.WriteClusterConfAsync(Ocfs2Commands.RenderClusterConf(latest), ct).ConfigureAwait(false);
            current = latest;
        }

        state.SetReady(current, entry, me, storageId, heartbeatDevice);
        metrics.SetAppliedGeneration(current.Generation);
        await PublishLeaseAsync(ct).ConfigureAwait(false);
        return null;
    }

    private async Task<string?> AdoptAsync(AdoptCluster adopt, SharedClusterRecord record, NodeIdentity me, string storageId, CancellationToken ct)
    {
        var entry = ClusterRecordRules.Me(record, me)!;
        if (ApplyAdditions(record, adopt.Additions, me.Hostname) is { } problem)
        {
            return problem;
        }

        await host.WriteClusterConfAsync(Ocfs2Commands.RenderClusterConf(record), ct).ConfigureAwait(false);
        string? device = null;
        if ((await AttachHeartbeatAsync(record, storageId, ct).ConfigureAwait(false)).Value is HeartbeatReady ready)
        {
            device = ready.Device;
        }

        if ((await host.InstallShutdownUnitAsync(record.ClusterName, ct).ConfigureAwait(false)).Value is HostStepFailed unit)
        {
            return unit.Reason;
        }

        logger.LogInformation("Adopted the running OCFS2 cluster {Cluster} as node {Number} ({Additions} addition(s) applied)", record.ClusterName, entry.Number, adopt.Additions.Count);
        metrics.SetNodeNumber(entry.Number);
        state.SetReady(record, entry, me, storageId, device);
        metrics.SetAppliedGeneration(record.Generation);
        await PublishLeaseAsync(ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Adds record entries to the live configfs cluster (online node addition, global heartbeat only), in the order the
    /// kernel requires (as libo2cb writes them): <c>ipv4_port</c>, <c>ipv4_address</c>, then <c>num</c> (o2nm refuses
    /// <c>num</c> with EINVAL until the address and port are set), then <c>local</c> for this node only. Every write is
    /// checked; on a failure the half-made node directory is removed again, so a retry starts clean. o2nm accepts each of
    /// <c>ipv4_port</c>, <c>ipv4_address</c> and <c>num</c> once (EBUSY on a second write), so a node directory left
    /// half-made (no <c>num</c> yet, but the port or address set: a crash, or a failed cleanup) is removed and made again
    /// before writing. A complete directory (its <c>num</c> set) that disagrees with the record is never touched online:
    /// not ready, with an event.
    /// </summary>
    internal string? ApplyAdditions(SharedClusterRecord record, IReadOnlyList<SharedClusterNode> additions, string? localHostname = null)
    {
        IReadOnlyList<ConfigfsNode> live = additions.Count == 0 ? [] : configfs.Read().Clusters.FirstOrDefault(c => c.Name == record.ClusterName)?.Nodes ?? [];
        foreach (var node in additions)
        {
            var dir = $"cluster/{record.ClusterName}/node/{node.Hostname}";
            var existing = live.FirstOrDefault(n => n.Name == node.Hostname);
            var state = existing is null ? NodeDirState.HalfMade : ConfigfsNodeRules.Classify(existing, node, record.Port);
            if (state == NodeDirState.Unreadable)
            {
                return $"configfs node {dir}'s attributes can't be read: can't tell whether it is half-made; left alone, retrying";
            }

            if (state is NodeDirState.Complete or NodeDirState.Conflict)
            {
                var text = $"configfs has node {node.Hostname} as number {existing!.Number} ({existing.Ip}:{existing.Port}), but the cluster record has it as number {node.Number} ({node.Ip}:{record.Port}): a live node entry is never changed online (offline reset, runbook §OCFS2)";
                events.Report(Ocfs2EventReasons.NotReady, "OCFS2 isn't ready on this node: " + text);
                return text;
            }

            if (existing is not null && ConfigfsNodeRules.HasAnyAttribute(existing))
            {
                if (configfs.Rmdir(dir).Value is ConfigfsFailed stale)
                {
                    return $"node {node.Hostname} (#{node.Number}) can't be added to the running cluster: its half-made {dir} can't be removed first: {stale.Reason}";
                }

                logger.LogInformation("Removed the half-made OCFS2 node directory {Directory} before adding the node again", dir);
            }
            var steps = new List<(string Path, string? Value)>
            {
                (dir, null),
                ($"{dir}/ipv4_port", record.Port.ToString(CultureInfo.InvariantCulture)),
                ($"{dir}/ipv4_address", node.Ip),
                ($"{dir}/num", node.Number.ToString(CultureInfo.InvariantCulture)),
            };
            if (localHostname is not null && node.Hostname == localHostname)
            {
                steps.Add(($"{dir}/local", "1"));
            }

            foreach (var (path, value) in steps)
            {
                var result = value is null ? configfs.Mkdir(path) : configfs.Write(path, value);
                if (result.Value is ConfigfsFailed failed)
                {
                    var cleanup = configfs.Rmdir(dir).Value is ConfigfsFailed rmdirFailed ? $"; removing the half-made {dir} failed too: {rmdirFailed.Reason}" : "";
                    return $"node {node.Hostname} (#{node.Number}) can't be added to the running cluster: {failed.Reason}{cleanup}";
                }
            }

            logger.LogInformation("Added OCFS2 node {Hostname} (#{Number}, {Ip}) to the running cluster", node.Hostname, node.Number, node.Ip);
        }

        return null;
    }

    /// <summary>Record entries missing from the live configfs cluster (a node dir with no readable number counts as missing: it is finished).</summary>
    internal IReadOnlyList<SharedClusterNode> MissingFromConfigfs(SharedClusterRecord record)
    {
        var cluster = configfs.Read().Clusters.FirstOrDefault(c => c.Name == record.ClusterName);
        var known = cluster?.Nodes.Where(n => ConfigfsNodeRules.Classify(n, record.Nodes.FirstOrDefault(r => r.Hostname == n.Name), record.Port) == NodeDirState.Complete)
            .Select(n => n.Number).ToHashSet() ?? [];
        return record.Nodes.Where(n => !known.Contains(n.Number)).OrderBy(n => n.Number).ToList();
    }

    /// <summary>
    /// The record's timeouts into configfs. o2nm refuses an idle timeout at or below the keepalive delay, so when the idle
    /// timeout grows it is written first, and when it shrinks the keepalive delay is written first: the pair never passes
    /// through an invalid state, whichever way the values move from the current ones.
    /// </summary>
    internal string? WriteTimeouts(SharedClusterRecord record)
    {
        var dir = $"cluster/{record.ClusterName}";
        var currentIdle = configfs.Read().Clusters.FirstOrDefault(c => c.Name == record.ClusterName)?.Timeouts?.IdleTimeoutMs;
        var idleFirst = currentIdle is null || record.IdleTimeoutMs >= currentIdle;
        var idle = ($"{dir}/idle_timeout_ms", record.IdleTimeoutMs);
        var keepalive = ($"{dir}/keepalive_delay_ms", record.KeepaliveDelayMs);
        foreach (var (path, value) in new (string, int)[]
        {
            idleFirst ? idle : keepalive,
            idleFirst ? keepalive : idle,
            ($"{dir}/reconnect_delay_ms", record.ReconnectDelayMs),
            ($"{dir}/heartbeat/dead_threshold", record.DeadThreshold),
        })
        {
            if (configfs.Write(path, value.ToString(CultureInfo.InvariantCulture)).Value is ConfigfsFailed failed)
            {
                return $"the record's timeouts can't be applied: {failed.Reason}";
            }
        }

        return configfs.Write($"{dir}/fence_method", "reset").Value is ConfigfsFailed fence ? $"fence_method can't be set: {fence.Reason}" : null;
    }

    private async Task<string?> BarrierAsync(string heartbeatDevice, SharedClusterNode entry, SharedClusterRecord record, CancellationToken ct)
    {
        var first = await operations.HeartbeatAsync(heartbeatDevice, ct).ConfigureAwait(false);
        await Task.Delay(timings.BarrierGap, time, ct).ConfigureAwait(false);
        var second = await operations.HeartbeatAsync(heartbeatDevice, ct).ConfigureAwait(false);
        if (first is null || second is null)
        {
            return "the heartbeat region can't be read (debugfs.ocfs2 -R hb)";
        }

        if ((await leases.ListAsync(ct).ConfigureAwait(false)).Value is not LeasesRead read)
        {
            return "the OCFS2 nodes' Leases can't be read (join barrier)";
        }

        switch (JoinBarrierRules.Decide(first, second, entry.Number, record, state.RegisteredAtGeneration, read.ByNodeName, state.OwnSlotAdvancingSince, time.GetUtcNow()).Value)
        {
            case BarrierProceed:
                state.OwnSlotAdvancingSince = null;
                return null;
            case BarrierWait wait:
                state.OwnSlotAdvancingSince = wait.OwnSlotAdvancingSince;
                return "join barrier: " + wait.Reason;
            case BarrierRefused refused:
                events.Report(Ocfs2EventReasons.Barrier, "OCFS2 join refused: " + refused.Reason);
                return "join barrier: " + refused.Reason;
            default:
                throw new InvalidOperationException();
        }
    }

    private async Task<string?> CheckRebindAsync(RebindRequired rebind, SharedClusterRecord record, string storageId, CancellationToken ct)
    {
        if ((await AttachHeartbeatAsync(record, storageId, ct).ConfigureAwait(false)).Value is not HeartbeatReady ready)
        {
            return $"re-binding entry {rebind.Entry.Hostname} needs the heartbeat volume to check slot {rebind.Entry.Number}, and it can't be attached";
        }

        var first = await operations.HeartbeatAsync(ready.Device, ct).ConfigureAwait(false);
        await Task.Delay(timings.BarrierGap, time, ct).ConfigureAwait(false);
        var second = await operations.HeartbeatAsync(ready.Device, ct).ConfigureAwait(false);
        if (first is null || second is null)
        {
            return "the heartbeat region can't be read to check the re-bind";
        }

        var number = rebind.Entry.Number;
        var advancing = second.Sequences.TryGetValue(number, out var after) && (!first.Sequences.TryGetValue(number, out var before) || before != after);
        if (advancing)
        {
            var text = $"node number {number} ({rebind.Entry.Hostname}) is still heartbeating: a live node (a clone?) uses this hostname; not re-binding";
            events.Report(Ocfs2EventReasons.Registration, text);
            return text;
        }

        return null;
    }

    private sealed record HeartbeatReady(string Device, SharedClusterRecord Record);

    private union HeartbeatResult(HeartbeatReady, string);

    private async Task<HeartbeatResult> EnsureHeartbeatAsync(SharedClusterRecord record, string storageId, CancellationToken ct)
    {
        if (record.HeartbeatRegionUuid is null)
        {
            var created = await agent.CreateAsync(SharedVolumeRef.Heartbeat, Ocfs2CreateRules.HeartbeatSizeBytes, 1, storageId, ct).ConfigureAwait(false);
            if (!Ocfs2ErrorMapping.TryGet(created, out _, out var createFailure))
            {
                return "the heartbeat volume can't be created: " + Ocfs2ErrorMapping.Describe(createFailure);
            }
        }

        return await AttachHeartbeatAsync(record, storageId, ct).ConfigureAwait(false);
    }

    private async Task<HeartbeatResult> AttachHeartbeatAsync(SharedClusterRecord record, string storageId, CancellationToken ct)
    {
        var attach = await agent.AttachAsync(SharedVolumeRef.Heartbeat, storageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(attach, out var attached, out var failure))
        {
            return "the heartbeat volume can't be attached: " + Ocfs2ErrorMapping.Describe(failure);
        }

        state.SetHeartbeatAttached(true);
        var located = await locator.WaitForDeviceAsync(attached.ControllerVmbusId, attached.ControllerLocation, timings.DeviceWait, time, ct).ConfigureAwait(false);
        if (located.Value is not BlockDevice device)
        {
            return $"the heartbeat volume's disk (LUN {attached.ControllerLocation}) wasn't found: {(located.Value as DeviceNotLocated)?.Reason}";
        }

        var uuid = attached.FsUuid;
        if (!attached.Formatted)
        {
            if (attached.Claim is not { Ours: true } claim)
            {
                return "another node is formatting the heartbeat volume; waiting";
            }

            var size = locator.ReadSize(device).Value is DeviceSize s ? s.Bytes : attached.VirtualSizeBytes;
            switch ((await claimedFormat.RunAsync(SharedVolumeRef.Heartbeat, storageId, claim, device.DevicePath, size, 1, record.ClusterName, ct).ConfigureAwait(false)).Value)
            {
                case FormatSucceeded formatted:
                    uuid = formatted.Uuid;
                    break;
                case FormatStageFailed failed:
                    return $"the heartbeat volume can't be formatted ({failed.Exit}): {failed.Reason}";
            }
        }

        if (record.HeartbeatRegionUuid is null)
        {
            if (uuid is null)
            {
                return "the heartbeat volume is formatted but its UUID isn't known";
            }

            // The UUID goes from volume.json's fsUuid into the record (a crash between 'done' and this put recovers here).
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var changed = ClusterRecordRules.NextGeneration(record, record with { HeartbeatRegionUuid = uuid });
                switch ((await PutAsync(changed, record.Generation, storageId, ct).ConfigureAwait(false)).Value)
                {
                    case SharedClusterRecord stored:
                        return new HeartbeatReady(device.DevicePath, stored);
                    case string:
                        if ((await ReadRecordAsync(storageId, ct).ConfigureAwait(false)) is { } reread)
                        {
                            record = reread;
                            if (record.HeartbeatRegionUuid is not null)
                            {
                                return ClaimUuids.Same(record.HeartbeatRegionUuid, uuid)
                                    ? new HeartbeatReady(device.DevicePath, record)
                                    : $"the record's heartbeat UUID {record.HeartbeatRegionUuid} isn't the heartbeat volume's {uuid}";
                            }
                        }

                        break;
                }
            }

            return "the heartbeat UUID couldn't be recorded";
        }

        if (uuid is not null && !ClaimUuids.Same(uuid, record.HeartbeatRegionUuid))
        {
            return $"the heartbeat volume's UUID {uuid} isn't the record's {record.HeartbeatRegionUuid}";
        }

        state.SetHeartbeatAttached(true, device.DevicePath);
        return new HeartbeatReady(device.DevicePath, record);
    }

    private union RecordRead(SharedClusterRecord, string);

    private async Task<RecordRead> ReadOrCreateRecordAsync(string storageId, CancellationToken ct)
    {
        var read = await agent.GetClusterRecordAsync(storageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(read, out var reply, out var failure))
        {
            return "the cluster record can't be read: " + Ocfs2ErrorMapping.Describe(failure);
        }

        if (reply.Record is { } existing)
        {
            return existing;
        }

        var created = await PutAsync(ClusterRecordRules.NewRecord(options.Seed), 0, storageId, ct).ConfigureAwait(false);
        if (created.Value is SharedClusterRecord stored)
        {
            logger.LogInformation("Created the OCFS2 cluster record for cluster {Cluster}", stored.ClusterName);
            return stored;
        }

        // Another node created it first: read theirs.
        return (await ReadRecordAsync(storageId, ct).ConfigureAwait(false)) is { } theirs ? theirs : (string)created.Value!;
    }

    internal async Task<SharedClusterRecord?> ReadRecordAsync(string storageId, CancellationToken ct)
    {
        var read = await agent.GetClusterRecordAsync(storageId, ct).ConfigureAwait(false);
        return Ocfs2ErrorMapping.TryGet(read, out var reply, out _) ? reply.Record : null;
    }

    private async Task<RecordRead> PutAsync(SharedClusterRecord record, long expectedGeneration, string storageId, CancellationToken ct)
    {
        var put = await agent.PutClusterRecordAsync(record, expectedGeneration, storageId, ct).ConfigureAwait(false);
        if (Ocfs2ErrorMapping.TryGet(put, out var reply, out var failure))
        {
            return reply.Record is { } stored ? stored : "the agent stored the record but returned none";
        }

        return Ocfs2ErrorMapping.Describe(failure);
    }

    /// <summary>The steady state: poll the record (apply additions, refuse changes to live entries), rescan grown devices.</summary>
    internal async Task SteadyAsync(CancellationToken ct)
    {
        if (state.StorageId is not { } storageId || state.Record is not { } applied || state.Me is not { } me)
        {
            return;
        }

        var record = await ReadRecordAsync(storageId, ct).ConfigureAwait(false);
        if (record is not null && record.Generation != applied.Generation)
        {
            var mine = record.Nodes.FirstOrDefault(n => n.Number == me.Number);
            if (mine is null || mine.Hostname != me.Hostname || mine.Ip != me.Ip)
            {
                await TryNotReady("this node's entry in the cluster record was changed or removed: entries never change online (offline reset)").ConfigureAwait(false);
                return;
            }

            if (record.DeadThreshold != applied.DeadThreshold || record.IdleTimeoutMs != applied.IdleTimeoutMs
                || record.KeepaliveDelayMs != applied.KeepaliveDelayMs || record.ReconnectDelayMs != applied.ReconnectDelayMs || record.Port != applied.Port)
            {
                await TryNotReady("the cluster record's timeouts or port changed while this node is live: only the offline reset changes them").ConfigureAwait(false);
                return;
            }

            if (ApplyAdditions(record, MissingFromConfigfs(record), me.Hostname) is { } problem)
            {
                // Not ready (and the event): this node doesn't know every peer, so its Lease mustn't claim the new generation.
                await TryNotReady(problem).ConfigureAwait(false);
                return;
            }

            await host.WriteClusterConfAsync(Ocfs2Commands.RenderClusterConf(record), ct).ConfigureAwait(false);
            state.Applied(record);
            metrics.SetAppliedGeneration(record.Generation);
            await PublishLeaseAsync(ct).ConfigureAwait(false);
        }

        if (configfs.Read().Clusters.All(c => c.Name != applied.ClusterName))
        {
            await TryNotReady($"cluster {applied.ClusterName} is no longer registered in configfs (left by hand?); bringing it up again").ConfigureAwait(false);
            return;
        }

        await RescanFromPeersAsync(ct).ConfigureAwait(false);
    }

    private Task TryNotReady(string reason)
    {
        metrics.SetReady(false);
        events.Report(Ocfs2EventReasons.NotReady, "OCFS2 isn't ready on this node: " + reason);
        state.SetNotReady(reason);
        return Task.CompletedTask;
    }

    /// <summary>The caller VM's settings and shared disks (cached 60 s; pre-flight, sizes, orphan check).</summary>
    public async Task<NodeStatusResult> NodeStatusAsync(string storageId, bool force, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!force && _status is { } cached && time.GetElapsedTime(_statusAt) < timings.NodeStatusCache)
            {
                return cached;
            }
        }

        var result = await agent.GetNodeStatusAsync(storageId, ct).ConfigureAwait(false);
        if (!Ocfs2ErrorMapping.TryGet(result, out var status, out var failure))
        {
            return failure;
        }

        lock (_gate)
        {
            _status = status;
            _statusAt = time.GetTimestamp();
        }

        state.SetHeartbeatAttached(status.SharedDisks.Any(d => d.Kind == SharedVolumeKind.O2hb));
        return status;
    }

    /// <summary>The sizes this node sees for its attached OCFS2 data disks (the Lease's <c>sizes</c>).</summary>
    public async Task<IReadOnlyDictionary<string, long>> SizesAsync(CancellationToken ct)
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        if (state.StorageId is { } storageId && (await NodeStatusAsync(storageId, force: false, ct).ConfigureAwait(false)).Value is SharedNodeStatusResponse status)
        {
            // Grow's own sizes only while the disk is still attached here.
            var attached = status.SharedDisks.Where(d => d.Name is not null).Select(d => d.Name!).ToHashSet(StringComparer.Ordinal);
            lock (_gate)
            {
                foreach (var gone in _sizeOverrides.Keys.Where(k => !attached.Contains(k)).ToList())
                {
                    _sizeOverrides.Remove(gone);
                }
            }

            foreach (var disk in status.SharedDisks.Where(d => d.Kind is null or SharedVolumeKind.Ocfs2 && d.Name is not null && d.ControllerVmbusId is not null))
            {
                if (locator.Locate(disk.ControllerVmbusId!.Value, disk.ControllerLocation).Value is BlockDevice device && locator.ReadSize(device).Value is DeviceSize size)
                {
                    sizes[disk.Name!] = size.Bytes;
                }
            }
        }

        lock (_gate)
        {
            foreach (var (name, bytes) in _sizeOverrides)
            {
                sizes[name] = Math.Max(bytes, sizes.GetValueOrDefault(name));
            }
        }

        return sizes;
    }

    /// <summary>Publishes this node's Lease now (after Grow's rescan: its own size must show before tunefs).</summary>
    public async Task ReportSizeAsync(string volume, long bytes, CancellationToken ct)
    {
        lock (_gate)
        {
            _sizeOverrides[volume] = bytes;
            _status = null;
        }

        await PublishLeaseAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Forgets Grow's size for <paramref name="volume"/> (after it was unstaged here).</summary>
    public void ForgetSize(string volume)
    {
        lock (_gate)
        {
            _sizeOverrides.Remove(volume);
        }
    }

    /// <summary>Drops the cached node status (after a stage or unstage changed the attached disks).</summary>
    public void InvalidateNodeStatus()
    {
        lock (_gate)
        {
            _status = null;
        }
    }

    /// <summary>
    /// Publishes this node's Lease. Serialised (the manager's loop, Grow and NodeStage can all call it), with the sizes
    /// and state read inside the gate, so an older snapshot can never overwrite a newer one.
    /// </summary>
    public async Task PublishLeaseAsync(CancellationToken ct)
    {
        await _publishGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.Identity is not { } identity)
            {
                return;
            }

            var sizes = await SizesAsync(ct).ConfigureAwait(false);
            var published = await leases.PublishAsync(new NodeLeaseState(identity.NodeName, identity.VmId, state.AppliedGeneration, state.IsReady, sizes), ct).ConfigureAwait(false);
            if (published.Value is LeaseApiFailure failure)
            {
                logger.LogDebug("This node's OCFS2 Lease couldn't be published: {Reason}", failure.Reason);
            }
        }
        finally
        {
            _publishGate.Release();
        }
    }

    /// <summary>A peer reports a larger size for a volume attached here: rescan that device (idempotent).</summary>
    private async Task RescanFromPeersAsync(CancellationToken ct)
    {
        if ((await leases.ListAsync(ct).ConfigureAwait(false)).Value is not LeasesRead read || state.StorageId is not { } storageId)
        {
            return;
        }

        if ((await NodeStatusAsync(storageId, force: false, ct).ConfigureAwait(false)).Value is not SharedNodeStatusResponse status)
        {
            return;
        }

        foreach (var disk in status.SharedDisks.Where(d => d.Name is not null && d.ControllerVmbusId is not null))
        {
            var largest = read.ByNodeName.Values.Select(l => l.Sizes.GetValueOrDefault(disk.Name!)).DefaultIfEmpty(0).Max();
            RescanIfSmaller(disk, largest);
        }
    }

    /// <summary>The 60 s fallback: <c>getSharedVolumeSize</c> (volume.json only) for every attached OCFS2 disk.</summary>
    private async Task PollSizesAsync(CancellationToken ct)
    {
        if (state.StorageId is not { } storageId || (await NodeStatusAsync(storageId, force: true, ct).ConfigureAwait(false)).Value is not SharedNodeStatusResponse status)
        {
            return;
        }

        foreach (var disk in status.SharedDisks.Where(d => d.Name is not null && d.ControllerVmbusId is not null))
        {
            if (Ocfs2ErrorMapping.TryGet(await agent.GetSizeAsync(disk.Name!, storageId, ct).ConfigureAwait(false), out var size, out _))
            {
                RescanIfSmaller(disk, size.SizeBytes);
            }
        }
    }

    private void RescanIfSmaller(SharedNodeDisk disk, long expected)
    {
        if (expected <= 0 || locator.Locate(disk.ControllerVmbusId!.Value, disk.ControllerLocation).Value is not BlockDevice device)
        {
            return;
        }

        if (locator.ReadSize(device).Value is DeviceSize size && size.Bytes < expected)
        {
            logger.LogInformation("OCFS2 volume {Volume} is {Bytes} bytes here, {Expected} elsewhere: rescanning {Device}", disk.Name, size.Bytes, expected, device.DevicePath);
            locator.RescanDevice(device);
        }
    }
}

public union NodeStatusResult(SharedNodeStatusResponse, SharedFailure);

/// <summary>What NodeStage, NodeUnstage and NodeExpand tell the o2cb manager about this node's disks.</summary>
public interface INodeSizeReporter
{
    /// <summary>Drops the cached node status (after a stage or unstage changed the attached disks).</summary>
    void InvalidateNodeStatus();

    /// <summary>Publishes this node's size for <paramref name="volume"/> in its Lease now (Grow's own entry).</summary>
    Task ReportSizeAsync(string volume, long bytes, CancellationToken ct);

    /// <summary>Forgets that size (the volume was unstaged here).</summary>
    void ForgetSize(string volume);
}

/// <summary>
/// The leave on every SIGTERM (plan 07 D11a), after the CSI server and the detached operations have drained (a lifecycle
/// service's <c>StoppedAsync</c> runs after every hosted service stopped). Decided without the Kubernetes API.
/// </summary>
public sealed class LeaveOnShutdown(O2cbManager manager, O2cbState state, ClusterLeaver leaver, DetachedOperations detached, ILogger<LeaveOnShutdown> logger)
    : IHostedLifecycleService
{
    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await detached.WhenIdleAsync(cancellationToken).ConfigureAwait(false);
            if (manager.NodeLock is null)
            {
                logger.LogInformation("Not leaving the OCFS2 cluster: this process never held the node lock");
                return;
            }

            state.SetNotReady("the OCFS2 driver is shutting down");
            // The record's cluster name, never the Helm seed's (the record wins after its first creation), and never "the
            // single cluster in configfs": with the record never read in this process, the cluster there may be foreign.
            var outcome = await leaver.LeaveAsync(state.Record?.ClusterName ?? state.KnownClusterName, state.StorageId, cancellationToken, singleClusterFallback: false).ConfigureAwait(false);
            logger.LogInformation("Shutdown leave: {Outcome}", outcome.Value switch
            {
                LeftCluster left => "left (" + left.Detail + ")",
                StayedInCluster stayed => "stayed (" + stayed.Reason + ")",
                LeaveRefused refused => "refused (" + refused.Reason + ")",
                _ => "?",
            });
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The shutdown leave ran out of time; the kernel cluster keeps running and the next OCFS2 driver adopts it");
        }
        finally
        {
            manager.NodeLock?.Dispose();
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
