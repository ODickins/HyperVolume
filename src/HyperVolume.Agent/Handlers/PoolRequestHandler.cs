using System.Buffers.Text;
using System.Text;
using HyperVolume.Agent.Checkpoints;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Leases;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>A decoded <c>listVolumes</c> token: list names after <see cref="AfterName"/> (null = from the start).</summary>
public sealed record ListPosition(string? AfterName);

public sealed record InvalidListToken(string Reason);

public union ListTokenResult(ListPosition, InvalidListToken);

/// <summary>
/// <c>capacity</c> and <c>listVolumes</c>: read-only, scoped to the caller's pool (by the socket's VM ID only), refused
/// while the caller has no pool or the VHDX root is unavailable.
/// </summary>
public sealed class PoolRequestHandler(
    CallerPools callerPools,
    PoolCapacity capacity,
    ILeaseStore leases,
    VirtualDiskSizeCache sizes,
    CheckpointInspector checkpoints,
    TimeProvider timeProvider,
    ILogger<PoolRequestHandler> logger)
{
    /// <summary>Most entries a page returns; a missing, zero or larger <c>maxEntries</c> means this.</summary>
    public const int MaxEntriesCap = 1000;

    private const string TokenPrefix = "after:";

    public async Task<AgentResponse> CapacityAsync(CapacityRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolved = callerPools.Resolve(caller);
        if (resolved.Value is not CallerPool pool)
        {
            return resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        CsvSpace space;
        switch (capacity.MeasureSpace(pool.PoolPath).Value)
        {
            case CsvSpace measured:
                space = measured;
                break;
            case DiskSpaceUnavailable unavailable:
                logger.LogError("Free space of pool {Pool} can't be read: {Reason}", pool.Pool.Name, unavailable.Reason);
                return Error(ErrorCode.NotReady, $"The free space of pool '{pool.Pool.Name}' can't be read ({unavailable.Reason}); retry later.");
            default:
                return Error(ErrorCode.InternalError, "Unexpected disk space result.");
        }

        if ((await capacity.MeasureUsageAsync(pool.PoolPath, cancellationToken).ConfigureAwait(false)).Value is not PoolUsageNow usage)
        {
            return Error(ErrorCode.NotReady, $"Pool '{pool.Pool.Name}' usage is unknown (a disk's virtual size can't be read); retry later.");
        }

        long? quotaBytes = pool.Pool.QuotaGB * PoolQuota.BytesPerGB;
        return new CapacityResponse
        {
            Pool = pool.Pool.Name,
            CsvTotalBytes = space.TotalBytes,
            CsvFreeBytes = space.FreeBytes,
            ReserveBytes = space.ReserveBytes,
            QuotaBytes = quotaBytes,
            UsedVirtualBytes = usage.VirtualBytes,
            UsedFileBytes = usage.FileBytes,
            AllocatableBytes = PoolCapacity.Allocatable(space, quotaBytes, usage.VirtualBytes),
        };
    }

    /// <summary>
    /// Valid volumes in the caller's pool folder, by name (ordinal). Attachment comes from the lease files on the
    /// shared volume, which cover every host, not from this host's WMI view.
    /// </summary>
    public async Task<AgentResponse> ListVolumesAsync(ListVolumesRequest request, CallerContext caller, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxEntries is < 0)
        {
            return Error(ErrorCode.InvalidArgument, $"maxEntries must not be negative (got {request.MaxEntries}).");
        }

        if (DecodeToken(request.StartingToken).Value is not ListPosition position)
        {
            return Error(ErrorCode.InvalidToken, "startingToken is not a token this agent issued; start the listing again without one.");
        }

        var resolved = callerPools.Resolve(caller);
        if (resolved.Value is not CallerPool pool)
        {
            return resolved.Value as ErrorResponse ?? Error(ErrorCode.InternalError, "Unexpected request state.");
        }

        var limit = request.MaxEntries is null or 0 ? MaxEntriesCap : Math.Min(request.MaxEntries.Value, MaxEntriesCap);
        var names = new DirectoryInfo(pool.PoolPath).EnumerateFiles("*" + VolumeFiles.DiskExtension)
            .Where(f => !VolumeFiles.IsReservedFile(f.Name))
            .Select(f => (File: f, Parsed: VolumeFiles.Parse(f.Name)))
            .Where(f => f.Parsed is { Kind: VolumeFileKind.Disk, Name: not null })
            .Where(f => position.AfterName is null || string.CompareOrdinal(f.Parsed.Name, position.AfterName) > 0)
            .OrderBy(f => f.Parsed.Name, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();

        // Checkpoint .avhdx files in the folder, by the volume they descend from (Hyper-V puts them beside the parent).
        var root = Path.GetDirectoryName(pool.PoolPath) ?? pool.PoolPath;
        var children = (await checkpoints.FindChildrenAsync(root, pool.PoolPath, cancellationToken).ConfigureAwait(false))
            .GroupBy(c => c.Volume)
            .ToDictionary(g => g.Key, g => g.Count());

        var now = timeProvider.GetUtcNow();
        var entries = new List<VolumeListEntry>(Math.Min(limit, names.Count));
        foreach (var (file, parsed) in names.Take(limit))
        {
            var key = new VolumeKey(pool.Pool.Name, parsed.Name!);
            long? virtualSize = (await sizes.GetAsync(file.FullName, file.LastWriteTimeUtc, cancellationToken).ConfigureAwait(false)).Value is VirtualDiskSize size
                ? size.VirtualSizeBytes
                : null;
            var entry = new VolumeListEntry
            {
                Name = key.Name,
                Path = file.FullName,
                VirtualSizeBytes = virtualSize,
                FileSizeBytes = file.Length,
                LeaseOwnerVmId = null,
                LeaseOwnerVmName = null,
                LeaseOwnerHostName = null,
                LeaseExpiresUtc = null,
                Attached = false,
                InCheckpointChain = children.ContainsKey(key),
                CheckpointChildCount = children.GetValueOrDefault(key),
            };

            switch ((await leases.ReadAsync(key, cancellationToken).ConfigureAwait(false)).Value)
            {
                case LeaseFound { Lease: var lease }:
                    entry = entry with
                    {
                        LeaseOwnerVmId = lease.OwnerVmId,
                        LeaseOwnerVmName = lease.OwnerVmName,
                        LeaseOwnerHostName = lease.HostName,
                        LeaseExpiresUtc = lease.ExpiresUtc,
                        Attached = !lease.IsExpired(now),
                    };
                    break;
                case LeaseCorrupt corrupt:
                    // Unreadable: no owner to report, but it counts as held until it expires (as everywhere else).
                    entry = entry with { LeaseExpiresUtc = corrupt.HeldUntilUtc, Attached = !corrupt.IsExpired(now) };
                    break;
                case LeaseContended contended:
                    return Error(ErrorCode.NotReady, $"The lease file of {key} is busy ({contended.Reason}); retry.");
                case LeaseRootUnavailable unavailable:
                    return Error(ErrorCode.VhdRootUnavailable, unavailable.Reason);
            }

            entries.Add(entry);
        }

        return new VolumeListResponse
        {
            Pool = pool.Pool.Name,
            Volumes = entries,
            NextToken = names.Count > limit ? EncodeToken(entries[^1].Name) : null,
        };
    }

    /// <summary>Opaque to clients: base64url of <c>after:&lt;last returned name&gt;</c>.</summary>
    public static string EncodeToken(string lastName) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(TokenPrefix + lastName));

    /// <summary>Null/empty = from the start. Anything not produced by <see cref="EncodeToken"/> for a valid name is invalid.</summary>
    public static ListTokenResult DecodeToken(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return new ListPosition(null);
        }

        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
        }
        catch (FormatException)
        {
            return new InvalidListToken("not base64url");
        }

        if (!text.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return new InvalidListToken("unknown token format");
        }

        var name = text[TokenPrefix.Length..];
        return VolumeNames.Validate(name).Value is InvalidVolumeName
            ? new InvalidListToken("the token doesn't name a valid volume")
            : new ListPosition(name);
    }

    private static ErrorResponse Error(ErrorCode code, string message) => new() { Code = code, Message = message };
}
