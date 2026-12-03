using System.Collections.Frozen;
using Csi.V1;
using Grpc.Core;

namespace HyperVolume.Csi.Rules;

/// <summary>The request's parameters are all ones the driver accepts (and ignores).</summary>
public sealed record ParametersAccepted;

/// <summary>A parameter the driver doesn't know: <c>InvalidArgument</c>, naming it (never its value).</summary>
public sealed record ParametersRefused(string Reason)
{
    public CsiStatus ToStatus() => new(StatusCode.InvalidArgument, Reason);
}

public union ParametersDecision(ParametersAccepted, ParametersRefused);

/// <summary>Every capability (and its mount flags), parameter and context entry is one the driver supports.</summary>
public sealed record ValidationConfirmed;

/// <summary>Something asked for isn't supported: ValidateVolumeCapabilities answers OK without <c>confirmed</c>, with this message.</summary>
public sealed record ValidationNotConfirmed(string Message);

public union ValidationDecision(ValidationConfirmed, ValidationNotConfirmed);

/// <summary>
/// Controller-side request checks (design §5): StorageClass parameters, and ValidateVolumeCapabilities' answer once the
/// volume is known to exist.
/// </summary>
public static class ControllerRules
{
    /// <summary>
    /// The StorageClass parameters CreateVolume accepts. v1 has no parameters of its own: the filesystem comes from
    /// <c>csi.storage.k8s.io/fstype</c>, which external-provisioner turns into the capability's <c>fs_type</c> and
    /// strips (as it strips every other <c>csi.storage.k8s.io/</c> key it knows, the secret references included). What
    /// it passes on with <c>--extra-create-metadata</c> is accepted and ignored: <c>csi.storage.k8s.io/pvc/name</c>,
    /// <c>csi.storage.k8s.io/pvc/namespace</c>, <c>csi.storage.k8s.io/pv/name</c>. Anything else is refused, so a
    /// misspelt or future parameter never silently does nothing.
    /// </summary>
    public static FrozenSet<string> AcceptedParameters { get; } = FrozenSet.Create(
        StringComparer.Ordinal,
        "csi.storage.k8s.io/pvc/name",
        "csi.storage.k8s.io/pvc/namespace",
        "csi.storage.k8s.io/pv/name");

    /// <summary>Unknown keys → refused, sorted, named in the message (values never: they're the user's data).</summary>
    public static ParametersDecision CheckParameters(IReadOnlyCollection<string>? keys)
    {
        var unknown = (keys ?? []).Where(k => !AcceptedParameters.Contains(k)).Order(StringComparer.Ordinal).ToList();
        return unknown.Count == 0
            ? new ParametersAccepted()
            : new ParametersRefused(
                $"unknown StorageClass parameter{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown.Select(k => $"'{k}'"))} (HyperVolume accepts none of its own; the filesystem comes from csi.storage.k8s.io/fstype)");
    }

    /// <summary>
    /// <c>mutable_parameters</c> need the MODIFY_VOLUME capability, which the driver doesn't have (the CO mustn't send
    /// them): refused when present.
    /// </summary>
    public static ParametersDecision CheckMutableParameters(IReadOnlyCollection<string>? keys) =>
        keys is null || keys.Count == 0
            ? new ParametersAccepted()
            : new ParametersRefused("mutable_parameters aren't supported (no MODIFY_VOLUME capability)");

    /// <summary>
    /// A capability list's mount flags, each checked against the allow-list (<see cref="MountFlagRules"/>) for the
    /// list's filesystem: CreateVolume refuses unsupported flags up front rather than at NodeStage.
    /// </summary>
    public static MountFlagsDecision CheckMountFlags(string fsType, IEnumerable<VolumeCapability> capabilities)
    {
        MountFlagsAccepted? last = null;
        foreach (var capability in capabilities)
        {
            switch (MountFlagRules.Check(fsType, capability.Mount?.MountFlags).Value)
            {
                case MountFlagsRefused refused:
                    return refused;
                case MountFlagsAccepted accepted:
                    last = accepted;
                    break;
            }
        }

        return last ?? new MountFlagsAccepted([]);
    }

    /// <summary>
    /// ValidateVolumeCapabilities for an existing volume (CSI: "confirmed" only if every capability is supported). The
    /// capabilities and their mount flags as for CreateVolume; <c>parameters</c> as CreateVolume's; a non-empty
    /// <c>volume_context</c> isn't one this driver issued (CreateVolume returns none) and <c>mutable_parameters</c>
    /// aren't supported. The filesystem on the volume isn't known to the agent, so it isn't compared.
    /// </summary>
    public static ValidationDecision Validate(
        IReadOnlyCollection<VolumeCapability> capabilities,
        IReadOnlyCollection<string>? parameterKeys,
        IReadOnlyCollection<string>? volumeContextKeys,
        IReadOnlyCollection<string>? mutableParameterKeys)
    {
        string fsType;
        switch (CapabilityRules.CheckAll(capabilities).Value)
        {
            case SupportedCapabilities supported:
                fsType = supported.FsType;
                break;
            case UnsupportedCapability unsupported:
                return new ValidationNotConfirmed(unsupported.Reason);
            default:
                throw new InvalidOperationException("A capability check with no value.");
        }

        if (CheckMountFlags(fsType, capabilities).Value is MountFlagsRefused flags)
        {
            return new ValidationNotConfirmed(flags.Reason);
        }

        if (CheckParameters(parameterKeys).Value is ParametersRefused parameters)
        {
            return new ValidationNotConfirmed(parameters.Reason);
        }

        if (volumeContextKeys is { Count: > 0 })
        {
            return new ValidationNotConfirmed("volume_context isn't one this driver returned (CreateVolume returns an empty volume_context)");
        }

        if (CheckMutableParameters(mutableParameterKeys).Value is ParametersRefused mutable)
        {
            return new ValidationNotConfirmed(mutable.Reason);
        }

        return new ValidationConfirmed();
    }
}
