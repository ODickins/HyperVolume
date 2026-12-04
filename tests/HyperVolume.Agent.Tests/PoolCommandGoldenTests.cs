using HyperVolume.Agent.Cli;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// <c>pool</c>'s whole output, plain (a bare <see cref="StringWriter"/>) and coloured (stripped of its SGR codes):
/// the integration guide quotes it, so it must not change by accident.
/// </summary>
public sealed class PoolCommandGoldenTests : IDisposable
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

    private const string BaseConfig = """
        {
          "schemaVersion": 1,
          "Leases": { "TtlSeconds": 120, "RenewIntervalSeconds": 30 },
          "Reconciler": { "IntervalSeconds": 10, "AllowedVmNamePatterns": [ "*" ] },
          "Pools": {
            "Default": { "Enabled": true, "QuotaGB": null },
            "AllowImplicit": true,
            "Overrides": [ { "Name": "prod", "QuotaGB": 100, "VmNamePatterns": [ "prod-*" ] } ]
          },
          "Capacity": { "ReservePercent": 10 }
        }
        """;

    private readonly TempDirectory _temp = new();
    private readonly FakeHyperVHost _hyperV = new();
    private readonly FakeAclVerifier _acl = new();

    public PoolCommandGoldenTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
        WriteConfig(BaseConfig);
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string ConfigPath => ClusterConfigManager.SharedPath(Root);

    private void WriteConfig(string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, json);
    }

    private void Volume(string pool, string name, long virtualBytes)
    {
        var path = Path.Combine(Root, pool, name + ".vhdx");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[1024]);
        _hyperV.VirtualSizes[path] = virtualBytes;
    }

    private void KeyFor(string pool)
    {
        var poolPath = Path.Combine(Root, pool);
        Directory.CreateDirectory(poolPath);
        Directory.CreateDirectory(PoolKeyFiles.KeysFolderFor(poolPath));
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(poolPath, Now.AddDays(-1)).Value);
    }

    internal async Task<CliRun> Pool(CliMode colour, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{JsonSerializer.Serialize(Root)}} } }""");
        var capture = new CliCapture(colour);
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var context = new PoolCommandContext(settingsPath, "hv01", new ManualTimeProvider(Now), () => true, _hyperV, _acl, log, capture.Output, capture.Error, @"CONTOSO\admin1")
        {
            ConfigLockTimeout = TimeSpan.FromSeconds(2),
            QuotaLockTimeout = TimeSpan.FromSeconds(1),
        };
        var code = await PoolCommand.RunAsync(args, context);
        return capture.Result(code, _temp.Path, sink);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task List(CliMode colour)
    {
        Volume("prod", "pvc-a", 3 * GiB);
        Volume("prod", "pvc-b", 5 * GiB);
        KeyFor("prod");
        KeyFor(PoolNames.DefaultFolder);
        Directory.CreateDirectory(Path.Combine(Root, "implicit-one"));
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "set", "prod", "--max-volumes", "9", "--max-volume", "20", "--description", "Production")).ExitCode);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "add", "team", "--suspend")).ExitCode);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "add", "empty-patterns", "--pattern", "ep-*")).ExitCode);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "remove-pattern", "empty-patterns", "ep-*")).ExitCode);

        Golden.Equal(await Pool(colour, "list"), PoolCommand.ExitSuccess, """
            Settings:   <temp>/root/_config/cluster.json
            Implicit:   Pools:AllowImplicit true (a tag naming an unconfigured pool creates it, with no limits)
            VM filter:  Reconciler:AllowedVmNamePatterns *
            Key folder: key folder ACL ok

            _default  (default pool: VMs with no tag and no matching pattern; enabled)
              limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended
              used:        0.00 GiB of virtual size in 0 volume(s)
              patterns:    (the default pool has none)
              key:         key created 2026-12-03 12:00:00Z; no previous key in grace; ACL ok

            prod  (configured: Pools:Overrides[0])
              limits:      quota 100 GiB, max volume 20 GiB, max volumes 9, not suspended
              used:        8.00 GiB of virtual size in 2 volume(s), largest 5.00 GiB; files 0.00 GiB on disk
              patterns:    1. prod-*
              key:         key created 2026-12-03 12:00:00Z; no previous key in grace; ACL ok
              description: Production

            team  (configured: Pools:Overrides[1])
              limits:      quota unlimited, max volume no cap, max volumes no limit, SUSPENDED
              used:        no folder yet (no volumes)
              patterns:    (none: joined only by the Notes tag)
              key:         no key yet (created on first use, or run 'auth init')

            empty-patterns  (configured: Pools:Overrides[2])
              limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended
              used:        no folder yet (no volumes)
              patterns:    (none: joined only by the Notes tag)
              key:         no key yet (created on first use, or run 'auth init')

            implicit-one  (implicit: a folder on disk, not in cluster.json; no limits)
              limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended
              used:        0.00 GiB of virtual size in 0 volume(s)
              patterns:    (none: implicit pool)
              key:         no key yet (created on first use, or run 'auth init')
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task List_WithTheDefaultPoolDisabled_NoImplicitPools_AndNoVmAllowed(CliMode colour)
    {
        WriteConfig(BaseConfig
            .Replace("\"Enabled\": true", "\"Enabled\": false", StringComparison.Ordinal)
            .Replace("\"AllowImplicit\": true", "\"AllowImplicit\": false", StringComparison.Ordinal)
            .Replace("\"AllowedVmNamePatterns\": [ \"*\" ]", "\"AllowedVmNamePatterns\": [ ]", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(Root, "old-team"));
        Directory.CreateDirectory(Path.Combine(Root, "_keys"));

        Golden.Equal(await Pool(colour, "list"), PoolCommand.ExitSuccess, """
            Settings:   <temp>/root/_config/cluster.json
            Implicit:   Pools:AllowImplicit false (only configured pools and the default pool)
            VM filter:  Reconciler:AllowedVmNamePatterns (none: no VM allowed)
            Key folder: key folder ACL ok

            _default  (default pool: VMs with no tag and no matching pattern; DISABLED: such VMs are refused)
              limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended
              used:        no folder yet (no volumes)
              patterns:    (the default pool has none)
              key:         no key yet (created on first use, or run 'auth init')

            prod  (configured: Pools:Overrides[0])
              limits:      quota 100 GiB, max volume no cap, max volumes no limit, not suspended
              used:        no folder yet (no volumes)
              patterns:    1. prod-*
              key:         no key yet (created on first use, or run 'auth init')

            old-team  (implicit: a folder on disk, not in cluster.json; no limits; Pools:AllowImplicit is false, so its VMs are refused)
              limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended
              used:        0.00 GiB of virtual size in 0 volume(s)
              patterns:    (none: implicit pool)
              key:         no key yet (created on first use, or run 'auth init')
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Add(CliMode colour)
    {
        Golden.Equal(await Pool(colour, "add", "Team-A", "--quota", "50", "--pattern", "prod-team-*", "--pattern", "ta-?", "--max-volume", "20", "--max-volumes", "10", "--description", "Team A"),
            PoolCommand.ExitSuccess, """
            Added pool 'team-a' (quota 50 GiB, max volume 20 GiB, max volumes 10, not suspended; patterns prod-team-*, ta-?).
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, """
            WARNING: pool 'prod' comes earlier in Pools:Overrides and its pattern 'prod-*' matches all of the VM names 'prod-team-*' matches: those VMs join 'prod' (the first matching pool wins), unless they carry a 'hypervolume:pool=' tag.
            """);
        Golden.Equal(await Pool(colour, "add", "team-b"), PoolCommand.ExitSuccess, """
            Note: pool 'team-b' has no VM name patterns: VMs join it only with the Notes tag 'hypervolume:pool=team-b' (add patterns with 'pool add-pattern').
            Added pool 'team-b' (quota unlimited, max volume no cap, max volumes no limit, not suspended).
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "add", "PROD"), PoolCommand.ExitFailure, "", """
            Refused: pool 'prod' is already configured. Change it with 'pool set prod …' or 'pool add-pattern prod <pattern>'.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Remove(CliMode colour)
    {
        KeyFor("prod");
        Volume("prod", "pvc-a", GiB);
        Golden.Equal(await Pool(colour, "remove", "prod"), PoolCommand.ExitFailure, "", """
            Refused: pool 'prod' still holds 1 volume(s) in '<temp>/root/prod'.
            Delete their PVCs (or move the workloads) first; a pool is removed only when it's empty. Its folder is never deleted by this command.
            """);

        File.Delete(Path.Combine(Root, "prod", "pvc-a.vhdx"));
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "add", "team")).ExitCode);
        KeyFor("team");
        _hyperV.AddVm("tagged-1", VmState.Running, "hypervolume:pool=team");
        Golden.Equal(await Pool(colour, "remove", "prod"), PoolCommand.ExitSuccess, """
            Note: Pools:AllowImplicit is true, so a VM tagged 'hypervolume:pool=prod' still joins 'prod' as an implicit pool (no limits).
            Removed pool 'prod' from Pools:Overrides. Its folder and key file stay (delete the key with --delete-key).
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "remove", "team", "--delete-key"), PoolCommand.ExitSuccess, """
            Note: Pools:AllowImplicit is true, so a VM tagged 'hypervolume:pool=team' still joins 'team' as an implicit pool (no limits).
            Removed pool 'team' from Pools:Overrides.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            Deleted its key file '<temp>/root/_keys/team.json'. If the pool is used again, run 'auth init --pool team' for a new key.
            """, """
            WARNING: VM(s) on this host carry the tag 'hypervolume:pool=team': tagged-1. While Pools:AllowImplicit is true they keep using 'team' as an implicit pool, and without its key they are refused until 'auth init --pool team' and their cluster's Secret is updated. Retag them first if they belong elsewhere. (VMs on other hosts aren't checked.)
            """);
        Golden.Equal(await Pool(colour, "remove", "nope"), PoolCommand.ExitFailure, "", """
            Refused: 'nope' is not a configured pool (it isn't in Pools:Overrides), so there is nothing to remove.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Set(CliMode colour)
    {
        Volume("prod", "pvc-a", 30 * GiB);
        Volume("prod", "pvc-b", 40 * GiB);
        Golden.Equal(await Pool(colour, "set", "prod", "--quota", "200", "--max-volume", "50", "--description", "Production"), PoolCommand.ExitSuccess, """
            Pool 'prod': quota 100 GiB, max volume no cap, max volumes no limit, not suspended -> quota 200 GiB, max volume 50 GiB, max volumes no limit, not suspended; description 'Production'.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "set", "prod", "--quota", "200"), PoolCommand.ExitSuccess, """
            Pool 'prod' already has these settings (quota 200 GiB, max volume 50 GiB, max volumes no limit, not suspended); nothing changed.
            """, "");
        Golden.Equal(await Pool(colour, "set", "prod", "--quota", "50", "--max-volume", "35", "--max-volumes", "1"), PoolCommand.ExitFailure, "", """
            Refused: pool 'prod' already holds 70.00 GiB of virtual size in 2 volume(s), more than the new quota of 50 GiB.
            Refused: pool 'prod' has a volume of 40.00 GiB, larger than the new per-volume cap of 35 GiB.
            Refused: pool 'prod' already has 2 volumes, more than the new limit of 1.
            Existing volumes are never shrunk or deleted. Free space in the pool first, or add --force to set the limit anyway: it then refuses only new creates and expansions.
            """);
        Golden.Equal(await Pool(colour, "set", "prod", "--quota", "50", "--force"), PoolCommand.ExitSuccess, """
            Pool 'prod': quota 200 GiB, max volume 50 GiB, max volumes no limit, not suspended -> quota 50 GiB, max volume 50 GiB, max volumes no limit, not suspended.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, """
            WARNING: pool 'prod' already holds 70.00 GiB of virtual size in 2 volume(s), more than the new quota of 50 GiB.
            """);
        Golden.Equal(await Pool(colour, "set", "prod", "--suspend", "--quota", "none", "--clear-description"), PoolCommand.ExitSuccess, """
            Pool 'prod' is suspended: new volumes and expansions are refused (poolSuspended); attach, detach and delete still work. Resume with 'pool set prod --resume'.
            Pool 'prod': quota 50 GiB, max volume 50 GiB, max volumes no limit, not suspended -> quota unlimited, max volume 50 GiB, max volumes no limit, SUSPENDED; description cleared.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "set", "--quota", "500", "--max-volumes", "none"), PoolCommand.ExitSuccess, """
            Pool '_default': quota unlimited, max volume no cap, max volumes no limit, not suspended -> quota 500 GiB, max volume no cap, max volumes no limit, not suspended.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "set", "nope", "--quota", "5"), PoolCommand.ExitFailure, "", """
            Refused: pool 'nope' isn't configured; add it with 'pool add nope …' (omit the name to change the default pool).
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Patterns(CliMode colour)
    {
        Golden.Equal(await Pool(colour, "add-pattern", "prod", "prod-k3s-*", "--position", "1"), PoolCommand.ExitSuccess, """
            Added pattern 'prod-k3s-*' to pool 'prod' (patterns now: prod-k3s-*, prod-*).
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "add-pattern", "prod", "PROD-*"), PoolCommand.ExitSuccess, """
            Pool 'prod' already has the pattern 'PROD-*'; nothing changed.
            """, "");
        Golden.Equal(await Pool(colour, "add-pattern", "prod", "x-*", "--position", "9"), PoolCommand.ExitUsage, "", """
            Refused: --position 9 is past the end; pool 'prod' has 2 pattern(s), so use 1 to 3.
            """);
        Golden.Equal(await Pool(colour, "remove-pattern", "prod", "prod-*"), PoolCommand.ExitSuccess, """
            Removed pattern 'prod-*' from pool 'prod'.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "remove-pattern", "prod", "prod-k3s-*"), PoolCommand.ExitSuccess, """
            Note: pool 'prod' has no patterns left: VMs join it only with the Notes tag 'hypervolume:pool=prod'.
            Removed pattern 'prod-k3s-*' from pool 'prod'.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "remove-pattern", "prod", "nope-*"), PoolCommand.ExitFailure, "", """
            Refused: pool 'prod' has no pattern 'nope-*' (it has: none).
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task PatternWarnings(CliMode colour)
    {
        WriteConfig(BaseConfig.Replace("\"AllowedVmNamePatterns\": [ \"*\" ]", "\"AllowedVmNamePatterns\": [ \"k8s-*\", \"prod-*\" ]", StringComparison.Ordinal));

        Golden.Equal(await Pool(colour, "add", "team", "--pattern", "prod-team-*", "--pattern", "dev-*"), PoolCommand.ExitSuccess, """
            Added pool 'team' (quota unlimited, max volume no cap, max volumes no limit, not suspended; patterns prod-team-*, dev-*).
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, """
            WARNING: pool 'prod' comes earlier in Pools:Overrides and its pattern 'prod-*' matches all of the VM names 'prod-team-*' matches: those VMs join 'prod' (the first matching pool wins), unless they carry a 'hypervolume:pool=' tag.
            WARNING: no VM name 'dev-*' matches is allowed by Reconciler:AllowedVmNamePatterns (k8s-*, prod-*): such VMs are refused before any pool is chosen.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task DefaultAndAllowImplicit(CliMode colour)
    {
        Golden.Equal(await Pool(colour, "default", "--disable"), PoolCommand.ExitSuccess, """
            Note: VMs with no pool tag and no matching pattern are now refused (noPool), including any that use the default pool today: their disks stay attached, but new requests fail.
            Default pool disabled.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "default", "--disable"), PoolCommand.ExitSuccess, """
            The default pool is already disabled; nothing changed.
            """, "");
        Golden.Equal(await Pool(colour, "default", "--enable"), PoolCommand.ExitSuccess, """
            Default pool enabled.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "allow-implicit", "false"), PoolCommand.ExitSuccess, """
            Note: a VM whose 'hypervolume:pool=<name>' tag names a pool not in Pools:Overrides is now refused (poolNotAllowed).
            Pools:AllowImplicit set to false.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
        Golden.Equal(await Pool(colour, "allow-implicit", "false"), PoolCommand.ExitSuccess, """
            Pools:AllowImplicit is already false; nothing changed.
            """, "");
        Golden.Equal(await Pool(colour, "allow-implicit", "true"), PoolCommand.ExitSuccess, """
            Pools:AllowImplicit set to true.
            Saved <temp>/root/_config/cluster.json. Creates and resizes use the new limits at once; every agent applies the rest within Agent:ClusterConfigPollSeconds.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Resolve(CliMode colour)
    {
        _hyperV.AddVm("tagged-1", VmState.Running, "owner: x hypervolume:pool=team");

        Golden.Equal(await Pool(colour, "resolve", "--vm", "prod-7"), PoolCommand.ExitSuccess, """
            VM 'prod-7' isn't on this host; assuming no Notes (pass --notes to give them).
            VM 'prod-7' -> pool 'prod', by the first Pools:Overrides pattern that matches its name. Limits: quota 100 GiB, max volume no cap, max volumes no limit, not suspended.
            """, "");
        Golden.Equal(await Pool(colour, "resolve", "--vm", "tagged-1"), PoolCommand.ExitSuccess, """
            Using the Notes of VM 'tagged-1' on this host.
            VM 'tagged-1' -> pool 'team', by its Notes tag 'hypervolume:pool=…'. Limits: quota unlimited, max volume no cap, max volumes no limit, not suspended.
            """, "");
        Golden.Equal(await Pool(colour, "resolve", "--vm", "other", "--notes", ""), PoolCommand.ExitSuccess, """
            VM 'other' -> pool '_default', by no tag and no matching pattern (the default pool). Limits: quota unlimited, max volume no cap, max volumes no limit, not suspended.
            """, "");
        Golden.Equal(await Pool(colour, "resolve", "--vm", "anything", "--notes", "hypervolume:pool=Bad_Name"), PoolCommand.ExitSuccess, """
            VM 'anything' is refused (InvalidPoolName): The VM's pool tag 'hypervolume:pool=Bad_Name' is not a valid pool name: it contains '_'; only a-z, 0-9 and '-' are allowed.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public async Task Usage(CliMode colour)
    {
        Golden.Equal(await Pool(colour, "--help"), PoolCommand.ExitSuccess, """
            Usage (edits <VhdRoot>\_config\cluster.json for every host; omit the pool name for the default pool, never '_default'):
              HyperVolume.Agent.exe pool list                                   Pools, limits, usage, patterns, key state.
              HyperVolume.Agent.exe pool add <name> [--quota <GB>] [--pattern <p>]... [--max-volume <GB>] [--max-volumes <n>]
                                              [--suspend] [--description <text>] [--force]
              HyperVolume.Agent.exe pool remove <name> [--delete-key]             Refused while the pool folder holds volumes.
              HyperVolume.Agent.exe pool add-pattern <name> <pattern> [--position <n>]
              HyperVolume.Agent.exe pool remove-pattern <name> <pattern>
              HyperVolume.Agent.exe pool set [<name>] [--quota <GB|none>] [--max-volume <GB|none>] [--max-volumes <n|none>]
                                              [--suspend|--resume] [--description <text>|--clear-description] [--force]
                                              A lower limit than the pool already uses is refused unless --force.
              HyperVolume.Agent.exe pool resolve --vm <name> [--notes <text>]  Which pool a VM lands in, and why.
              HyperVolume.Agent.exe pool default --enable|--disable
              HyperVolume.Agent.exe pool allow-implicit true|false
            Sizes are GiB of virtual (maximum) disk size. cluster.json must have no comments (the commands rewrite it).
            """, "");
        Golden.Equal(await Pool(colour, "add"), PoolCommand.ExitUsage, "", """
            'pool add' needs a pool name.
            Usage (edits <VhdRoot>\_config\cluster.json for every host; omit the pool name for the default pool, never '_default'):
              HyperVolume.Agent.exe pool list                                   Pools, limits, usage, patterns, key state.
              HyperVolume.Agent.exe pool add <name> [--quota <GB>] [--pattern <p>]... [--max-volume <GB>] [--max-volumes <n>]
                                              [--suspend] [--description <text>] [--force]
              HyperVolume.Agent.exe pool remove <name> [--delete-key]             Refused while the pool folder holds volumes.
              HyperVolume.Agent.exe pool add-pattern <name> <pattern> [--position <n>]
              HyperVolume.Agent.exe pool remove-pattern <name> <pattern>
              HyperVolume.Agent.exe pool set [<name>] [--quota <GB|none>] [--max-volume <GB|none>] [--max-volumes <n|none>]
                                              [--suspend|--resume] [--description <text>|--clear-description] [--force]
                                              A lower limit than the pool already uses is refused unless --force.
              HyperVolume.Agent.exe pool resolve --vm <name> [--notes <text>]  Which pool a VM lands in, and why.
              HyperVolume.Agent.exe pool default --enable|--disable
              HyperVolume.Agent.exe pool allow-implicit true|false
            Sizes are GiB of virtual (maximum) disk size. cluster.json must have no comments (the commands rewrite it).
            """);
        Golden.Equal(await Pool(colour, "set", "_default", "--quota", "5"), PoolCommand.ExitUsage, "", """
            Refused: '_default' would address the ordinary pool 'default', not the default pool.
            The default pool (_default) is selected by omitting the pool name. Pool names can't start with '_' or be 'default'.
            """);
    }


    // ---- Coloured output: setting values highlighted by state (asserted on spans) ----

    private static string Limits(string quota, string maxVolume, string maxVolumes, string suspended) =>
        $"quota {quota}, max volume {maxVolume}, max volumes {maxVolumes}, {suspended}";

    private static string Open(string text) => Golden.Styled(CliStyle.Setting, text);

    private static string SetTo(string text) => Golden.Styled(CliStyle.Value, text);

    [Fact]
    public async Task Coloured_List_OpenSetAndSuspendedValues()
    {
        Volume("prod", "pvc-a", 3 * GiB);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "set", "prod", "--max-volumes", "9", "--max-volume", "20")).ExitCode);
        Assert.Equal(PoolCommand.ExitSuccess, (await Pool(CliMode.Bare, "add", "team", "--suspend")).ExitCode);

        var run = await Pool(CliMode.Colour, "list");

        var label = Golden.Styled(CliStyle.Label, "limits:") + "      ";
        Assert.Contains(label + Limits(Open("unlimited"), Open("no cap"), Open("no limit"), Open("not suspended")), run.Output, StringComparison.Ordinal);
        Assert.Contains(label + Limits(SetTo("100 GiB"), SetTo("20 GiB"), SetTo("9"), Open("not suspended")), run.Output, StringComparison.Ordinal);
        Assert.Contains(label + Limits(Open("unlimited"), Open("no cap"), Open("no limit"), Golden.Styled(CliStyle.WarningText, "SUSPENDED")), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Label, "Implicit:") + "   Pools:AllowImplicit " + Open("true"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Heading, PoolNames.DefaultFolder) + "  (default pool: VMs with no tag and no matching pattern; " + Open("enabled") + ")", run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Label, "patterns:") + "    " + Golden.Styled(CliStyle.Setting, "(none: joined only by the Notes tag)"), run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coloured_List_RestrictingStatesAreWarnings()
    {
        WriteConfig(BaseConfig
            .Replace("\"Enabled\": true", "\"Enabled\": false", StringComparison.Ordinal)
            .Replace("\"AllowImplicit\": true", "\"AllowImplicit\": false", StringComparison.Ordinal)
            .Replace("\"AllowedVmNamePatterns\": [ \"*\" ]", "\"AllowedVmNamePatterns\": [ ]", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(Root, "old-team"));

        var run = await Pool(CliMode.Colour, "list");

        Assert.Contains(Golden.Styled(CliStyle.WarningText, "DISABLED: such VMs are refused"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.WarningText, "(none: no VM allowed)"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Open("no limits") + "; " + Golden.Styled(CliStyle.WarningText, "Pools:AllowImplicit is false, so its VMs are refused"), run.Output, StringComparison.Ordinal);
        Assert.Contains("Pools:AllowImplicit " + Open("false"), run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coloured_Set_StylesBothSidesOfTheChange()
    {
        var run = await Pool(CliMode.Colour, "set", "prod", "--quota", "200", "--max-volume", "50", "--suspend");

        Assert.Contains(
            Limits(SetTo("100 GiB"), Open("no cap"), Open("no limit"), Open("not suspended")) + " -> " + Limits(SetTo("200 GiB"), SetTo("50 GiB"), Open("no limit"), Golden.Styled(CliStyle.WarningText, "SUSPENDED")),
            run.Output, StringComparison.Ordinal);
        // The audit log gets the same words, never SGR codes.
        Assert.Contains(run.Log!.Events, e => e.RenderMessage().Contains("quota 100 GiB, max volume no cap, max volumes no limit, not suspended -> quota 200 GiB", StringComparison.Ordinal));
        Assert.All(run.Log.Events, e => Assert.DoesNotContain("\u001b", e.RenderMessage(), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Coloured_EditsRefusalsAndToggles()
    {
        var added = await Pool(CliMode.Colour, "add", "team", "--quota", "5");
        var refused = await Pool(CliMode.Colour, "add", "team");
        var disabled = await Pool(CliMode.Colour, "default", "--disable");
        var implicitOff = await Pool(CliMode.Colour, "allow-implicit", "false");

        Assert.Contains(Golden.Styled(CliStyle.Success, "Added pool") + " '" + SetTo("team") + "' (" + Limits(SetTo("5 GiB"), Open("no cap"), Open("no limit"), Open("not suspended")), added.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Info, "Note: pool 'team' has no VM name patterns: VMs join it only with the Notes tag 'hypervolume:pool=team' (add patterns with 'pool add-pattern')."), added.Output, StringComparison.Ordinal);
        Assert.StartsWith(Golden.Styled(CliStyle.Error, "Refused:"), refused.Error, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Success, "Default pool ") + Golden.Styled(CliStyle.WarningText, "disabled") + Golden.Styled(CliStyle.Success, "."), disabled.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Success, "Pools:AllowImplicit set to ") + Open("false"), implicitOff.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoColor_GivesThePlainLine()
    {
        using var support = Cli.ConsoleColourSupport.Enable(false, name => name == "NO_COLOR" ? "1" : null, false, false, new AlwaysVt());
        Assert.False(support.Out.Colour);

        var plain = await Pool(support.Out.Colour ? CliMode.Colour : CliMode.Plain, "list");
        var bare = await Pool(CliMode.Bare, "list");

        Assert.DoesNotContain("\u001b", plain.Output, StringComparison.Ordinal);
        Assert.Contains("  limits:      quota unlimited, max volume no cap, max volumes no limit, not suspended", plain.Output, StringComparison.Ordinal);
        Assert.Equal(bare.Output, plain.Output);
    }

    [Fact]
    public async Task Coloured_Resolve_VmNamesAndNotesCantDriveTheConsole()
    {
        var run = await Pool(CliMode.Colour, "resolve", "--vm", "vm\u001b[2J", "--notes", "hypervolume:pool=Bad_Name\u001b[31m");

        Assert.Contains(Golden.Styled(CliStyle.Value, @"vm\u001B[2J"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.ErrorText, "is refused (InvalidPoolName)"), run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[2J", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b[31m", run.Output, StringComparison.Ordinal);
    }

    private sealed class AlwaysVt : Cli.IConsoleVt
    {
        public bool TryEnable(Cli.ConsoleStream stream, out uint originalMode)
        {
            originalMode = 0;
            return true;
        }

        public void Restore(Cli.ConsoleStream stream, uint originalMode)
        {
        }
    }
}
