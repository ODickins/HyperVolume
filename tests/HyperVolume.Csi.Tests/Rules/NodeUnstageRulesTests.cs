extern alias driver;

using driver::HyperVolume.Csi.Agent;
using driver::HyperVolume.Csi.Rules;
using Grpc.Core;
using HyperVolume.Protocol;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>
/// Design §7, NodeUnstage steps 1–6. Each row describes the world (what each observation would return); a small driver
/// runs the step function against it and records the actions taken, in order, and the answer.
/// </summary>
public sealed class NodeUnstageRulesTests
{
    private const StatusCode OK = StatusCode.OK;
    private const StatusCode Abrt = StatusCode.Aborted;
    private const StatusCode Prec = StatusCode.FailedPrecondition;
    private const StatusCode Unav = StatusCode.Unavailable;
    private const StatusCode Dead = StatusCode.DeadlineExceeded;
    private const StatusCode Intl = StatusCode.Internal;
    private const StatusCode Auth = StatusCode.Unauthenticated;

    // Columns:
    //   malformed  – the volume ID doesn't parse
    //   staging    – "-" not mounted, "8:16" mounted from that device, "?" mounted, device unknown
    //   getVolume  – direct | chain | unplaced | notAttached | <agent failure, as in ErrorMappingTests> (notFound included)
    //   locate     – device found before a rescan ("8:16"), "-" not found; then "/" and after the rescan
    //   busy       – the O_EXCL busy check passes
    //   detach     – ok | <agent failure>
    //   fail       – an action that fails ("" = none)
    //   actions    – expected actions, in order (U unmount, R rescan, D flush + device/delete, X detach)
    public static TheoryData<bool, string, string, string, bool, string, string, string, StatusCode, string> Table => new()
    {
        // malformed staging getVolume      locate    busy   detach        fail  actions     answer why
        // --- step 1: malformed ID ---
        { true,  "-",    "direct",          "8:16",   true,  "ok",         "",   "",         OK,   "malformed, nothing mounted: OK, nothing else" },
        { true,  "8:16", "direct",          "8:16",   true,  "ok",         "",   "U",        OK,   "malformed: unmount staging, OK, never the agent" },
        { true,  "8:16", "direct",          "8:16",   true,  "ok",         "U",  "U",        Intl, "malformed: unmount failed" },
        // --- step 2: getVolume failures, before touching anything ---
        { false, "8:16", "notReady",        "8:16",   true,  "ok",         "",   "",         Unav, "transient: nothing touched" },
        { false, "8:16", "timeout:sent",    "8:16",   true,  "ok",         "",   "",         Dead, "timeout: nothing touched" },
        { false, "8:16", "connectionLost",  "8:16",   true,  "ok",         "",   "",         Unav, "connection failure" },
        { false, "8:16", "storageIdMismatch", "8:16", true,  "ok",         "",   "",         Abrt, "§11: Aborted at NodeUnstage" },
        { false, "8:16", "unauthorized:invalidKey", "8:16", true, "ok",    "",   "",         Auth, "wrong key" },
        { false, "8:16", "hyperVError",     "8:16",   true,  "ok",         "",   "",         Intl, "other agent error" },
        { false, "8:16", "poolRefused",     "8:16",   true,  "ok",         "",   "",         Prec, "refused VM" },
        // --- step 4: checkpoint chain ---
        { false, "8:16", "chain",           "8:16",   true,  "ok",         "",   "U",        Prec, "inCheckpointChain: staging unmounted, device untouched" },
        { false, "-",    "chain",           "8:16",   true,  "ok",         "",   "",         Prec, "inCheckpointChain, nothing mounted" },
        // --- step 5: attached directly ---
        { false, "8:16", "direct",          "8:16",   true,  "ok",         "",   "U,D,X",    OK,   "the normal path" },
        { false, "-",    "direct",          "8:16",   true,  "ok",         "",   "D,X",      OK,   "staging already unmounted" },
        { false, "?",    "direct",          "8:16",   true,  "ok",         "",   "U,D,X",    OK,   "staging device unknown: no cross-check" },
        { false, "-",    "direct",          "-/8:16", true,  "ok",         "",   "R,D,X",    OK,   "retry after an earlier device/delete: rescan finds it" },
        { false, "-",    "direct",          "-/-",    true,  "ok",         "",   "R",        Abrt, "not locatable after one rescan: never a blind detach" },
        { false, "8:16", "direct",          "8:32",   true,  "ok",         "",   "U",        Abrt, "staging device ≠ located device" },
        { false, "8:16", "direct",          "-/8:32", true,  "ok",         "",   "U,R",      Abrt, "mismatch found after the rescan" },
        { false, "8:16", "direct",          "8:16",   false, "ok",         "",   "U",        Abrt, "busy (orphaned bind mount, holders)" },
        { false, "-",    "direct",          "8:16",   true,  "ok",         "D",  "D",        Abrt, "flush or device/delete failed" },
        { false, "-",    "direct",          "-/8:16", true,  "ok",         "R",  "R",        Abrt, "rescan write failed" },
        { false, "8:16", "unplaced",        "8:16",   true,  "ok",         "",   "U",        Abrt, "attached here but no VMBus ID/LUN" },
        // --- step 5 skipped: not attached here, or notFound ---
        { false, "8:16", "notAttached",     "8:16",   true,  "ok",         "",   "U,X",      OK,   "not attached to this VM: detach (a no-op)" },
        { false, "-",    "notAttached",     "8:16",   true,  "ok",         "",   "X",        OK,   "not attached, nothing mounted" },
        { false, "8:16", "notFound",        "8:16",   true,  "ok",         "",   "U,X",      OK,   "notFound: skip to detach" },
        { false, "-",    "notFound",        "8:16",   true,  "notFound",   "",   "X",        OK,   "detach notFound → OK" },
        // --- step 6: detach answers ---
        { false, "-",    "direct",          "8:16",   true,  "inCheckpointChain", "", "D,X",  Prec, "chained between getVolume and detach: error, disk stays" },
        { false, "-",    "direct",          "8:16",   true,  "notReady",   "",   "D,X",      Unav, "detach transient: retried, rescan recovers" },
        { false, "-",    "direct",          "8:16",   true,  "timeout:sent", "", "D,X",      Dead, "detach timeout" },
        { false, "-",    "direct",          "8:16",   true,  "storageIdMismatch", "", "D,X",  Abrt, "root changed in between" },
        { false, "-",    "notAttached",     "8:16",   true,  "volumeInUse", "",  "X",        Intl, "unexpected detach answer: as other" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Next_FollowsTheTable(
        bool malformed, string staging, string getVolume, string locate, bool busy, string detach, string fail,
        string expectedActions, StatusCode expected, string why)
    {
        var (actions, status) = Run(malformed, staging, getVolume, locate, busy, detach, fail);

        Assert.True(expectedActions == actions, $"{why}: actions {actions}");
        Assert.True(expected == status.Code, $"{why}: got {status.Code} ({status.Message})");
    }

    [Fact]
    public void GetVolumeFailure_IsAnsweredBeforeTheStagingPathIsEvenLookedAt()
    {
        var step = NodeUnstageRules.Next(new UnstageFacts { Volume = VolumeResult("notReady") });

        Assert.IsType<UnstageFinish>(step.Value);
    }

    [Fact]
    public void Classify_ReadsThePlacement()
    {
        Assert.Equal(VolumePlacement.AttachedDirectly, NodeUnstageRules.Classify(VolumeResult("direct")));
        Assert.Equal(VolumePlacement.AttachedThroughChain, NodeUnstageRules.Classify(VolumeResult("chain")));
        Assert.Equal(VolumePlacement.AttachedUnplaced, NodeUnstageRules.Classify(VolumeResult("unplaced")));
        Assert.Equal(VolumePlacement.NotAttached, NodeUnstageRules.Classify(VolumeResult("notAttached")));
        Assert.Equal(VolumePlacement.NotFound, NodeUnstageRules.Classify(VolumeResult("notFound")));
        Assert.Equal(VolumePlacement.Failed, NodeUnstageRules.Classify(VolumeResult("timeout:unsent")));
    }

    private static (string Actions, CsiStatus Status) Run(
        bool malformed, string staging, string getVolume, string locate, bool busy, string detach, string fail)
    {
        var facts = new UnstageFacts { IdMalformed = malformed };
        var actions = new List<string>();
        var observed = new HashSet<string>(StringComparer.Ordinal);
        var locations = locate.Split('/');

        for (var i = 0; i < 20; i++)
        {
            switch (NodeUnstageRules.Next(facts).Value)
            {
                case UnstageFinish finish:
                    return (string.Join(",", actions), finish.Status);

                case UnstageObserve observe:
                    Assert.True(observed.Add($"{observe.What}/{facts.Rescanned}"), $"asked twice for {observe.What}");
                    facts = observe.What switch
                    {
                        UnstageObservation.GetVolume => facts with { Volume = VolumeResult(getVolume) },
                        UnstageObservation.StagingMount => facts with { Staging = Staging(staging) },
                        UnstageObservation.LocateDevice => facts.WithLocation(Location(locations[facts.Rescanned ? 1 : 0])),
                        UnstageObservation.BusyCheck => facts with { BusyCheckPassed = busy },
                        _ => throw new InvalidOperationException(),
                    };
                    break;

                case UnstagePerform perform:
                    var letter = perform.Action switch
                    {
                        UnstageAction.UnmountStaging => "U",
                        UnstageAction.Rescan => "R",
                        UnstageAction.FlushAndDeleteDevice => "D",
                        UnstageAction.Detach => "X",
                        _ => "?",
                    };
                    actions.Add(letter);
                    if (letter == fail)
                    {
                        facts = facts with { ActionFailed = new UnstageActionFailure(perform.Action, "failed") };
                        break;
                    }

                    facts = perform.Action switch
                    {
                        UnstageAction.UnmountStaging => facts with { StagingUnmounted = true },
                        UnstageAction.Rescan => facts with { Rescanned = true },
                        UnstageAction.FlushAndDeleteDevice => facts with { DeviceDeleted = true },
                        UnstageAction.Detach => facts with { Detach = DetachResult(detach) },
                        _ => throw new InvalidOperationException(),
                    };
                    break;
            }
        }

        throw new InvalidOperationException("The step function didn't finish.");
    }

    private static StagingObservation Staging(string staging) => staging switch
    {
        "-" => StagingObservation.NotMounted,
        "?" => new StagingObservation(true),
        _ => new StagingObservation(true, Device(staging)),
    };

    private static DeviceLocation Location(string location) =>
        location == "-" ? new DeviceNotFound() : new DeviceFound(Device(location));

    private static DeviceNumber Device(string text)
    {
        var parts = text.Split(':');
        return new DeviceNumber(uint.Parse(parts[0]), uint.Parse(parts[1]));
    }

    private static AgentResult<VolumeDetachedResponse> DetachResult(string detach) => detach == "ok"
        ? new VolumeDetachedResponse { Pool = "p", Name = "pvc-1", WasAttached = true }
        : Failure<VolumeDetachedResponse>(detach);

    internal static AgentResult<VolumeInfoResponse> VolumeResult(string getVolume) => getVolume switch
    {
        "direct" => Info(attachedToCaller: true, chain: false, vmbus: Guid.NewGuid(), lun: 3),
        "chain" => Info(attachedToCaller: true, chain: true, vmbus: Guid.NewGuid(), lun: 3),
        "unplaced" => Info(attachedToCaller: true, chain: false, vmbus: null, lun: 3),
        "notAttached" => Info(attachedToCaller: false, chain: false, vmbus: null, lun: null),
        _ => Failure<VolumeInfoResponse>(getVolume),
    };

    private static AgentResult<T> Failure<T>(string result)
        where T : class => ErrorMappingTests.Failure(result).Value switch
        {
            AgentError e => e,
            AgentUnauthorized u => u,
            AgentKeyUnavailable k => k,
            AgentTransportFailure t => t,
            AgentTimeout t => t,
            _ => throw new ArgumentException(result),
        };

    private static VolumeInfoResponse Info(bool attachedToCaller, bool chain, Guid? vmbus, int? lun) => new()
    {
        Pool = "p",
        Name = "pvc-1",
        Path = @"C:\ClusterStorage\Volume1\hypervolume\p\pvc-1.vhdx",
        VirtualSizeBytes = 1L << 30,
        FileSizeBytes = 1L << 20,
        LeaseOwnerVmId = null,
        LeaseOwnerVmName = null,
        LeaseOwnerHostName = null,
        LeaseExpiresUtc = null,
        Attached = attachedToCaller,
        InCheckpointChain = chain,
        CheckpointChildCount = chain ? 1 : 0,
        AttachedToCaller = attachedToCaller,
        AttachedThroughChain = chain,
        ControllerNumber = attachedToCaller ? 0 : null,
        ControllerLocation = attachedToCaller ? lun : null,
        ControllerVmbusId = attachedToCaller ? vmbus : null,
        AttachedPath = attachedToCaller ? "x.vhdx" : null,
    };
}
