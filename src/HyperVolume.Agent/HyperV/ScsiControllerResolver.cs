using System.Collections.Concurrent;

namespace HyperVolume.Agent.HyperV;

/// <summary>The properties of a <c>Microsoft:Hyper-V:Synthetic SCSI Controller</c> RASD that matter here.</summary>
public sealed record ScsiControllerSetting(string InstanceId, string? Address, IReadOnlyList<string>? VirtualSystemIdentifiers);

/// <param name="Number">Index of the controller in its VM: ordered by a numeric <c>Address</c>, else WMI's enumeration order (= <c>Get-VMScsiController</c>'s <c>ControllerNumber</c>).</param>
/// <param name="VmbusId">
/// The controller's VMBus device ID as the guest sees it (<c>/sys/bus/vmbus/devices/&lt;id&gt;</c>), from
/// <c>VirtualSystemIdentifiers</c>; null if that is missing or malformed.
/// </param>
public sealed record ScsiController(Guid VmId, string InstanceId, int Number, Guid? VmbusId);

/// <summary>The SCSI controllers of every VM on the host, from one WMI listing.</summary>
public sealed class ScsiControllerIndex
{
    private readonly Dictionary<string, ScsiController> _byInstanceId;
    private readonly ILookup<Guid, ScsiController> _byVm;

    internal ScsiControllerIndex(IEnumerable<ScsiController> controllers)
    {
        var list = controllers.ToList();
        _byInstanceId = list.ToDictionary(c => c.InstanceId, StringComparer.OrdinalIgnoreCase);
        _byVm = list.OrderBy(c => c.Number).ToLookup(c => c.VmId);
    }

    /// <summary>The VM's SCSI controllers in controller-number order.</summary>
    public IReadOnlyList<ScsiController> ForVm(Guid vmId) => [.. _byVm[vmId]];

    /// <summary>
    /// The SCSI controller a disk drive sits on: the drive's <c>Parent</c> when it names a known controller, otherwise
    /// the controller whose InstanceID is the drive's InstanceID without its last two segments
    /// (<c>...\&lt;controller&gt;\&lt;location&gt;\D</c> → <c>...\&lt;controller&gt;</c>). Null if the drive isn't on a
    /// SCSI controller (e.g. IDE on Gen 1).
    /// </summary>
    public ScsiController? Resolve(string driveInstanceId, string? parentInstanceId)
    {
        if (parentInstanceId is not null && _byInstanceId.TryGetValue(parentInstanceId, out var parent))
        {
            return parent;
        }

        return ScsiControllerResolver.ControllerInstanceIdFromDrive(driveInstanceId) is { } prefix
               && _byInstanceId.TryGetValue(prefix, out var byPrefix)
            ? byPrefix
            : null;
    }
}

/// <summary>
/// The single place that maps Hyper-V's SCSI controllers to what the guest sees. Verified on a real host: the
/// controller RASD's <c>VirtualSystemIdentifiers</c> is the guest's VMBus device GUID, and the drive's location is
/// the SCSI LUN. The GUID inside the drive's InstanceID is not visible in the guest; never use it for matching.
/// Used by both the VM listing (inventory, handshake) and attach.
/// </summary>
public sealed class ScsiControllerResolver(ILogger<ScsiControllerResolver> logger)
{
    // Controllers already warned about, so the reconciler's listing every few seconds doesn't repeat the warning.
    private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Numbers each VM's controllers and reads their VMBus IDs. Checkpoint settings (no VM ID) are dropped.</summary>
    public ScsiControllerIndex Index(IEnumerable<ScsiControllerSetting> settings)
    {
        var controllers = settings
            .Select(s => (Setting: s, VmId: OwningVmId(s.InstanceId)))
            .Where(c => c.VmId != Guid.Empty)
            .GroupBy(c => c.VmId)
            .SelectMany(group => group
                // Stable sort: controllers without a numeric Address (Hyper-V leaves it empty on synthetic SCSI
                // controllers) keep WMI's enumeration order, which is the order Get-VMScsiController numbers them in.
                // Never sort by InstanceID: its GUID is random, so that order is arbitrary (verified on a real host).
                .OrderBy(c => int.TryParse(c.Setting.Address, out var address) ? address : int.MaxValue)
                .Select((c, index) => new ScsiController(c.VmId, c.Setting.InstanceId, index, ReadVmbusId(c.VmId, c.Setting))))
            .ToList();
        return new ScsiControllerIndex(controllers);
    }

    private Guid? ReadVmbusId(Guid vmId, ScsiControllerSetting setting)
    {
        var id = NormaliseVmbusId(setting.VirtualSystemIdentifiers);
        if (id is not null)
        {
            _warned.TryRemove(setting.InstanceId, out _);
        }
        else if (_warned.TryAdd(setting.InstanceId, 0))
        {
            logger.LogWarning(
                "SCSI controller {ControllerInstanceId} of VM {VmId} has no usable VirtualSystemIdentifiers ({Value}); its disks are reported without a controller VMBus ID and attaches to it fail with controllerUnresolved",
                setting.InstanceId,
                vmId,
                setting.VirtualSystemIdentifiers is null ? "missing" : $"[{string.Join(", ", setting.VirtualSystemIdentifiers)}]");
        }

        return id;
    }

    /// <summary>
    /// First entry of <c>VirtualSystemIdentifiers</c>, braces stripped, as a GUID (serialised lowercase, e.g.
    /// <c>{39163581-238B-4DDC-BFF0-8769639443FE}</c> → <c>39163581-238b-4ddc-bff0-8769639443fe</c>). Null if the
    /// array is missing or empty, or the entry isn't a GUID.
    /// </summary>
    public static Guid? NormaliseVmbusId(IReadOnlyList<string>? virtualSystemIdentifiers)
    {
        if (virtualSystemIdentifiers is not { Count: > 0 } || virtualSystemIdentifiers[0] is not { } first)
        {
            return null;
        }

        var text = first.Trim();
        if (text.StartsWith('{') && text.EndsWith('}'))
        {
            text = text[1..^1];
        }

        return Guid.TryParseExact(text.ToLowerInvariant(), "D", out var id) && id != Guid.Empty ? id : null;
    }

    /// <summary>
    /// A synthetic disk drive's InstanceID is its controller's InstanceID plus <c>\&lt;location&gt;\D</c>, e.g.
    /// <c>Microsoft:9FB76E3E-...\160A801E-...\0\2\D</c> → <c>Microsoft:9FB76E3E-...\160A801E-...\0</c>.
    /// </summary>
    public static string? ControllerInstanceIdFromDrive(string driveInstanceId)
    {
        var last = driveInstanceId.LastIndexOf('\\');
        if (last <= 0)
        {
            return null;
        }

        var secondLast = driveInstanceId.LastIndexOf('\\', last - 1);
        return secondLast <= 0 || driveInstanceId.IndexOf('\\') == secondLast ? null : driveInstanceId[..secondLast];
    }

    /// <summary>RASD/SASD InstanceIDs look like <c>Microsoft:{vm or checkpoint guid}\{device}\...</c>.</summary>
    public static Guid OwningVmId(string? instanceId)
    {
        const string prefix = "Microsoft:";
        if (instanceId is null || !instanceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty;
        }

        var rest = instanceId.AsSpan(prefix.Length);
        var end = rest.IndexOf('\\');
        return Guid.TryParse(end < 0 ? rest : rest[..end], out var id) ? id : Guid.Empty;
    }
}
