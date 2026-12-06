using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Checkpoints;

/// <summary>
/// A disk attached to a VM that belongs to managed volume <see cref="Key"/>: directly (<c>&lt;name&gt;.vhdx</c>), or
/// through a checkpoint chain (<see cref="Chain"/>: the attached <c>.avhdx</c> first, the volume's <c>.vhdx</c> last).
/// </summary>
public sealed record ManagedDisk(VolumeKey Key, AttachedVirtualDisk Disk, IReadOnlyList<string>? Chain)
{
    public bool InCheckpointChain => Chain is not null;
}

public sealed record UnmanagedDisk(AttachedVirtualDisk Disk);

public union DiskBinding(ManagedDisk, UnmanagedDisk);

/// <summary>
/// A checkpoint differencing file in a pool folder that descends from managed volume <see cref="Volume"/>.
/// <see cref="Confirmed"/>: Hyper-V reported the chain; false: Hyper-V couldn't read it and the file name
/// (<c>&lt;name&gt;_&lt;GUID&gt;.avhdx</c>) was taken at its word, which errs on the side of refusing.
/// </summary>
public sealed record CheckpointChild(VolumeKey Volume, string Path, bool Confirmed);

/// <summary>
/// Maps what Hyper-V has attached to managed volumes, through checkpoint chains, and finds checkpoint files in pool
/// folders. Shared rules for the reconciler and the volume requests. Read-only: never removes, merges or modifies a file.
/// </summary>
public sealed class CheckpointInspector(IHyperVHost hyperV)
{
    private readonly DiskChainResolver _chains = new(hyperV);

    public DiskChainResolver Chains => _chains;

    /// <summary>
    /// Which volume, if any, an attached disk belongs to. A <c>&lt;name&gt;.vhdx</c> in a pool folder is direct. A
    /// checkpoint disk (<c>.avhdx</c>/<c>.avhd</c> anywhere) or any other disk file under the VHDX root is walked to its
    /// root; if that root is a managed volume, the disk belongs to it through a chain.
    /// </summary>
    public async Task<DiskBinding> BindAsync(string root, AttachedVirtualDisk disk, CancellationToken cancellationToken)
    {
        if (VolumeFiles.TryGetManagedVolume(root, disk.Path, out var direct))
        {
            return new ManagedDisk(direct, disk, null);
        }

        // Plan 07: a shared volume's disk.vhds or its VHD Set member under VhdRoot\_shared\ is never an exclusive
        // volume or a checkpoint chain: unmanaged here, with no Hyper-V call. Every other path is handled as before.
        if (IsUnder(VolumeFiles.SharedFolderPath(root), disk.Path))
        {
            return new UnmanagedDisk(disk);
        }

        if (!CheckpointFiles.IsCheckpointDiskPath(disk.Path) && !IsUnder(root, disk.Path))
        {
            return new UnmanagedDisk(disk);
        }

        switch ((await _chains.ResolveAsync(disk.Path, cancellationToken).ConfigureAwait(false)).Value)
        {
            case DiskChain { IsChained: true } chain when VolumeFiles.TryGetManagedVolume(root, chain.Root, out var key):
                return new ManagedDisk(key, disk, chain.Paths);

            case DiskChainBroken broken:
                // Can't see the whole chain. If any file we did see, or the attached file's name, points at a volume,
                // treat that volume as chained: refusing is safe, guessing "not ours" is not.
                foreach (var path in broken.Paths)
                {
                    if (VolumeFiles.TryGetManagedVolume(root, path, out var seen))
                    {
                        return new ManagedDisk(seen, disk, broken.Paths);
                    }
                }

                return ChildByName(root, disk.Path) is { } claimed ? new ManagedDisk(claimed, disk, broken.Paths) : new UnmanagedDisk(disk);

            default:
                return new UnmanagedDisk(disk);
        }
    }

    /// <summary>
    /// Is <paramref name="key"/> chained right now? Through a disk attached to any of <paramref name="machines"/> (only
    /// <paramref name="onlyVm"/>'s when given), or, unless <paramref name="onlyVm"/> is given, a checkpoint file beside it.
    /// </summary>
    public async Task<ChainCheckResult> CheckAsync(
        string root, VolumeKey key, IEnumerable<VirtualMachine> machines, CancellationToken cancellationToken, Guid? onlyVm = null)
    {
        foreach (var vm in machines.Where(vm => onlyVm is null || vm.Id == onlyVm))
        {
            foreach (var disk in vm.Disks)
            {
                if ((await BindAsync(root, disk, cancellationToken).ConfigureAwait(false)).Value is ManagedDisk { Chain: { } chain } managed
                    && managed.Key == key)
                {
                    return new InCheckpointChain(key, disk.Path, chain, vm.Name);
                }
            }
        }

        if (onlyVm is null)
        {
            var children = (await FindChildrenAsync(root, VolumeFiles.PoolPath(root, key.Pool), cancellationToken).ConfigureAwait(false))
                .Where(c => c.Volume == key)
                .Select(c => c.Path)
                .ToList();
            if (children.Count > 0)
            {
                return new InCheckpointChain(key, null, children, null);
            }
        }

        return new NotInCheckpointChain();
    }

    /// <summary>Checkpoint files (<c>.avhdx</c>/<c>.avhd</c>) directly in a pool folder that descend from a managed volume.</summary>
    public async Task<IReadOnlyList<CheckpointChild>> FindChildrenAsync(string root, string poolPath, CancellationToken cancellationToken)
    {
        var children = new List<CheckpointChild>();
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(poolPath)
                .Where(f => !VolumeFiles.IsReservedFile(Path.GetFileName(f)))
                .Where(CheckpointFiles.IsCheckpointDiskPath)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return children;
        }

        foreach (var file in files)
        {
            switch ((await _chains.ResolveAsync(file, cancellationToken).ConfigureAwait(false)).Value)
            {
                case DiskChain { IsChained: true } chain when VolumeFiles.TryGetManagedVolume(root, chain.Root, out var key):
                    children.Add(new CheckpointChild(key, file, Confirmed: true));
                    break;
                case DiskChainBroken broken:
                    var seen = broken.Paths.Select(p => VolumeFiles.TryGetManagedVolume(root, p, out var k) ? k : (VolumeKey?)null).FirstOrDefault(k => k is not null)
                        ?? ChildByName(root, file);
                    if (seen is { } claimed)
                    {
                        children.Add(new CheckpointChild(claimed, file, Confirmed: false));
                    }

                    break;
            }
        }

        return children;
    }

    /// <summary>The volume a checkpoint file's name claims (same pool folder), if the name has the Hyper-V pattern.</summary>
    private static VolumeKey? ChildByName(string root, string path)
    {
        var folder = Path.GetDirectoryName(VolumeFiles.NormalisePath(path) ?? path);
        if (folder is null || !CheckpointFiles.TryParseChild(Path.GetFileName(path), out var name))
        {
            return null;
        }

        var candidate = Path.Combine(folder, VolumeFiles.DiskFileName(name));
        return VolumeFiles.TryGetManagedVolume(root, candidate, out var key) ? key : null;
    }

    private static bool IsUnder(string root, string path)
    {
        var normalisedRoot = VolumeFiles.NormalisePath(root);
        var normalisedPath = VolumeFiles.NormalisePath(path);
        return normalisedRoot is not null && normalisedPath is not null
            && normalisedPath.StartsWith(normalisedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
