using System.Text.Json.Nodes;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.acls</c> → <c>hypervolume\acls.json</c>: owner, SDDL and readable entries of the VHDX root,
/// <c>_config</c>, <c>_hosts</c>, <c>_keys</c>, <c>_support</c>, each pool folder, each key file (the ACL only: never
/// the content), <c>%ProgramData%\HyperVolume</c>, agent.json, the logs folder and the local support folder; plus the
/// agent's own verdicts (<c>VerifyKeysFolder</c> for <c>_keys</c> and the support folders, <c>Verify</c> per key file).
/// </summary>
public sealed class HyperVolumeAclsCollector : ISupportCollector
{
    public string Name => "hypervolume.acls";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        var entries = new JsonArray();
        if (context.Root.Usable is { } root)
        {
            Add(context, entries, "VhdRoot", root);
            Add(context, entries, VolumeFiles.ConfigFolder, VolumeFiles.ConfigFolderPath(root));
            Add(context, entries, VolumeFiles.HostsFolder, VolumeFiles.HostsFolderPath(root));
            Add(context, entries, VolumeFiles.KeysFolder, VolumeFiles.KeysFolderPath(root), folderVerdict: true);
            Add(context, entries, VolumeFiles.SupportFolder, VolumeFiles.SupportFolderPath(root), folderVerdict: true);
            foreach (var pool in SupportFolders.PoolFolders(root) ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                Add(context, entries, $"pool {pool}", VolumeFiles.PoolPath(root, pool));
            }

            foreach (var keyFile in SupportFolders.Files(VolumeFiles.KeysFolderPath(root), "*" + PoolKeyFiles.KeyExtension))
            {
                Add(context, entries, $"key file {Path.GetFileName(keyFile)}", keyFile, fileVerdict: true);
            }
        }
        else
        {
            output.Note($"VHDX root ACLs not read: {context.Root.Problem}");
        }

        Add(context, entries, "ProgramData\\HyperVolume", context.DataDirectory);
        Add(context, entries, "agent.json", context.SettingsPath);
        Add(context, entries, "logs folder", context.AgentSettings.Logging.Directory);
        Add(context, entries, "local support folder", SupportPaths.LocalFolder(context.DataDirectory), folderVerdict: true);
        output.Json("hypervolume/acls.json", new JsonObject { ["paths"] = entries });
        return Task.CompletedTask;
    }

    private static void Add(SupportContext context, JsonArray entries, string label, string path, bool folderVerdict = false, bool fileVerdict = false)
    {
        var entry = new JsonObject { ["what"] = label, ["path"] = path };
        switch (context.System.Acls.Read(path).Value)
        {
            case SupportAcl acl:
                entry["owner"] = acl.Owner;
                entry["ownerSid"] = acl.OwnerSid;
                entry["protected"] = acl.Protected;
                entry["sddl"] = acl.Sddl;
                entry["entries"] = new JsonArray([.. acl.Entries.Select(e => (JsonNode)new JsonObject
                {
                    ["principal"] = e.Principal,
                    ["sid"] = e.Sid,
                    ["type"] = e.Type,
                    ["rights"] = e.Rights,
                    ["inherited"] = e.Inherited,
                    ["inheritance"] = e.Inheritance,
                })]);
                if (folderVerdict)
                {
                    entry["agentVerdict"] = SupportFolders.Verdict(context.Acl.VerifyKeysFolder(path));
                }
                else if (fileVerdict)
                {
                    entry["agentVerdict"] = SupportFolders.Verdict(context.Acl.Verify(path));
                }

                break;
            case SupportAclMissing:
                entry["missing"] = true;
                break;
            case SupportAclUnreadable unreadable:
                entry["unreadable"] = unreadable.Reason;
                break;
        }

        entries.Add(entry);
    }
}
