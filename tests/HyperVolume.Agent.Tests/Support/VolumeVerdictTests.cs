using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests.Support;

/// <summary><see cref="VolumeVerdicts.Decide"/>, table-tested (amendment 4).</summary>
public sealed class VolumeVerdictTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly VirtualMachine Running = new(Guid.NewGuid(), "node-1", VmState.Running, 2, []);
    private static readonly VirtualMachine Off = new(Guid.NewGuid(), "node-2", VmState.Off, 3, []);
    private static readonly AttachedVirtualDisk Disk = FakeHyperVHost.Disk(@"C:\root\_default\pvc-a.vhdx");

    private static Lease LeaseOf(string host, DateTimeOffset expires) => new()
    {
        Pool = "_default", VolumeId = "pvc-a", OwnerVmId = Running.Id, OwnerVmName = "node-1", HostName = host,
        AcquiredUtc = Now.AddHours(-1), RenewedUtc = expires.AddSeconds(-120), ExpiresUtc = expires, Generation = 1, AgentVersion = "0.1.0",
    };

    private static Lease Pinned(string host) => LeaseOf(host, Lease.PinnedExpiry) with { PinnedUtc = Now.AddHours(-1), PinnedReason = PinReasons.VmSaved };

    private static VolumeVerdict Decide(VolumeFileStat disk, LeaseReadResult lease, IReadOnlyList<LocalAttachment>? local = null, int children = 0) =>
        VolumeVerdicts.Decide(new VolumeVerdictFindings(disk, lease, local ?? [], children, "hv01", Now));

    public static TheoryData<string, VolumeVerdictCode, string> Cases() => new()
    {
        { "free", VolumeVerdictCode.Free, "free" },
        { "stat failed with code", VolumeVerdictCode.CantTell, "can't tell (stat: error 59)" },
        { "stat failed without code", VolumeVerdictCode.CantTell, "can't tell (stat failed)" },
        { "chain by children", VolumeVerdictCode.Chain, "in a checkpoint chain: merge or delete the checkpoints" },
        { "chain by attachment", VolumeVerdictCode.Chain, "in a checkpoint chain: merge or delete the checkpoints" },
        { "orphan lease", VolumeVerdictCode.OrphanLease, "orphan lease (no .vhdx)" },
        { "orphan corrupt lease", VolumeVerdictCode.OrphanLease, "orphan lease (no .vhdx)" },
        { "missing", VolumeVerdictCode.Missing, "missing (no .vhdx)" },
        { "running here", VolumeVerdictCode.InUseHere, "in use here by node-1 (Running)" },
        { "off here", VolumeVerdictCode.AgentWillDetach, "agent will detach (VM off)" },
        { "live elsewhere", VolumeVerdictCode.InUseElsewhere, "in use on hv02 (lease until 2026-12-04 10:01:00Z)" },
        { "live here, no disk", VolumeVerdictCode.AgentWillRelease, "agent will release (node-1 no longer has it)" },
        { "live here, VMs not listed", VolumeVerdictCode.HeldHere, "held by node-1 on this host (VMs not listed)" },
        { "expired elsewhere", VolumeVerdictCode.Free, "free" },
        { "corrupt live", VolumeVerdictCode.LeaseUnreadable, "lease unreadable, held until 2026-12-04 10:02:00Z" },
        { "corrupt passed", VolumeVerdictCode.Free, "free" },
        { "locked", VolumeVerdictCode.LeaseLocked, "can't tell (lease file locked)" },
        { "no lease, VMs not listed", VolumeVerdictCode.CantTell, "can't tell (no live lease; this host's VMs couldn't be listed)" },
        { "saved here, pinned", VolumeVerdictCode.Pinned, "held while node-1 is saved (pinned at 2026-12-04 09:00:00Z, no expiry)" },
        { "pinned elsewhere", VolumeVerdictCode.Pinned, "held while node-1 on hv02 is saved (pinned at 2026-12-04 09:00:00Z, no expiry)" },
        { "pinned here, VM gone", VolumeVerdictCode.Pinned, "pinned for node-1, which no longer has it on this host (pinned at 2026-12-04 09:00:00Z, no expiry): release with volume release-lease" },
        { "pinned here, VMs not listed", VolumeVerdictCode.Pinned, "held while node-1 on hv01 is saved (pinned, no expiry)" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Decide_Table(string scenario, VolumeVerdictCode code, string text)
    {
        var found = new VolumeFileFound();
        var verdict = scenario switch
        {
            "free" => Decide(found, new NoLease()),
            "stat failed with code" => Decide(new VolumeFileStatFailed("x", 59), new LeaseFound(LeaseOf("hv02", Now.AddMinutes(1)))),
            "stat failed without code" => Decide(new VolumeFileStatFailed("x"), new NoLease()),
            "chain by children" => Decide(found, new NoLease(), children: 1),
            "chain by attachment" => Decide(found, new NoLease(), [new LocalAttachment(Running, Disk, ["a.avhdx", "pvc-a.vhdx"])]),
            "orphan lease" => Decide(new VolumeFileNotFound(), new LeaseFound(LeaseOf("hv02", Now.AddMinutes(1)))),
            "orphan corrupt lease" => Decide(new VolumeFileNotFound(), new LeaseCorrupt("bad", Now.AddMinutes(1))),
            "missing" => Decide(new VolumeFileNotFound(), new NoLease()),
            "running here" => Decide(found, new NoLease(), [new LocalAttachment(Off, Disk, null), new LocalAttachment(Running, Disk, null)]),
            "off here" => Decide(found, new LeaseFound(LeaseOf("hv01", Now.AddMinutes(1))), [new LocalAttachment(Off, Disk, null)]),
            "live elsewhere" => Decide(found, new LeaseFound(LeaseOf("hv02", Now.AddMinutes(1)))),
            "live here, no disk" => Decide(found, new LeaseFound(LeaseOf("HV01", Now.AddMinutes(1)))),
            "live here, VMs not listed" => VolumeVerdicts.Decide(new VolumeVerdictFindings(found, new LeaseFound(LeaseOf("hv01", Now.AddMinutes(1))), null, 0, "hv01", Now)),
            "expired elsewhere" => Decide(found, new LeaseFound(LeaseOf("hv02", Now.AddMinutes(-1)))),
            "corrupt live" => Decide(found, new LeaseCorrupt("bad", Now.AddMinutes(2))),
            "corrupt passed" => Decide(found, new LeaseCorrupt("bad", Now.AddMinutes(-2))),
            "locked" => Decide(found, new LeaseContended("locked")),
            "no lease, VMs not listed" => VolumeVerdicts.Decide(new VolumeVerdictFindings(found, new NoLease(), null, 0, "hv01", Now)),
            "saved here, pinned" => Decide(found, new LeaseFound(Pinned("hv01")), [new LocalAttachment(Running with { State = VmState.Saved }, Disk, null)]),
            "pinned elsewhere" => Decide(found, new LeaseFound(Pinned("hv02"))),
            "pinned here, VM gone" => Decide(found, new LeaseFound(Pinned("hv01"))),
            "pinned here, VMs not listed" => VolumeVerdicts.Decide(new VolumeVerdictFindings(found, new LeaseFound(Pinned("hv01") with { PinnedUtc = null }), null, 0, "hv01", Now)),
            _ => throw new InvalidOperationException(scenario),
        };
        Assert.Equal(code, verdict.Code);
        Assert.Equal(text, verdict.Text);
    }

    [Fact]
    public void CodeName_IsCamelCase() => Assert.Equal("inUseElsewhere", new VolumeVerdict(VolumeVerdictCode.InUseElsewhere, "").CodeName);
}
