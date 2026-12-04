using HyperVolume.Agent.Volumes;
using HyperVolume.Protocol;

namespace HyperVolume.Agent.Checkpoints;

/// <summary>
/// A Hyper-V checkpoint has chained volume <see cref="Volume"/>. <see cref="AttachedPath"/> and <see cref="VmName"/> are set
/// when a VM on this host has it through the chain (<see cref="ChainPaths"/>: attached file first, the volume's <c>.vhdx</c>
/// last); otherwise <see cref="ChainPaths"/> lists the checkpoint files found beside it. Retryable: refused until merged.
/// The reply to the VM names files only (no folders: <see cref="VolumeFiles.FileNameOf"/>); the agent log has the full paths.
/// </summary>
public sealed record InCheckpointChain(VolumeKey Volume, string? AttachedPath, IReadOnlyList<string> ChainPaths, string? VmName)
{
    public ErrorResponse ToProtocolError() => new()
    {
        Code = ErrorCode.InCheckpointChain,
        Message = VmName is not null
            ? $"Volume {Volume} is in a Hyper-V checkpoint chain: VM {VmName} has {VolumeFiles.FileNameOf(AttachedPath ?? "")} ({FileNames(ChainPaths, " -> ")}). Refused until the checkpoint is merged or deleted; retry later."
            : $"Volume {Volume} has checkpoint files ({FileNames(ChainPaths)}), so its .vhdx is a parent of a checkpoint chain. Refused until the checkpoint is merged or deleted; retry later.",
    };

    private static string FileNames(IEnumerable<string> paths, string separator = ", ") =>
        string.Join(separator, paths.Select(VolumeFiles.FileNameOf));
}

/// <summary>The calling VM has checkpoints (any type, recovery included). Retryable: attach waits until they're gone.</summary>
public sealed record VmHasCheckpoints(string VmName, int CheckpointCount)
{
    public ErrorResponse ToProtocolError() => new()
    {
        Code = ErrorCode.VmHasCheckpoints,
        Message = $"VM {VmName} has {CheckpointCount} checkpoint(s). A disk attached now would be chained by them; retry once they are merged or deleted (and set the VM's checkpoint type to Disabled).",
    };
}

public sealed record NotInCheckpointChain;

public union ChainCheckResult(NotInCheckpointChain, InCheckpointChain);
