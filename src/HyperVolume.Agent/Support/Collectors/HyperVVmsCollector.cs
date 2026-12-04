using System.Text.Json.Nodes;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hyperv.vms</c> → <c>hyperv\vms.json</c>: the VMs in scope (amendment 7: on the allow-list, assigned to a pool or
/// holding a disk under the VHDX root; every VM with <c>--all-vms</c>), from the snapshot's one listing (the agent's own
/// view: ID, name, state, SCSI disks, checkpoints, slots) plus generation, configuration version, processors and
/// memory from WMI. From Notes only the <c>hypervolume:pool=</c> tokens; disks outside the root by file name only.
/// Dedicated JSON, never the Hyper-V model (it carries the whole Notes and every path). Other VMs are a count.
/// </summary>
public sealed class HyperVVmsCollector : ISupportCollector
{
    public string Name => "hyperv.vms";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout * 2;

    public async Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var scope = await context.VmScopeAsync(cancellationToken).ConfigureAwait(false);
        if (scope.Listing is null)
        {
            if (context.System.Cim.Query(HyperVHostCollector.Namespace, "SELECT Name FROM Msvm_VirtualSystemManagementService").Value is CimNotPresent missing)
            {
                output.Skip($"the Hyper-V role isn't installed ({missing.What})");
                return;
            }

            throw new InvalidOperationException($"the VMs couldn't be listed: {scope.Problem}");
        }

        var settings = ByVm(Collect.Query(context, HyperVHostCollector.Namespace,
            "SELECT VirtualSystemIdentifier, VirtualSystemSubType, Version FROM Msvm_VirtualSystemSettingData WHERE VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'",
            out var settingsProblem), "VirtualSystemIdentifier");
        var processors = ByInstance(Collect.Query(context, HyperVHostCollector.Namespace, "SELECT InstanceID, VirtualQuantity FROM Msvm_ProcessorSettingData", out _));
        var memory = ByInstance(Collect.Query(context, HyperVHostCollector.Namespace,
            "SELECT InstanceID, VirtualQuantity, DynamicMemoryEnabled, Reservation, Limit FROM Msvm_MemorySettingData", out _));

        var root = context.Root.Usable;
        var catalog = context.Catalog;
        var vms = new JsonArray();
        var withVolumes = new List<VmFact>();
        foreach (var vm in scope.InScope)
        {
            var assignment = catalog.Assign(vm.Name, vm.Notes).Value;
            var managed = 0;
            var disks = new JsonArray();
            foreach (var disk in vm.Disks)
            {
                VolumeKey key = default;
                var isManaged = root is not null && VolumeFiles.TryGetManagedVolume(root, disk.Path, out key);
                var underRoot = root is not null && SupportContext.IsUnderRoot(root, disk.Path);
                managed += underRoot ? 1 : 0;
                disks.Add(new JsonObject
                {
                    ["fileName"] = VolumeFiles.FileNameOf(disk.Path),
                    ["controller"] = disk.ControllerNumber,
                    ["location"] = disk.ControllerLocation,
                    ["controllerVmbusId"] = disk.ControllerVmbusId?.ToString("D"),
                    ["underVhdRoot"] = underRoot,
                    ["volume"] = isManaged ? key.ToString() : null,
                });
            }

            var vmJson = new JsonObject
            {
                ["id"] = vm.Id.ToString("D"),
                ["name"] = vm.Name,
                ["state"] = vm.State.ToString(),
                ["enabledState"] = vm.EnabledState,
                ["poolTags"] = new JsonArray([.. PoolTags.Find(vm.Notes).Select(t => (JsonNode)t)]),
                ["pool"] = assignment switch
                {
                    PoolAssigned assigned => new JsonObject { ["name"] = assigned.Pool.Name, ["source"] = assigned.Source.ToString() },
                    PoolRefused refused => new JsonObject { ["refused"] = refused.Reason.ToString(), ["message"] = refused.Message },
                    _ => null,
                },
                ["scsi"] = vm.Scsi is { } scsi ? new JsonObject { ["controllers"] = scsi.ControllerCount, ["usedSlots"] = scsi.UsedSlots, ["freeSlots"] = scsi.FreeSlots } : null,
                ["checkpoints"] = vm.Checkpoints is { } cp ? new JsonObject { ["count"] = cp.Count, ["type"] = cp.Type.ToString() } : null,
                ["disks"] = disks,
            };
            var id = vm.Id.ToString("D");
            if (settings.GetValueOrDefault(id) is { } s)
            {
                vmJson["generation"] = Collect.Text(s, "VirtualSystemSubType");
                vmJson["configurationVersion"] = Collect.Text(s, "Version");
            }

            if (processors.GetValueOrDefault(id) is { } p)
            {
                vmJson["processorCount"] = Collect.Number(p, "VirtualQuantity");
            }

            if (memory.GetValueOrDefault(id) is { } m)
            {
                vmJson["memory"] = Collect.Pick(m, "VirtualQuantity", "DynamicMemoryEnabled", "Reservation", "Limit");
            }

            vms.Add(vmJson);
            if (managed > 0)
            {
                withVolumes.Add(new VmFact(vm.Name, vm.State.ToString(), managed, vm.Checkpoints?.Count, vm.Checkpoints?.Type.ToString()));
            }
        }

        var json = new JsonObject
        {
            ["listedAtUtc"] = Collect.Iso(scope.ListedAtUtc),
            ["scope"] = context.Options.AllVms ? "all VMs (--all-vms)" : "VMs on the allow-list, assigned to a pool, or holding a disk under the VHDX root",
            ["vms"] = vms,
            ["otherVms"] = scope.Others,
        };
        if (settingsProblem is not null)
        {
            json["settingsError"] = settingsProblem;
        }

        json["integrationServicesVersion"] = "not collected";
        output.Json("hyperv/vms.json", json);
        output.Fact(new VmsFact(withVolumes, scope.InScope.Count, scope.Others));
    }

    /// <summary>Rows keyed by the VM GUID in <paramref name="property"/>.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, object?>> ByVm(IReadOnlyList<IReadOnlyDictionary<string, object?>>? rows, string property)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows ?? [])
        {
            if (Collect.Text(row, property) is { } id && Guid.TryParse(id, out var guid))
            {
                result[guid.ToString("D")] = row;
            }
        }

        return result;
    }

    /// <summary>
    /// Settings rows keyed by the VM GUID in their <c>InstanceID</c> (<c>Microsoft:&lt;VM GUID&gt;\…</c>): a VM's realized
    /// settings. A checkpoint's settings carry the checkpoint's GUID instead, so they never match a VM.
    /// </summary>
    private static Dictionary<string, IReadOnlyDictionary<string, object?>> ByInstance(IReadOnlyList<IReadOnlyDictionary<string, object?>>? rows)
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows ?? [])
        {
            var instance = Collect.Text(row, "InstanceID") ?? "";
            const string Prefix = "Microsoft:";
            var end = instance.IndexOf('\\', StringComparison.Ordinal);
            if (instance.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) && end > Prefix.Length
                && Guid.TryParse(instance[Prefix.Length..end], out var guid))
            {
                result.TryAdd(guid.ToString("D"), row);
            }
        }

        return result;
    }
}
