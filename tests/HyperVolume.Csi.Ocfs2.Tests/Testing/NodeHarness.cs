using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Devices;
using HyperVolume.Csi.FakeAgent;
using HyperVolume.Csi.Hosting;
using HyperVolume.Csi.Ocfs2.Configuration;
using HyperVolume.Csi.Ocfs2.O2cb;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Ocfs2.Staging;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Ocfs2.Tests.Testing;

/// <summary>One node's OCFS2 driver pieces over the fake agent model and fakes, with o2cb marked ready.</summary>
public sealed class NodeHarness : IDisposable
{
    private readonly string _pluginDir = Directory.CreateTempSubdirectory("ocfs2-node").FullName;

    public NodeHarness(FakeAgentModel model, Guid vmId, int number = 0, TimeProvider? time = null, string? kubeletDir = null)
    {
        Model = model;
        VmId = vmId;
        Time = time ?? TimeProvider.System;
        Agent = new ModelSharedAgent(model, vmId);
        Locator = new FakeLocator(model, vmId);
        Mounter = new FakeMounter();
        Operations = new FakeOperations(Mounter, Locator);
        Locks = new VolumeLocks(_pluginDir, Time);
        VolumeOperations = new VolumeOperations(Locks, Detached);
        Format = new ClaimedFormat(Agent, Inspector, Operations, Time, Log.For<ClaimedFormat>());
        var identity = new NodeIdentity($"vm-{number}", $"node-{number}", vmId, $"10.0.0.{number + 1}");
        var me = new SharedClusterNode(identity.Hostname, identity.NodeName, vmId, identity.Ip, number);
        Record = ClusterRecordRules.NewRecord(O2cbSeed.Default) with { Nodes = [me], NextNodeNumber = number + 1, HeartbeatRegionUuid = "0b9c6c1e-7c2a-4f55-9c1b-2d3e4f5a6b7c" };
        State.SetReady(Record, me, identity, TestIds.StorageId, "/dev/sdz");
        Stager = new Ocfs2Stager(Agent, State, null, Locator, Inspector, Mounter, Operations, Format, new FakeIdentityProbe(), VolumeOperations,
            DiskIdentityPolicy.Warn, new DeviceWaitOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)), Time, Events, Log.For<Ocfs2Stager>(),
            kubeletDir: kubeletDir ?? _pluginDir);
        Unstager = new Ocfs2Unstager(Agent, Locator, Inspector, Mounter, VolumeOperations, null, Time, Log.For<Ocfs2Unstager>());
        Expander = new Ocfs2Expander(Agent, State, Locator, Operations, Leases, null, VolumeOperations,
            new GrowTimings(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(2)), Time, Log.For<Ocfs2Expander>());
    }

    public FakeAgentModel Model { get; }

    public Guid VmId { get; }

    public TimeProvider Time { get; }

    public ModelSharedAgent Agent { get; }

    public FakeLocator Locator { get; }

    public FakeMounter Mounter { get; }

    public FakeOperations Operations { get; }

    public FakeInspector Inspector { get; } = new();

    public FakeEvents Events { get; } = new();

    public FakeLeases Leases { get; } = new();

    public DetachedOperations Detached { get; } = new();

    public VolumeLocks Locks { get; }

    public VolumeOperations VolumeOperations { get; }

    public ClaimedFormat Format { get; }

    public O2cbState State { get; } = new();

    public SharedClusterRecord Record { get; }

    public Ocfs2Stager Stager { get; }

    public Ocfs2Unstager Unstager { get; }

    public Ocfs2Expander Expander { get; }

    public static string IdOf(string name) => Ocfs2VolumeIds.Format(TestIds.StorageId, name);

    public string Staging(string name) => Path.Combine(_pluginDir, "staging", name);

    /// <summary>A publish target under the harness's kubelet dir (<c>&lt;kubeletDir&gt;/pods/…</c>).</summary>
    public string PodTarget(string name) => Path.Combine(_pluginDir, "pods", "uid-1", "volumes", "kubernetes.io~csi", name, "mount");

    public Task<CsiStatus> StageAsync(string name, global::Csi.V1.VolumeCapability? capability = null) =>
        Stager.StageAsync(new Ocfs2StageRequest(IdOf(name), Staging(name), capability ?? Capability()), CancellationToken.None);

    public static global::Csi.V1.VolumeCapability Capability(params string[] flags) =>
        Rules.CapabilityRulesTests.Mount(global::Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode.MultiNodeMultiWriter, "ocfs2", flags);

    public void Dispose() => Directory.Delete(_pluginDir, recursive: true);
}
