using HyperVolume.Protocol;

namespace HyperVolume.Agent.Storage;

/// <summary>
/// The VHDX root is online, marked and writable. <see cref="Marker"/> carries its storage ID; <see cref="MarkerAssigned"/>
/// is true when this check gave the marker its ID.
/// </summary>
public sealed record VhdRootReady(string Path, StorageMarker? Marker = null, bool MarkerAssigned = false);

/// <summary>
/// The VHDX root cannot be used right now. <see cref="NeedsAttention"/>: a human has to fix it (an unreadable marker),
/// logged as an Error rather than a Warning.
/// </summary>
public sealed record VhdRootUnavailable(string? Path, string Reason, bool NeedsAttention = false)
{
    /// <summary>
    /// What a VM is told: the code and a generic message, never the root's path or the reason (which can quote a path);
    /// <see cref="VhdRootMonitor"/> logs both on every transition.
    /// </summary>
    public ProtocolError ToProtocolError() => new(ErrorCode.VhdRootUnavailable, WireMessage);

    /// <summary>The message every <c>vhdRootUnavailable</c> reply carries.</summary>
    public const string WireMessage =
        "The Hyper-V host's storage for HyperVolume (the VHDX root) is unavailable right now; retry. The agent log on the Hyper-V host has the reason.";
}

public union VhdRootCheck(VhdRootReady, VhdRootUnavailable);

/// <summary>Latest known state of the VHDX root folder, kept current by <see cref="VhdRootMonitor"/>.</summary>
public interface IVhdRootState
{
    /// <summary>Configured root, or null when not configured.</summary>
    string? Path { get; }

    VhdRootCheck Current { get; }

    bool IsAvailable { get; }

    /// <summary>The storage ID from the root's marker; null while the root is unavailable.</summary>
    Guid? StorageId => Current.Value is VhdRootReady { Marker: { } marker } ? marker.StorageId : null;

    DateTimeOffset? LastChecked { get; }

    /// <summary>Completes once the first check has finished, so consumers don't act on "not checked yet".</summary>
    Task WhenFirstChecked { get; }

    /// <summary>
    /// Gate for every create/attach/delete operation: proceed only on <see cref="VhdRootReady"/>;
    /// otherwise return <see cref="VhdRootUnavailable.ToProtocolError"/> to the caller.
    /// </summary>
    VhdRootCheck RequireAvailable();
}
