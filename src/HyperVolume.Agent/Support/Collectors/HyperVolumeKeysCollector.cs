using System.Text.Json.Nodes;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Support.Collectors;

/// <summary>
/// <c>hypervolume.keys</c> → <c>hypervolume\keys.json</c>: per pool, metadata only (decision 5): key file present,
/// created, previous key in grace and until when, the key file's and <c>_keys</c>' ACL verdicts in the words
/// <c>auth list</c> prints (<c>AuthCommand.DescribeKey</c> / <c>DescribeKeysFolderAcl</c>, amendment 25), legacy
/// <c>_pool.json</c> present. Never key material, never a hash of it. Skipped when the root isn't available.
/// </summary>
public sealed class HyperVolumeKeysCollector : ISupportCollector
{
    public string Name => "hypervolume.keys";

    public TimeSpan Timeout(SupportContext context) => context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken)
    {
        if (context.Root.Usable is not { } root)
        {
            output.Skip($"the VHDX root isn't available: {context.Root.Problem}");
            return Task.CompletedTask;
        }

        var now = context.Time.GetUtcNow();
        var keysFolder = VolumeFiles.KeysFolderPath(root);
        var problems = new List<string>();
        if (Directory.Exists(keysFolder) && context.Acl.VerifyKeysFolder(keysFolder) is var folderVerdict && folderVerdict.Value is not PoolKeyAclRestricted)
        {
            problems.Add($"{VolumeFiles.KeysFolder}: {SupportFolders.Verdict(folderVerdict)}");
        }

        var folders = SupportFolders.PoolFolders(root) ?? throw new IOException("the VHDX root can't be listed");
        var pools = new JsonArray();
        foreach (var pool in folders)
        {
            var poolPath = VolumeFiles.PoolPath(root, pool);
            var keyPath = PoolKeyFiles.PathFor(poolPath);
            var entry = new JsonObject
            {
                ["pool"] = pool,
                ["keyFilePresent"] = File.Exists(keyPath),
                ["status"] = CliSpan.TextOf(AuthCommand.DescribeKey(poolPath, now, context.Acl)),
            };
            switch (PoolKeyFiles.Read(poolPath).Value)
            {
                case PoolKeyFound { Key: var key }:
                    entry["createdUtc"] = Collect.Iso(key.AuthKeyCreatedUtc);
                    entry["previousKeyInGrace"] = key.PreviousInGrace(now);
                    entry["previousKeyGraceUntilUtc"] = key.PreviousInGrace(now) ? Collect.Iso(key.PreviousAuthKeyExpiresUtc) : null;
                    var acl = context.Acl.Verify(keyPath);
                    entry["acl"] = SupportFolders.Verdict(acl);
                    if (acl.Value is not PoolKeyAclRestricted)
                    {
                        problems.Add($"{pool}: key file ACL {SupportFolders.Verdict(acl)}");
                    }

                    break;
                case PoolKeyMissing:
                    break;
                case PoolKeyUnreadable unreadable:
                    problems.Add($"{pool}: key file unreadable ({unreadable.Reason})");
                    break;
                case PoolKeyBusy busy:
                    entry["busy"] = busy.Reason;
                    break;
            }

            var legacy = File.Exists(Path.Combine(poolPath, VolumeFiles.LegacyPoolKeyFileName));
            entry["legacyPoolJsonPresent"] = legacy;
            if (legacy)
            {
                problems.Add($"{pool}: old {VolumeFiles.LegacyPoolKeyFileName} in the pool folder (not used; delete it)");
            }

            pools.Add(entry);
        }

        var orphans = SupportFolders.Files(keysFolder, "*" + PoolKeyFiles.KeyExtension)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .Where(p => !folders.Contains(p, StringComparer.OrdinalIgnoreCase))
            .ToList();
        output.Json("hypervolume/keys.json", new JsonObject
        {
            ["keysFolder"] = keysFolder,
            ["keysFolderStatus"] = CliSpan.TextOf([AuthCommand.DescribeKeysFolderAcl(keysFolder, context.Acl)]),
            ["pools"] = pools,
            ["keyFilesWithoutPoolFolder"] = new JsonArray([.. orphans.Select(o => (JsonNode)o)]),
        });
        output.Fact(new KeysFact(problems));
        return Task.CompletedTask;
    }
}
