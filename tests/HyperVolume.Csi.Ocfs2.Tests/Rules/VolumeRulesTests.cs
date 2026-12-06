using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Agent;
using HyperVolume.Csi.Ocfs2.Rules;
using HyperVolume.Csi.Rules;
using HyperVolume.Protocol;
using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Ocfs2.Tests.Rules;

public class VolumeIdTests
{
    private const string Storage = "5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11";

    [LinuxFact]
    public void Format_And_Parse_RoundTrip()
    {
        var id = Ocfs2VolumeIds.Format(Storage, "pvc-1");
        Assert.Equal($"{Storage}/ocfs2/pvc-1", id);
        var parsed = Assert.IsType<Ocfs2VolumeId>(Ocfs2VolumeIds.Parse(id).Value);
        Assert.Equal(("pvc-1", Storage), (parsed.Name, parsed.StorageId));
    }

    [LinuxFact]
    public void TheExistingDriversParse_RejectsTheOcfs2Shape() =>
        Assert.IsType<MalformedVolumeId>(VolumeIds.Parse(Ocfs2VolumeIds.Format(Storage, "pvc-1")).Value);

    [LinuxTheory]
    [InlineData("")]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/pvc-1")] // the existing driver's shape
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/xfs/pvc-1")]
    [InlineData("5D0C4A5E-0F4B-4C7A-9B1E-2F6A8E3D7C11/ocfs2/pvc-1")]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/ocfs2/PVC")]
    [InlineData("5d0c4a5e-0f4b-4c7a-9b1e-2f6a8e3d7c11/ocfs2/a/b")]
    public void Parse_RefusesOtherShapes(string id) => Assert.IsType<MalformedVolumeId>(Ocfs2VolumeIds.Parse(id).Value);

    [LinuxFact]
    public void Names_AreAtMost85Chars_ElseHashed()
    {
        var max = new string('a', 85);
        Assert.Equal(max, Ocfs2VolumeIds.AgentNameFor(max));
        var hashed = Ocfs2VolumeIds.AgentNameFor(new string('a', 86));
        Assert.StartsWith("v-", hashed);
        Assert.Equal(34, hashed.Length);
        Assert.Equal(128, Ocfs2VolumeIds.Format(Storage, max).Length);
        Assert.IsType<Ocfs2VolumeId>(Ocfs2VolumeIds.Parse(Ocfs2VolumeIds.Format(Storage, max)).Value);
    }
}

public class CapabilityRulesTests
{
    public static VolumeCapability Mount(AccessMode mode, string fs = "ocfs2", params string[] flags)
    {
        var capability = new VolumeCapability
        {
            Mount = new VolumeCapability.Types.MountVolume { FsType = fs },
            AccessMode = new VolumeCapability.Types.AccessMode { Mode = mode },
        };
        capability.Mount.MountFlags.Add(flags);
        return capability;
    }

    [LinuxTheory]
    [InlineData(AccessMode.MultiNodeMultiWriter, "ocfs2", true)]
    [InlineData(AccessMode.SingleNodeWriter, "ocfs2", true)]
    [InlineData(AccessMode.SingleNodeMultiWriter, "", true)] // empty fstype = ocfs2
    [InlineData(AccessMode.SingleNodeSingleWriter, "ocfs2", false)] // RWOP refused on purpose
    [InlineData(AccessMode.MultiNodeReaderOnly, "ocfs2", false)] // ROX: out of scope
    [InlineData(AccessMode.MultiNodeSingleWriter, "ocfs2", false)]
    [InlineData(AccessMode.MultiNodeMultiWriter, "xfs", false)]
    public void Capability_Table(AccessMode mode, string fs, bool ok)
    {
        var result = Ocfs2CapabilityRules.Check(Mount(mode, fs)).Value;
        if (ok)
        {
            Assert.IsType<Ocfs2Capability>(result);
        }
        else
        {
            Assert.Equal(StatusCode.InvalidArgument, Assert.IsType<CsiStatus>(result).Code);
        }
    }

    [LinuxFact]
    public void ReadWriteOncePod_SaysToUseAnXfsOrExt4Class() =>
        Assert.Contains("xfs or ext4", Assert.IsType<CsiStatus>(Ocfs2CapabilityRules.Check(Mount(AccessMode.SingleNodeSingleWriter)).Value).Message);

    [LinuxFact]
    public void Block_IsRefused() => Assert.IsType<CsiStatus>(Ocfs2CapabilityRules.Check(new VolumeCapability
    {
        Block = new VolumeCapability.Types.BlockVolume(),
        AccessMode = new VolumeCapability.Types.AccessMode { Mode = AccessMode.MultiNodeMultiWriter },
    }).Value);

    [LinuxTheory]
    [InlineData(new[] { "noatime" }, true)]
    [InlineData(new[] { "noatime,nodiratime" }, true)]
    [InlineData(new[] { "relatime" }, true)]
    [InlineData(new[] { "noatime", "relatime" }, false)]
    [InlineData(new[] { "discard" }, false)]
    [InlineData(new[] { "errors=panic" }, false)] // pinned by the driver
    [InlineData(new[] { "heartbeat=local" }, false)]
    public void MountFlags_Table(string[] flags, bool ok) =>
        Assert.Equal(ok, Ocfs2CapabilityRules.CheckMountFlags(flags).Value is Ocfs2MountFlags);

    [LinuxFact]
    public void MountOptions_PinErrorsAndGlobalHeartbeat() =>
        Assert.Equal("noatime,errors=remount-ro,heartbeat=global", Ocfs2CapabilityRules.MountOptionString(["noatime"]));
}

public class CreateRulesTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    [LinuxTheory]
    [InlineData(0, 0, 8, 1 * GiB)]                       // default 1 GiB (8 × 64 MiB + 256 MiB = 768 MiB < 1 GiB)
    [InlineData(0, 0, 32, (32 * 64 + 256) * MiB)]        // 32 slots need 2304 MiB
    [InlineData(5 * GiB, 0, 8, 5 * GiB)]
    [InlineData(100 * MiB, 0, 8, 1 * GiB)]               // raised to the minimum
    [InlineData(GiB + 1, 0, 8, GiB + MiB)]               // whole MiB
    [InlineData(16L * 1024 * GiB, 0, 8, 16L * 1024 * GiB)] // 16 TiB is the most
    public void Size_Table(long required, long limit, int slots, long expected) =>
        Assert.Equal(expected, Assert.IsType<SizeChosen>(Ocfs2CreateRules.ChooseSize(required, limit, slots).Value).Bytes);

    [LinuxTheory]
    [InlineData(16L * 1024 * GiB + MiB, 0, 8)]  // over 16 TiB
    [InlineData(0, 512 * MiB, 8)]               // the minimum is over the limit
    public void Size_OutOfRange(long required, long limit, int slots) =>
        Assert.Equal(StatusCode.OutOfRange, Assert.IsType<CsiStatus>(Ocfs2CreateRules.ChooseSize(required, limit, slots).Value).Code);

    [LinuxTheory]
    [InlineData(null, 8)]
    [InlineData("2", 2)]
    [InlineData("32", 32)]
    public void Slots_Table(string? value, int expected)
    {
        var parameters = value is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [Ocfs2Driver.SlotsParameter] = value };
        Assert.Equal(expected, Assert.IsType<SlotsChosen>(Ocfs2CreateRules.Slots(parameters).Value).Slots);
    }

    [LinuxTheory]
    [InlineData("1")]
    [InlineData("33")]
    [InlineData("eight")]
    public void Slots_OutOfRange_IsInvalidArgument(string value) =>
        Assert.Equal(StatusCode.InvalidArgument, Assert.IsType<CsiStatus>(Ocfs2CreateRules.Slots(new Dictionary<string, string> { [Ocfs2Driver.SlotsParameter] = value }).Value).Code);

    [LinuxFact]
    public void UnknownParameters_AreRefused() =>
        Assert.IsType<CsiStatus>(Ocfs2CreateRules.Slots(new Dictionary<string, string> { ["blocksize"] = "4k" }).Value);

    [LinuxFact]
    public void Topology_NoRequirement_IsLocal() => Assert.True(Ocfs2CreateRules.CheckTopology(null, TestIds.StorageId).IsOk);

    [LinuxFact]
    public void Topology_OtherStorage_IsResourceExhausted()
    {
        var requirement = new TopologyRequirement();
        requirement.Preferred.Add(Segment(("ocfs2.hypervolume.io/storage", "other"), ("ocfs2.hypervolume.io/enabled", "true")));
        Assert.Equal(StatusCode.ResourceExhausted, Ocfs2CreateRules.CheckTopology(requirement, TestIds.StorageId).Code);
    }

    [LinuxFact]
    public void Topology_OurStorage_WithTheEnabledKey_IsLocal()
    {
        var requirement = new TopologyRequirement();
        requirement.Requisite.Add(Segment(("ocfs2.hypervolume.io/storage", TestIds.StorageId), ("ocfs2.hypervolume.io/enabled", "true")));
        Assert.True(Ocfs2CreateRules.CheckTopology(requirement, TestIds.StorageId).IsOk);
    }

    [LinuxFact]
    public void Topology_TheExistingDriversKey_DoesNotCount()
    {
        var requirement = new TopologyRequirement();
        requirement.Requisite.Add(Segment(("csi.hypervolume.io/storage", TestIds.StorageId)));
        Assert.False(Ocfs2CreateRules.CheckTopology(requirement, TestIds.StorageId).IsOk);
    }

    [LinuxTheory]
    [InlineData(2 * GiB, 0, true)]
    [InlineData(16L * 1024 * GiB + 1, 0, false)]
    [InlineData(0, 0, false)]
    public void ExpandSize_Table(long required, long limit, bool ok) =>
        Assert.Equal(ok, Ocfs2CreateRules.ChooseExpandSize(required, limit).Value is SizeChosen);

    private static Topology Segment(params (string Key, string Value)[] pairs)
    {
        var topology = new Topology();
        foreach (var (key, value) in pairs)
        {
            topology.Segments[key] = value;
        }

        return topology;
    }
}

public class NodeInfoRulesTests
{
    [LinuxTheory]
    //          configured free  hbAttached expected noFree  why
    [InlineData(8, 60, false, 8, false)]   // configured wins
    [InlineData(8, 5, false, 4, false)]    // one slot kept for the heartbeat disk
    [InlineData(8, 5, true, 5, false)]     // heartbeat already attached
    [InlineData(8, 1, false, 1, true)]     // 0 usable: report 1 + event (0 means unlimited)
    [InlineData(8, 0, true, 1, true)]
    [InlineData(8, null, false, 8, false)] // free slots unknown
    public void MaxVolumes_Table(int configured, int? free, bool heartbeat, long expected, bool noFree)
    {
        Assert.Equal(expected, Ocfs2NodeInfoRules.MaxVolumes(configured, free, heartbeat, out var none));
        Assert.Equal(noFree, none);
    }
}

public class ErrorMappingTests
{
    public static TheoryData<ErrorCode, StatusCode> NodeStageTable => new()
    {
        { ErrorCode.NotFound, StatusCode.NotFound },               // may be final
        { ErrorCode.VolumeInUse, StatusCode.FailedPrecondition },  // may be final
        { ErrorCode.NoFreeSlot, StatusCode.ResourceExhausted },
        { ErrorCode.NotReady, StatusCode.Unavailable },
        { ErrorCode.LeaseConflict, StatusCode.Aborted },
        { ErrorCode.StorageIdMismatch, StatusCode.Aborted },
        { ErrorCode.VmHasCheckpoints, StatusCode.Aborted },
        { ErrorCode.InternalError, StatusCode.Aborted },
    };

    [LinuxTheory]
    [MemberData(nameof(NodeStageTable))]
    public void NodeStage_FinalCodeRule(ErrorCode code, StatusCode expected) =>
        Assert.Equal(expected, Ocfs2ErrorMapping.CodeFor(new AgentError(code, "x"), Ocfs2Rpc.NodeStage));

    [LinuxTheory]
    [InlineData(Ocfs2Rpc.CreateVolume, StatusCode.FailedPrecondition)]
    [InlineData(Ocfs2Rpc.DeleteVolume, StatusCode.FailedPrecondition)]
    [InlineData(Ocfs2Rpc.ValidateVolumeCapabilities, StatusCode.FailedPrecondition)]
    [InlineData(Ocfs2Rpc.NodeStage, StatusCode.Aborted)]
    [InlineData(Ocfs2Rpc.NodeUnstage, StatusCode.Aborted)]
    public void SharedRefused_PerRpc(Ocfs2Rpc rpc, StatusCode expected) =>
        Assert.Equal(expected, Ocfs2ErrorMapping.CodeFor(new SharedRefusedResponse { Reason = SharedRefusalReason.VmCriticalErrorPause, Message = "m" }, rpc));

    [LinuxFact]
    public void EveryNodeStageFinalCode_IsNotFoundOrFailedPrecondition()
    {
        foreach (var code in Enum.GetValues<ErrorCode>())
        {
            var status = Ocfs2ErrorMapping.CodeFor(new AgentError(code, "x"), Ocfs2Rpc.NodeStage);
            if (CsiStatus.IsFinalInKubelet(status))
            {
                Assert.True(code is ErrorCode.NotFound or ErrorCode.VolumeInUse, $"{code} → {status}");
            }
        }
    }

    [LinuxFact]
    public void QuotaAtCreate_IsOutOfRange_DeleteOfMissing_IsOk()
    {
        Assert.Equal(StatusCode.OutOfRange, Ocfs2ErrorMapping.CodeFor(new AgentError(ErrorCode.QuotaExceeded, "q"), Ocfs2Rpc.CreateVolume));
        Assert.True(Ocfs2ErrorMapping.Map(Ocfs2Rpc.DeleteVolume, new AgentError(ErrorCode.NotFound, "n")).IsOk);
    }

    [LinuxFact]
    public void Describe_NamesTheRefusal() =>
        Assert.Equal("agent: sharedRefused: vmStopActionSave: m",
            Ocfs2ErrorMapping.Describe(new SharedRefusedResponse { Reason = SharedRefusalReason.VmStopActionSave, Message = "m" }));
}
