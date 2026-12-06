using HyperVolume.Agent.Shared;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Tests.Shared;

/// <summary>The first-format claim (plan 07 D7): exactly one mkfs, ever, per volume.</summary>
public sealed class SharedFormatClaimsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private const string UuidA = "0b5e5c1a-6d3f-4e2b-9a8c-7d6e5f4a3b2c";
    private const string UuidB = "1c6f6d2b-7e4f-4f3c-8b9d-8e7f6a5b4c3d";

    private static SharedVolumeRecord Blank() => new()
    {
        Pool = "_default",
        Name = "pvc-a",
        Kind = SharedRecordKind.Ocfs2,
        SizeBytes = 1L << 30,
        Members = ["disk_6F1C9B9E-34B5-4B8E-9E0F-0C7E3A1B2C3D.avhdx"],
        Slots = 8,
        CreatedUtc = Now,
        AgentVersion = "test",
        State = SharedRecordState.Ready,
    };

    private static SharedVolumeRecord ClaimedBy(Guid vm, DateTimeOffset at) => SharedFormatClaims.DecideAtAttach(Blank(), vm, at).Record;

    [Fact]
    public void TheFirstAttach_Claims_AndAnotherVm_SeesItAsNotOurs()
    {
        var claimed = SharedFormatClaims.DecideAtAttach(Blank(), A, Now);
        Assert.True(claimed.Changed);
        Assert.Equal(1, claimed.Record.Claim!.Generation);
        Assert.Equal(Now + SharedFormatClaims.ClaimLifetime, claimed.Record.Claim.ExpiresUtc);
        Assert.Equal(TimeSpan.FromMinutes(20), SharedFormatClaims.ClaimLifetime);

        var second = SharedFormatClaims.DecideAtAttach(claimed.Record, B, Now.AddMinutes(1));
        Assert.False(second.Changed);
        Assert.False(SharedFormatClaims.WireClaim(second.Record, B, Now.AddMinutes(1))!.Ours);
        Assert.True(SharedFormatClaims.WireClaim(second.Record, A, Now.AddMinutes(1))!.Ours);
    }

    [Fact]
    public void Exclusive_OnlyTheCurrentClaimant_MayAct()
    {
        var record = ClaimedBy(A, Now);
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(record, B, 1, SharedFormatAction.Renew, null, false, Now).Value).Code);
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(record, A, 2, SharedFormatAction.Done, UuidA, false, Now).Value).Code);
        Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(record, A, 1, SharedFormatAction.Renew, null, false, Now).Value);
    }

    [Fact]
    public void Renew_PushesTheExpiry_AndRecordsTheIntendedUuidOnce()
    {
        var record = ClaimedBy(A, Now);
        var renewed = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(record, A, 1, SharedFormatAction.Renew, UuidA, false, Now.AddMinutes(15)).Value);
        Assert.Equal(Now.AddMinutes(35), renewed.Record.Claim!.ExpiresUtc);
        Assert.Equal(UuidA, renewed.Record.Claim.Uuid);
        Assert.Equal(UuidA, renewed.Reply.Claim!.Uuid);

        Assert.Equal(ErrorCode.InvalidArgument, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(renewed.Record, A, 1, SharedFormatAction.Renew, UuidB, false, Now.AddMinutes(16)).Value).Code);
        Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(renewed.Record, A, 1, SharedFormatAction.Renew, UuidA, false, Now.AddMinutes(16)).Value);
    }

    [Fact]
    public void An20MinuteExpiry_EndsTheClaim_AndTheNextClaimantGetsTheNextGeneration_WithThePreviousUuid()
    {
        var renewed = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(ClaimedBy(A, Now), A, 1, SharedFormatAction.Renew, UuidA, false, Now).Value).Record;

        // Just before expiry: still A's; B can't take it.
        Assert.False(SharedFormatClaims.DecideAtAttach(renewed, B, Now.AddMinutes(19)).Changed);

        // Expired: the claimant can no longer renew or finish (its mkfs may have been killed).
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Renew, null, false, Now.AddMinutes(20)).Value).Code);
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Done, UuidA, false, Now.AddMinutes(21)).Value).Code);

        // Within the clock-skew margin after expiry nobody else may claim yet (another host's clock may lag).
        Assert.Equal(TimeSpan.FromMinutes(2), SharedFormatClaims.ClockSkewMargin);
        Assert.False(SharedFormatClaims.DecideAtAttach(renewed, B, Now.AddMinutes(21)).Changed);

        var next = SharedFormatClaims.DecideAtAttach(renewed, B, Now.AddMinutes(22));
        Assert.True(next.Changed);
        Assert.Equal(2, next.Record.Claim!.Generation);
        Assert.Equal(B, next.Record.Claim.VmId);
        Assert.Equal(UuidA, next.Record.Claim.PreviousUuid);
        var wire = SharedFormatClaims.WireClaim(next.Record, B, Now.AddMinutes(22))!;
        Assert.Equal(UuidA, wire.PreviousUuid);
        Assert.Null(SharedFormatClaims.WireClaim(next.Record, A, Now.AddMinutes(22))!.PreviousUuid);
    }

    [Fact]
    public void Abandon_FreesTheClaim_AndOnlyAfterAFailedMkfs_KeepsTheUuidForTheNextClaimant()
    {
        var renewed = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(ClaimedBy(A, Now), A, 1, SharedFormatAction.Renew, UuidA, false, Now).Value).Record;

        var plain = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Abandon, null, false, Now.AddMinutes(1)).Value);
        Assert.True(plain.Record.Claim!.Abandoned);
        Assert.Null(plain.Reply.Claim);
        var afterPlain = SharedFormatClaims.DecideAtAttach(plain.Record, B, Now.AddMinutes(2));
        Assert.Equal(2, afterPlain.Record.Claim!.Generation);
        Assert.Null(afterPlain.Record.Claim.PreviousUuid);

        var failed = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Abandon, null, true, Now.AddMinutes(1)).Value);
        Assert.True(failed.Record.Claim!.AbandonedAfterFailedMkfs);
        var afterFailed = SharedFormatClaims.DecideAtAttach(failed.Record, B, Now.AddMinutes(2));
        Assert.Equal(UuidA, afterFailed.Record.Claim!.PreviousUuid);

        // The abandoned claimant can't act on it any more.
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(failed.Record, A, 1, SharedFormatAction.Renew, null, false, Now.AddMinutes(1)).Value).Code);
    }

    [Fact]
    public void Done_MarksFormatted_IsIdempotentForTheSameUuid_AndEndsClaiming()
    {
        var renewed = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(ClaimedBy(A, Now), A, 1, SharedFormatAction.Renew, UuidA, false, Now).Value).Record;
        Assert.Equal(ErrorCode.InvalidArgument, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Done, UuidB, false, Now).Value).Code);
        Assert.Equal(ErrorCode.InvalidArgument, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Done, null, false, Now).Value).Code);

        var done = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(renewed, A, 1, SharedFormatAction.Done, UuidA, false, Now.AddMinutes(5)).Value);
        Assert.True(done.Record.Formatted);
        Assert.Equal(UuidA, done.Record.FsUuid);
        Assert.Equal(new SharedVolumeFormatResponse { Formatted = true, FsUuid = UuidA }, done.Reply);

        // A lost reply: the same done again (even after the claim's expiry) answers formatted.
        var again = Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(done.Record, A, 1, SharedFormatAction.Done, UuidA, false, Now.AddHours(2)).Value);
        Assert.False(again.Changed);
        Assert.True(again.Reply.Formatted);

        // Formatted: nothing to claim, no claim on the wire.
        Assert.False(SharedFormatClaims.DecideAtAttach(done.Record, B, Now.AddHours(1)).Changed);
        Assert.Null(SharedFormatClaims.WireClaim(done.Record, A, Now.AddHours(1)));
    }

    [Fact]
    public void Generation_OfAStaleClaimant_IsRefused_AfterATakeOver()
    {
        var first = ClaimedBy(A, Now);
        var second = SharedFormatClaims.DecideAtAttach(first, A, Now.AddMinutes(23)).Record;
        Assert.Equal(2, second.Claim!.Generation);
        Assert.Equal(ErrorCode.LeaseConflict, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(second, A, 1, SharedFormatAction.Renew, null, false, Now.AddMinutes(24)).Value).Code);
        Assert.IsType<FormatAccepted>(SharedFormatClaims.Apply(second, A, 2, SharedFormatAction.Renew, null, false, Now.AddMinutes(24)).Value);
    }

    [Fact]
    public void ABadUuid_IsInvalidArgument()
    {
        Assert.Equal(ErrorCode.InvalidArgument, Assert.IsType<FormatRefused>(SharedFormatClaims.Apply(ClaimedBy(A, Now), A, 1, SharedFormatAction.Renew, "not-a-uuid", false, Now).Value).Code);
    }
}
