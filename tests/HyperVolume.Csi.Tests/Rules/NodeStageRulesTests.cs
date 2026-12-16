extern alias driver;

using driver::HyperVolume.Csi.Rules;
using Grpc.Core;

namespace HyperVolume.Csi.Tests.Rules;

/// <summary>Design §7's final-code rule: (attach not reached / attach answered X / failed after attach at exit point Y) × detach outcome.</summary>
public sealed class NodeStageRulesTests
{
    private const StatusCode Abrt = StatusCode.Aborted;
    private const StatusCode Prec = StatusCode.FailedPrecondition;
    private const StatusCode Intl = StatusCode.Internal;
    private const StatusCode NotF = StatusCode.NotFound;
    private const StatusCode Inval = StatusCode.InvalidArgument;
    private const StatusCode Unav = StatusCode.Unavailable;
    private const StatusCode Dead = StatusCode.DeadlineExceeded;
    private const StatusCode Exhs = StatusCode.ResourceExhausted;

    public static TheoryData<string, bool, bool, StatusCode, StatusCode, string> Table => new()
    {
        // phase                           staging  detach? if detached  otherwise  why
        //                                 mounted
        // --- before attachVolume is sent: final codes allowed (no disk involved) ---
        { "pre:MalformedVolumeId",          false,  false,  NotF,  NotF,  "§5: malformed ID → NotFound" },
        { "pre:MissingField",               false,  false,  Inval, Inval, "request validation" },
        { "pre:UnsupportedCapability",      false,  false,  Inval, Inval, "capability validation" },
        { "pre:VolumeBusy",                 false,  false,  Abrt,  Abrt,  "another operation holds the volume" },
        { "pre:MountTableUnavailable",      false,  false,  Unav,  Unav,  "can't look at the staging path: retry" },
        { "pre:KubeletDirMismatch",         false,  false,  Prec,  Prec,  "kubelet's path isn't under --kubelet-dir: fix the DaemonSet" },
        // --- attachVolume answered with a failure: final only for positive evidence ---
        { "attach:notFound",                false,  false,  NotF,  NotF,  "confirmed by the three-way stat" },
        { "attach:volumeInUse",             false,  false,  Prec,  Prec,  "another VM holds it" },
        { "attach:noFreeSlot",              false,  false,  Exhs,  Exhs,  "ResourceExhausted (non-final in kubelet)" },
        { "attach:leaseConflict",           false,  false,  Abrt,  Abrt,  "attached to us: never final" },
        { "attach:storageIdMismatch",       false,  false,  Abrt,  Abrt,  "§6: Aborted at NodeStage" },
        { "attach:inCheckpointChain",       false,  false,  Abrt,  Abrt,  "checkpoint" },
        { "attach:vmHasCheckpoints",        false,  false,  Abrt,  Abrt,  "checkpoint" },
        { "attach:invalidArgument",         false,  false,  Abrt,  Abrt,  "never final from the agent" },
        { "attach:poolRefused",             false,  false,  Abrt,  Abrt,  "refused VM" },
        { "attach:hyperVError",             false,  false,  Abrt,  Abrt,  "may have attached" },
        { "attach:controllerUnresolved",    false,  false,  Abrt,  Abrt,  "attached, controller unknown" },
        { "attach:quotaExceeded",           false,  false,  Abrt,  Abrt,  "unexpected for attach: as other" },
        { "attach:unauthorized:invalidKey", false,  false,  Abrt,  Abrt,  "wrong key" },
        { "attach:notReady",                false,  false,  Unav,  Unav,  "transient" },
        { "attach:connectionLost",          false,  false,  Unav,  Unav,  "may have attached" },
        { "attach:keyUnavailable",          false,  false,  Unav,  Unav,  "nothing sent" },
        { "attach:timeout:sent",            false,  false,  Dead,  Dead,  "may have attached" },
        { "attach:timeout:unsent",          false,  false,  Dead,  Dead,  "never final" },
        // --- after a successful attach: Aborted unless a detach succeeded in this call ---
        { "after:StagingMountMismatch",     true,   false,  Abrt,  Abrt,  "something is mounted" },
        { "after:LookupFailed",             false,  false,  Abrt,  Abrt,  "device not located: never a blind detach" },
        { "after:SizeMismatch",             false,  false,  Abrt,  Abrt,  "never detach on a size mismatch" },
        { "after:IdentityRefused",          false,  false,  Abrt,  Abrt,  "maybe not our disk: never detach" },
        { "after:Busy",                     false,  false,  Abrt,  Abrt,  "busy check failed" },
        { "after:DeviceUnreadable",         false,  false,  Abrt,  Abrt,  "read error: retry as is" },
        { "after:BlkidFailed",              false,  false,  Abrt,  Abrt,  "any other blkid result → Aborted" },
        { "after:WipefsFailed",             false,  false,  Abrt,  Abrt,  "wipefs couldn't read it" },
        { "after:UnknownData",              false,  true,   Prec,  Abrt,  "interrupted mkfs / unknown data: runbook" },
        { "after:UnknownData",              true,   false,  Abrt,  Abrt,  "…but never a detach while mounted" },
        { "after:WrongFsType",              false,  true,   Prec,  Abrt,  "§7: FailedPrecondition on detach success" },
        { "after:WrongFsType",              true,   false,  Abrt,  Abrt,  "…but never a detach while mounted" },
        { "after:ShuttingDown",             false,  false,  Abrt,  Abrt,  "no mkfs after SIGTERM" },
        { "after:MkfsFailed",               false,  true,   Intl,  Abrt,  "mkfs failed, nothing mounted" },
        { "after:MkfsFailed",               true,   false,  Abrt,  Abrt,  "mounted: no detach" },
        { "after:MountFailed",              false,  true,   Intl,  Abrt,  "mount failed, nothing mounted" },
        { "after:MountFailed",              true,   false,  Abrt,  Abrt,  "mounted after all: no detach" },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Plan_FollowsTheTable(string phase, bool stagingMounted, bool attemptDetach, StatusCode ifDetached, StatusCode otherwise, string why)
    {
        var plan = NodeStageRules.Plan(Phase(phase, stagingMounted));

        Assert.True(attemptDetach == plan.AttemptDetach, $"{phase}: detach ({why})");
        Assert.True(ifDetached == plan.IfDetached.Code, $"{phase}: if detached ({why})");
        Assert.True(otherwise == plan.Otherwise.Code, $"{phase}: otherwise ({why})");
        Assert.Equal(otherwise, plan.Answer(detachSucceeded: false).Code);
        Assert.Equal(attemptDetach ? ifDetached : otherwise, plan.Answer(detachSucceeded: true).Code);
    }

    [Fact]
    public void Table_CoversEveryExitPoint_AndEveryAttachAnswer()
    {
        var phases = Table.Select(row => (string)row[0]).ToHashSet(StringComparer.Ordinal);

        foreach (var exit in Enum.GetValues<StageExitPoint>())
        {
            Assert.Contains("after:" + exit, phases);
        }

        foreach (var pre in Enum.GetValues<PreAttachFailure>())
        {
            Assert.Contains("pre:" + pre, phases);
        }
    }

    [Fact]
    public void AfterAttach_NeverFinal_WithoutASuccessfulDetach()
    {
        foreach (var exit in Enum.GetValues<StageExitPoint>())
        {
            foreach (var mounted in new[] { false, true })
            {
                var plan = NodeStageRules.Plan(new StageFailedAfterAttach(exit, mounted, "x"));
                Assert.False(CsiStatus.IsFinalInKubelet(plan.Answer(detachSucceeded: false).Code), $"{exit}");
                Assert.False(mounted && plan.AttemptDetach, $"{exit}: detach while mounted");
            }
        }
    }

    [Fact]
    public void AttachAnswers_FinalOnlyForNotFoundAndVolumeInUse()
    {
        foreach (var row in ErrorMappingTests.Table)
        {
            var result = (string)row[0];
            var plan = NodeStageRules.Plan(new StageAttachFailed(ErrorMappingTests.Failure(result)));

            Assert.False(plan.AttemptDetach);
            Assert.True(
                CsiStatus.IsFinalInKubelet(plan.Otherwise.Code) == (result is "notFound" or "volumeInUse"),
                $"{result}: {plan.Otherwise.Code}");
        }
    }

    [Fact]
    public void FormatRefusals_MapToExitPoints()
    {
        Assert.Equal(StageExitPoint.WrongFsType, NodeStageRules.ExitPointFor(FormatRefusal.WrongFsType));
        foreach (var refusal in Enum.GetValues<FormatRefusal>())
        {
            Assert.Equal(refusal.ToString(), NodeStageRules.ExitPointFor(refusal).ToString());
        }
    }

    private static StageFailure Phase(string phase, bool stagingMounted)
    {
        var colon = phase.IndexOf(':', StringComparison.Ordinal);
        var (kind, value) = (phase[..colon], phase[(colon + 1)..]);
        return kind switch
        {
            "pre" => new StageRejectedBeforeAttach(Enum.Parse<PreAttachFailure>(value), "refused"),
            "attach" => new StageAttachFailed(ErrorMappingTests.Failure(value)),
            "after" => new StageFailedAfterAttach(Enum.Parse<StageExitPoint>(value), stagingMounted, "failed"),
            _ => throw new ArgumentException(phase),
        };
    }
}
