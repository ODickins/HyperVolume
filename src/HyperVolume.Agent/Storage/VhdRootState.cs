using HyperVolume.Protocol;

namespace HyperVolume.Agent.Storage;

/// <summary>The VHDX root is online, marked and writable.</summary>
public sealed record VhdRootReady(string Path);

/// <summary>The VHDX root cannot be used right now.</summary>
public sealed record VhdRootUnavailable(string? Path, string Reason)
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

    DateTimeOffset? LastChecked { get; }

    /// <summary>Completes once the first check has finished, so consumers don't act on "not checked yet".</summary>
    Task WhenFirstChecked { get; }

    /// <summary>
    /// Gate for every create/attach/delete operation: proceed only on <see cref="VhdRootReady"/>;
    /// otherwise return <see cref="VhdRootUnavailable.ToProtocolError"/> to the caller.
    /// </summary>
    VhdRootCheck RequireAvailable();
}
