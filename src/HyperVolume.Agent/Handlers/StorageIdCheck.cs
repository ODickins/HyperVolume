using HyperVolume.Protocol;

namespace HyperVolume.Agent.Handlers;

/// <summary>
/// The optional <c>expectedStorageId</c> of a volume request: the storage ID (from the CSI volume ID) the caller
/// believes the volume lives on. An atomic guard against acting on a different VHDX root or a copy of one.
/// </summary>
public static class StorageIdCheck
{
    /// <summary>
    /// <c>invalidArgument</c> when the field is present but isn't a UUID (no storage ID can ever match it); null when
    /// absent or well-formed. Checked with the volume name, before anything else.
    /// </summary>
    public static ErrorResponse? ValidateFormat(string? expectedStorageId) =>
        expectedStorageId is null || Guid.TryParse(expectedStorageId, out _)
            ? null
            : new ErrorResponse { Code = ErrorCode.InvalidArgument, Message = $"expectedStorageId '{Shorten(expectedStorageId)}' is not a UUID." };

    /// <summary>
    /// <c>storageIdMismatch</c> when <paramref name="expectedStorageId"/> is present and isn't the root's current ID
    /// (<paramref name="actual"/>; a root without one never matches). Null = proceed. Call only once the root is known
    /// to be available, so <c>vhdRootUnavailable</c> comes first.
    /// </summary>
    public static ErrorResponse? Check(string? expectedStorageId, Guid? actual)
    {
        if (expectedStorageId is null)
        {
            return null;
        }

        if (Guid.TryParse(expectedStorageId, out var expected) && actual == expected)
        {
            return null;
        }

        return new ErrorResponse
        {
            Code = ErrorCode.StorageIdMismatch,
            Message = actual is { } id
                ? $"This volume belongs to storage ID {Shorten(expectedStorageId)}, but this host's VHDX root has storage ID {id}: a different root, a copy of it, or a regenerated ID. Nothing was changed."
                : $"This volume belongs to storage ID {Shorten(expectedStorageId)}, but this host's VHDX root has no storage ID. Nothing was changed.",
        };
    }

    private static string Shorten(string value) => value.Length > 64 ? value[..64] + "..." : value;
}
