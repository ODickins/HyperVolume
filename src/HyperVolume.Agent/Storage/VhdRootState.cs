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
    public ProtocolError ToProtocolError() =>
        new(ErrorCode.VhdRootUnavailable, Path is null
            ? $"The VHDX root is unavailable: {Reason}"
            : $"The VHDX root '{Path}' is unavailable: {Reason}");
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
