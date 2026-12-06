using HyperVolume.Protocol;

namespace HyperVolume.Agent.Shared;

/// <summary>The record after a claim decision; <see cref="Changed"/> = it must be written.</summary>
public sealed record ClaimDecision(SharedVolumeRecord Record, bool Changed);

/// <summary>A format action the current claim may take: the record to write and the reply.</summary>
public sealed record FormatAccepted(SharedVolumeRecord Record, bool Changed, SharedVolumeFormatResponse Reply);

/// <summary>Not the current claim (or an invalid action): the code and message to answer.</summary>
public sealed record FormatRefused(ErrorCode Code, string Message);

public union FormatDecision(FormatAccepted, FormatRefused);

/// <summary>
/// The first format (plan 07 D7: exactly one mkfs, ever, per volume), pure. At attach: <c>formatted</c> → nothing to
/// claim; no claim, an abandoned one or an expired one → a new claim for the caller (<c>generation + 1</c>, expiring in
/// <see cref="ClaimLifetime"/>); another VM's unexpired claim → reported as not ours (the CSI answers <c>Aborted</c>).
/// Claims are never voided by holder-lease loss. Only the current claim (same generation, the claiming VM, unexpired,
/// not abandoned) may <c>renew</c>, <c>done</c> or <c>abandon</c>; anything else is <c>leaseConflict</c>.
/// </summary>
public static class SharedFormatClaims
{
    /// <summary>Longer than the CSI's mkfs timeout (10 min) plus margin: a new claim can only follow a finished or killed mkfs.</summary>
    public static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Expiry compares wall clocks across hosts (host clocks must be in sync: domain time / NTP). A claim counts as
    /// expired for a new claimant only this long after its <c>expiresUtc</c>, while the claimant itself stops renewing or
    /// finishing at <c>expiresUtc</c>: a small clock skew between hosts can never let two claims overlap.
    /// </summary>
    public static readonly TimeSpan ClockSkewMargin = TimeSpan.FromMinutes(2);

    public static ClaimDecision DecideAtAttach(SharedVolumeRecord record, Guid caller, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Formatted)
        {
            return new ClaimDecision(record, Changed: false);
        }

        if (record.Claim is { Abandoned: false } current && !current.IsExpired(now - ClockSkewMargin))
        {
            return new ClaimDecision(record, Changed: false);
        }

        var previous = record.Claim;

        // The previous claimant's mkfs is provably over only when its claim expired (expiry > the mkfs timeout) or it
        // abandoned after a failed mkfs whose process exited and whose flush succeeded: only then may a signature with its
        // UUID be wiped by the next claimant.
        var previousUuid = previous is { Uuid: { } uuid } && (previous.IsExpired(now - ClockSkewMargin) || previous.AbandonedAfterFailedMkfs) ? uuid : null;
        return new ClaimDecision(record with
        {
            Claim = new SharedClaim
            {
                Generation = (previous?.Generation ?? 0) + 1,
                VmId = caller,
                RenewedUtc = now,
                ExpiresUtc = now + ClaimLifetime,
                PreviousUuid = previousUuid,
            },
        }, Changed: true);
    }

    /// <summary>
    /// The claim as the wire shows it to <paramref name="caller"/> (absent once formatted); UUIDs only to the claimant. The
    /// caller's own claim counts as ours only while unexpired: inside the clock-skew margin after its expiry it is reported
    /// as not ours (it can no longer renew or finish, and nobody may take it over yet), so the CSI never loops between an
    /// attach that says "ours" and a renew that is refused.
    /// </summary>
    public static SharedFormatClaim? WireClaim(SharedVolumeRecord record, Guid caller, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Formatted || record.Claim is not { Abandoned: false } claim)
        {
            return null;
        }

        var ours = claim.VmId == caller && !claim.IsExpired(now);
        return new SharedFormatClaim(claim.Generation, claim.ExpiresUtc, ours, ours ? claim.Uuid : null, ours ? claim.PreviousUuid : null);
    }

    public static FormatDecision Apply(SharedVolumeRecord record, Guid caller, long generation, SharedFormatAction action, string? uuid, bool afterFailedMkfs, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (uuid is not null && !Guid.TryParse(uuid, out _))
        {
            return new FormatRefused(ErrorCode.InvalidArgument, $"uuid '{(uuid.Length > 64 ? uuid[..64] + "..." : uuid)}' is not a UUID.");
        }

        var claim = record.Claim;
        if (claim is null || claim.Generation != generation || claim.VmId != caller)
        {
            return NotCurrent(record, generation);
        }

        if (record.Formatted)
        {
            // done is idempotent for the same generation and UUID (a lost reply); everything else learns it's formatted.
            if (action == SharedFormatAction.Done && uuid is not null && !SameUuid(uuid, record.FsUuid))
            {
                return new FormatRefused(ErrorCode.LeaseConflict, $"Volume {record.Pool}/{record.Name} is already formatted with another UUID.");
            }

            return new FormatAccepted(record, Changed: false, new SharedVolumeFormatResponse { Formatted = true, FsUuid = record.FsUuid });
        }

        if (claim.Abandoned || claim.IsExpired(now))
        {
            return NotCurrent(record, generation);
        }

        switch (action)
        {
            case SharedFormatAction.Renew:
                if (uuid is not null && claim.Uuid is { } recorded && !SameUuid(uuid, recorded))
                {
                    return new FormatRefused(ErrorCode.InvalidArgument, "This claim already recorded another filesystem UUID; it can't change.");
                }

                var renewed = record with { Claim = claim with { Uuid = claim.Uuid ?? uuid, RenewedUtc = now, ExpiresUtc = now + ClaimLifetime } };
                return new FormatAccepted(renewed, Changed: true, new SharedVolumeFormatResponse { Formatted = false, Claim = WireClaim(renewed, caller, now) });

            case SharedFormatAction.Done:
                if (uuid is null)
                {
                    return new FormatRefused(ErrorCode.InvalidArgument, "done needs the formatted filesystem's uuid.");
                }

                if (claim.Uuid is { } intended && !SameUuid(uuid, intended))
                {
                    return new FormatRefused(ErrorCode.InvalidArgument, "done reports another UUID than the one this claim recorded.");
                }

                var done = record with { Formatted = true, FsUuid = uuid, Claim = claim with { Uuid = claim.Uuid ?? uuid, RenewedUtc = now } };
                return new FormatAccepted(done, Changed: true, new SharedVolumeFormatResponse { Formatted = true, FsUuid = uuid });

            case SharedFormatAction.Abandon:
                var abandoned = record with { Claim = claim with { Abandoned = true, AbandonedAfterFailedMkfs = afterFailedMkfs, RenewedUtc = now } };
                return new FormatAccepted(abandoned, Changed: true, new SharedVolumeFormatResponse { Formatted = false });

            default:
                return new FormatRefused(ErrorCode.InvalidArgument, $"Unknown format action {action}.");
        }
    }

    private static FormatRefused NotCurrent(SharedVolumeRecord record, long generation) =>
        new(ErrorCode.LeaseConflict, record.Claim is { } claim
            ? $"Claim generation {generation} isn't the current format claim of volume {record.Pool}/{record.Name} for this VM (current: generation {claim.Generation}{(claim.Abandoned ? ", abandoned" : "")}); attach again."
            : $"Volume {record.Pool}/{record.Name} has no format claim; attach again.");

    private static bool SameUuid(string a, string? b) =>
        b is not null && Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
