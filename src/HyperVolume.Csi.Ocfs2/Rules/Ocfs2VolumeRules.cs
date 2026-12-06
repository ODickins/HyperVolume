using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Csi.V1;
using Grpc.Core;
using HyperVolume.Csi.Rules;
using AccessMode = Csi.V1.VolumeCapability.Types.AccessMode.Types.Mode;

namespace HyperVolume.Csi.Ocfs2.Rules;

/// <summary>A parsed <c>&lt;storageId&gt;/ocfs2/&lt;name&gt;</c>.</summary>
public sealed record Ocfs2VolumeId(string StorageId, string Name)
{
    public string VolumeId => Ocfs2VolumeIds.Format(StorageId, Name);
}

public union Ocfs2VolumeIdParseResult(Ocfs2VolumeId, MalformedVolumeId);

/// <summary>
/// OCFS2 volume IDs (plan 07 D10): <c>&lt;storageId&gt;/ocfs2/&lt;name&gt;</c>, at most 128 bytes, so a name is at most
/// 85 characters (the agent enforces the same limit on shared names). The existing driver's <c>VolumeIds.Parse</c>
/// rejects this shape (a second slash), so neither driver ever acts on the other's IDs.
/// </summary>
public static class Ocfs2VolumeIds
{
    /// <summary>128 − 36 (storage ID) − 7 (<c>/ocfs2/</c>).</summary>
    public const int MaxNameLength = VolumeIds.MaxIdBytes - VolumeIds.StorageIdLength - 7;

    /// <summary>The agent name for a CO volume name: as is when valid and ≤ 85 chars, else <c>v-</c> + 32 hex of SHA-256.</summary>
    public static string AgentNameFor(string coName)
    {
        ArgumentException.ThrowIfNullOrEmpty(coName);
        if (coName.Length <= MaxNameLength && AgentNames.IsValid(coName))
        {
            return coName;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(coName));
        return VolumeIds.HashedNamePrefix + Convert.ToHexStringLower(hash)[..VolumeIds.HashedNameHexChars];
    }

    public static string Format(string storageId, string name)
    {
        if (!VolumeIds.IsCanonicalStorageId(storageId))
        {
            throw new ArgumentException("The storage ID must be a lowercase UUID with dashes.", nameof(storageId));
        }

        if (name.Length > MaxNameLength || !AgentNames.IsValid(name))
        {
            throw new ArgumentException($"The name must be a valid agent name of at most {MaxNameLength} characters.", nameof(name));
        }

        return $"{storageId}/{Ocfs2Driver.IdSegment}/{name}";
    }

    public static Ocfs2VolumeIdParseResult Parse(string? volumeId)
    {
        if (string.IsNullOrEmpty(volumeId))
        {
            return new MalformedVolumeId("the volume ID is empty");
        }

        if (volumeId.Length > VolumeIds.MaxIdBytes)
        {
            return new MalformedVolumeId($"the volume ID is longer than {VolumeIds.MaxIdBytes} characters");
        }

        var parts = volumeId.Split('/');
        if (parts.Length != 3 || parts[1] != Ocfs2Driver.IdSegment)
        {
            return new MalformedVolumeId("the volume ID isn't <storageId>/ocfs2/<name>");
        }

        if (!VolumeIds.IsCanonicalStorageId(parts[0]))
        {
            return new MalformedVolumeId("the volume ID's storage ID isn't a lowercase UUID");
        }

        if (parts[2].Length > MaxNameLength || !AgentNames.IsValid(parts[2]))
        {
            return new MalformedVolumeId($"the volume ID's name isn't a valid volume name of at most {MaxNameLength} characters");
        }

        return new Ocfs2VolumeId(parts[0], parts[2]);
    }
}

/// <summary>A capability the OCFS2 driver serves: mount, ocfs2, one of the multi-writer modes.</summary>
public sealed record Ocfs2Capability(AccessMode Mode, IReadOnlyList<string> MountFlags);

public union Ocfs2CapabilityCheck(Ocfs2Capability, CsiStatus);

/// <summary>
/// Capabilities and mount options (plan 07 D10, D11). Mount access only, fstype <c>ocfs2</c> (empty = ocfs2), modes
/// MULTI_NODE_MULTI_WRITER, SINGLE_NODE_WRITER and SINGLE_NODE_MULTI_WRITER. SINGLE_NODE_SINGLE_WRITER (ReadWriteOncePod)
/// is refused on purpose: an xfs/ext4 class serves it. Mount options: <c>noatime</c>, <c>nodiratime</c>, <c>relatime</c>
/// only (the driver pins <c>errors=remount-ro,heartbeat=global</c>).
/// </summary>
public static class Ocfs2CapabilityRules
{
    public static FrozenSet<AccessMode> AllowedModes { get; } =
        FrozenSet.Create(AccessMode.MultiNodeMultiWriter, AccessMode.SingleNodeWriter, AccessMode.SingleNodeMultiWriter);

    public static FrozenSet<string> AllowedMountOptions { get; } = FrozenSet.Create(StringComparer.Ordinal, "noatime", "nodiratime", "relatime");

    /// <summary>Options the driver always passes; never accepted from a StorageClass.</summary>
    public static IReadOnlyList<string> PinnedMountOptions { get; } = ["errors=remount-ro", "heartbeat=global"];

    public static Ocfs2CapabilityCheck Check(VolumeCapability? capability)
    {
        if (capability is null)
        {
            return Invalid("volume_capability is missing");
        }

        if (capability.AccessTypeCase == VolumeCapability.AccessTypeOneofCase.Block)
        {
            return Invalid("block volumes aren't supported by ocfs2.hypervolume.io (filesystem volumes only)");
        }

        if (capability.AccessTypeCase != VolumeCapability.AccessTypeOneofCase.Mount)
        {
            return Invalid("the volume capability has no access type");
        }

        var fsType = capability.Mount.FsType;
        if (!string.IsNullOrEmpty(fsType) && fsType != Ocfs2Driver.FsType)
        {
            return Invalid($"fstype '{fsType}' isn't supported by ocfs2.hypervolume.io (only ocfs2)");
        }

        var mode = capability.AccessMode?.Mode ?? AccessMode.Unknown;
        if (mode == AccessMode.SingleNodeSingleWriter)
        {
            return Invalid("SINGLE_NODE_SINGLE_WRITER (ReadWriteOncePod) isn't offered by the OCFS2 class: use an xfs or ext4 class for it");
        }

        if (!AllowedModes.Contains(mode))
        {
            return Invalid($"access mode {mode} isn't supported (MULTI_NODE_MULTI_WRITER, SINGLE_NODE_WRITER or SINGLE_NODE_MULTI_WRITER)");
        }

        return CheckMountFlags(capability.Mount.MountFlags).Value switch
        {
            Ocfs2MountFlags flags => new Ocfs2Capability(mode, flags.Options),
            CsiStatus status => status,
            _ => throw new InvalidOperationException(),
        };
    }

    public static Ocfs2CapabilityCheck CheckAll(IReadOnlyCollection<VolumeCapability>? capabilities)
    {
        if (capabilities is null || capabilities.Count == 0)
        {
            return Invalid("volume_capabilities is missing");
        }

        Ocfs2Capability? last = null;
        foreach (var capability in capabilities)
        {
            switch (Check(capability).Value)
            {
                case CsiStatus status:
                    return status;
                case Ocfs2Capability ok:
                    last = ok;
                    break;
            }
        }

        return last!;
    }

    public static MountFlagsResult CheckMountFlags(IEnumerable<string>? mountFlags)
    {
        var options = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in mountFlags ?? [])
        {
            foreach (var raw in entry.Split(','))
            {
                var option = raw.Trim();
                if (option.Length == 0)
                {
                    continue;
                }

                if (!AllowedMountOptions.Contains(option))
                {
                    return Invalid($"mount option '{option}' isn't allowed for ocfs2 (allowed: noatime, nodiratime, relatime)");
                }

                options.Add(option);
            }
        }

        if (options.Contains("noatime") && options.Contains("relatime"))
        {
            return Invalid("mount options noatime and relatime conflict");
        }

        return new Ocfs2MountFlags(options.ToList());
    }

    /// <summary>The full <c>-o</c> list for a data volume mount: the allowed StorageClass options, then the pinned ones.</summary>
    public static string MountOptionString(IReadOnlyList<string> flags) => string.Join(',', flags.Concat(PinnedMountOptions));

    private static CsiStatus Invalid(string message) => new(StatusCode.InvalidArgument, message);
}

/// <summary>The allowed StorageClass mount options, sorted and de-duplicated.</summary>
public sealed record Ocfs2MountFlags(IReadOnlyList<string> Options);

public union MountFlagsResult(Ocfs2MountFlags, CsiStatus);

/// <summary>CreateVolume's parameters, size and topology for OCFS2 volumes (plan 07 D10).</summary>
public static class Ocfs2CreateRules
{
    public const long MiB = 1024L * 1024;
    public const long GiB = 1024 * MiB;

    /// <summary>4 KiB clusters × 2^32: the largest OCFS2 volume this driver formats.</summary>
    public const long MaxSizeBytes = 16L * 1024 * GiB;

    public const int DefaultSlots = 8;
    public const int MinSlots = 2;
    public const int MaxSlots = 32;

    /// <summary>The heartbeat volume's size.</summary>
    public const long HeartbeatSizeBytes = GiB;

    public static FrozenSet<string> AcceptedParameters { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        Ocfs2Driver.SlotsParameter,
        "csi.storage.k8s.io/pvc/name",
        "csi.storage.k8s.io/pvc/namespace",
        "csi.storage.k8s.io/pv/name");

    /// <summary>The slot count from the parameters (default 8, 2–32), or <c>InvalidArgument</c>.</summary>
    public static SlotsDecision Slots(IReadOnlyDictionary<string, string>? parameters)
    {
        var unknown = (parameters?.Keys ?? []).Where(k => !AcceptedParameters.Contains(k)).Order(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return new CsiStatus(StatusCode.InvalidArgument,
                $"unknown StorageClass parameter{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(k => $"'{k}'"))} (the OCFS2 class accepts only {Ocfs2Driver.SlotsParameter})");
        }

        if (parameters is null || !parameters.TryGetValue(Ocfs2Driver.SlotsParameter, out var text))
        {
            return new SlotsChosen(DefaultSlots);
        }

        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var slots) || slots < MinSlots || slots > MaxSlots)
        {
            return new CsiStatus(StatusCode.InvalidArgument, $"{Ocfs2Driver.SlotsParameter} must be a whole number from {MinSlots} to {MaxSlots} (got '{text}')");
        }

        return new SlotsChosen(slots);
    }

    /// <summary>max(1 GiB, slots × 64 MiB + 256 MiB): room for every slot's journal and the system files.</summary>
    public static long MinimumSizeBytes(int slots) => Math.Max(GiB, (slots * 64 * MiB) + (256 * MiB));

    /// <summary>
    /// The size to create: both 0 → max(1 GiB, minimum); only a limit → min(1 GiB, limit) raised to the minimum; whole
    /// MiB; at least the minimum, at most the limit and 16 TiB, else <c>OutOfRange</c>.
    /// </summary>
    public static SizeChoice ChooseSize(long requiredBytes, long limitBytes, int slots)
    {
        if (requiredBytes < 0 || limitBytes < 0)
        {
            return new CsiStatus(StatusCode.InvalidArgument, "capacity_range bytes can't be negative");
        }

        var minimum = MinimumSizeBytes(slots);
        long size = requiredBytes > 0 ? requiredBytes : (limitBytes > 0 ? Math.Min(GiB, limitBytes) : GiB);
        size = RoundUpToMiB(Math.Max(size, minimum));
        if (size > MaxSizeBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"OCFS2 volumes are at most 16 TiB ({MaxSizeBytes} bytes); {size} bytes were requested");
        }

        if (limitBytes > 0 && size > limitBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange,
                $"an OCFS2 volume with {slots} slots needs at least {minimum} bytes, more than the limit of {limitBytes} bytes");
        }

        return new SizeChosen(size);
    }

    /// <summary>
    /// No requirement → create here. Otherwise some requisite ∪ preferred segment must carry the storage key = this
    /// node's storage ID (and the enabled key, if present, "true"); else <c>ResourceExhausted</c>, so the provisioner
    /// reschedules.
    /// </summary>
    public static CsiStatus CheckTopology(TopologyRequirement? requirement, string storageId)
    {
        if (requirement is null || (requirement.Requisite.Count == 0 && requirement.Preferred.Count == 0))
        {
            return CsiStatus.Ok;
        }

        foreach (var segment in requirement.Requisite.Concat(requirement.Preferred))
        {
            if (segment.Segments.TryGetValue(Ocfs2Driver.StorageTopologyKey, out var value) && value == storageId
                && (!segment.Segments.TryGetValue(Ocfs2Driver.EnabledTopologyKey, out var enabled) || enabled == "true"))
            {
                return CsiStatus.Ok;
            }
        }

        return new CsiStatus(StatusCode.ResourceExhausted,
            $"no requested topology segment is this node's OCFS2 storage ({Ocfs2Driver.StorageTopologyKey}={storageId})");
    }

    /// <summary>NodeExpand's size: whole MiB, ≤ 16 TiB (checked before the agent is called) and ≤ the limit.</summary>
    public static SizeChoice ChooseExpandSize(long requiredBytes, long limitBytes)
    {
        if (requiredBytes < 0 || limitBytes < 0)
        {
            return new CsiStatus(StatusCode.InvalidArgument, "capacity_range bytes can't be negative");
        }

        if (requiredBytes == 0)
        {
            return new CsiStatus(StatusCode.InvalidArgument, "capacity_range.required_bytes is missing");
        }

        var size = RoundUpToMiB(requiredBytes);
        if (size > MaxSizeBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"OCFS2 volumes are at most 16 TiB ({MaxSizeBytes} bytes)");
        }

        if (limitBytes > 0 && size > limitBytes)
        {
            return new CsiStatus(StatusCode.OutOfRange, $"{size} bytes is over the limit of {limitBytes} bytes");
        }

        return new SizeChosen(size);
    }

    private static long RoundUpToMiB(long bytes) => (bytes + MiB - 1) / MiB * MiB;
}

public sealed record SlotsChosen(int Slots);

public union SlotsDecision(SlotsChosen, CsiStatus);

public sealed record SizeChosen(long Bytes);

public union SizeChoice(SizeChosen, CsiStatus);

/// <summary>NodeGetInfo's <c>max_volumes_per_node</c> for the OCFS2 driver (plan 07 D10).</summary>
public static class Ocfs2NodeInfoRules
{
    public const int DefaultMaxVolumesPerNode = 8;

    /// <summary>
    /// min(configured, free SCSI slots − 1 for the heartbeat disk unless it's already attached), never below 1 (0 means
    /// "unlimited" in CSI): at ≤ 0 it reports 1 and <paramref name="noFreeSlots"/> (a Node event).
    /// </summary>
    public static long MaxVolumes(int configured, int? freeSlots, bool heartbeatAttached, out bool noFreeSlots)
    {
        var usable = freeSlots is { } free ? free - (heartbeatAttached ? 0 : 1) : configured;
        var value = Math.Min(configured, usable);
        noFreeSlots = value <= 0;
        return Math.Max(1, value);
    }
}
