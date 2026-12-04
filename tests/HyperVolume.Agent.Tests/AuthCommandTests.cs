using System.Security.AccessControl;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using Microsoft.Extensions.Logging;

namespace HyperVolume.Agent.Tests;

public sealed class AuthCommandTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _clock = new(Now);
    private readonly FakeAclVerifier _acl = new();
    private readonly PlainPoolFolderCreator _creator = new();

    public AuthCommandTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string PoolPath(string folder) => Path.Combine(Root, folder);

    private string KeysFolder => Path.Combine(Root, "_keys");

    /// <summary>A pool folder and <c>_keys</c>, without a key (for tests that write a key file by hand).</summary>
    private void PoolFolderAndKeysFolder(string folder)
    {
        Directory.CreateDirectory(PoolPath(folder));
        Directory.CreateDirectory(KeysFolder);
    }

    private sealed record CommandRun(int ExitCode, string Output, string Error, ListLogSink Log)
    {
        public IEnumerable<string> LogMessages => Log.Events.Select(e => e.RenderMessage());
    }

    private CommandRun Auth(bool elevated, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{System.Text.Json.JsonSerializer.Serialize(Root)}} } }""");
        var output = new StringWriter();
        var error = new StringWriter();
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = AuthCommand.Run(args, new AuthCommandContext(settingsPath, "hv01", _clock, () => elevated, _creator, _acl, log, output, error, @"CONTOSO\admin1"));
        return new CommandRun(code, output.ToString(), error.ToString(), sink);
    }

    private CommandRun Auth(params string[] args) => Auth(true, args);

    [Fact]
    public void Init_DefaultsToTheDefaultPool_AndIsIdempotent()
    {
        var first = Auth("init");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));
        var second = Auth("init");

        Assert.Equal(AuthCommand.ExitSuccess, first.ExitCode);
        Assert.Equal(AuthCommand.ExitSuccess, second.ExitCode);
        Assert.Contains("already has a key", second.Output, StringComparison.Ordinal);
        Assert.Equal(key, TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder)));
        Assert.Equal([PoolPath(PoolNames.DefaultFolder), KeysFolder], _creator.Created); // _keys with the restricted creator too
        Assert.Equal(Path.Combine(KeysFolder, "_default.json"), PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder)));
        Assert.True(File.Exists(Path.Combine(KeysFolder, "_default.json")));
        Assert.False(File.Exists(Path.Combine(PoolPath(PoolNames.DefaultFolder), "_pool.json")));
        Assert.Single(_acl.Checked);
        Assert.DoesNotContain(key, first.Output + second.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Init_StillCreatesAKey_InAPoolFolderInUse_WhoseKeyFileWasLost()
    {
        // R2-005: the agent no longer does this on its own; 'auth init' is how an admin replaces a lost key.
        Directory.CreateDirectory(PoolPath("cluster-a"));
        File.WriteAllText(Path.Combine(PoolPath("cluster-a"), "pvc-a.vhdx"), "");

        var run = Auth("init", "--pool", "cluster-a");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath("cluster-a")).Value);
    }

    [Fact]
    public void Init_NormalisesThePoolName()
    {
        Assert.Equal(AuthCommand.ExitSuccess, Auth("init", "--pool", " Prod-K3s ").ExitCode);

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath("prod-k3s")).Value);
        Assert.Equal(AuthCommand.ExitUsage, Auth("init", "--pool", "con").ExitCode);
    }

    [Theory]
    [InlineData("init", "_default")]
    [InlineData("init", "default")]
    [InlineData("init", "DEFAULT")]
    [InlineData("init", "__default")]
    [InlineData("init", "_prod")]
    [InlineData("show-key", "_default")]
    [InlineData("rotate-key", "default", "--confirm")]
    public void PoolValues_ThatWouldAddressTheOrdinaryPoolDefault_OrStartWithUnderscore_AreRefused(string verb, string pool, params string[] extra)
    {
        // AUTH-008: '--pool _default' silently addressed an ordinary pool 'default', not the default pool.
        Auth("init");
        var defaultKey = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));

        var run = Auth([verb, "--pool", pool, .. extra]);

        Assert.Equal(AuthCommand.ExitUsage, run.ExitCode);
        Assert.Contains("omitting --pool", run.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(PoolPath("default")));
        Assert.False(Directory.Exists(PoolPath("prod")));
        Assert.DoesNotContain(defaultKey, run.Output, StringComparison.Ordinal);
        Assert.Equal(defaultKey, TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder)));
    }

    [Fact]
    public void ShowKey_PrintsKeyCreatedAndKubectlExample_ForTheDefaultPool()
    {
        Auth("init");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));

        var run = Auth("show-key");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Contains(key, run.Output, StringComparison.Ordinal);
        Assert.Contains("2026-12-02", run.Output, StringComparison.Ordinal);
        Assert.Contains("kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(run.LogMessages, m => m.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void ShowAndRotate_NeverPutTheKeyOnASuggestedCommandLine()
    {
        // R2-009: '--from-literal=authKey=<key>' put the key into shell history and the process list.
        Auth("init");
        var shown = Auth("show-key");
        var rotated = Auth("rotate-key", "--confirm");
        var newKey = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));

        foreach (var (run, key) in new[] { (shown, Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(PoolNames.DefaultFolder)).Value).Key.PreviousAuthKey!), (rotated, newKey) })
        {
            Assert.DoesNotContain("--from-literal", run.Output, StringComparison.Ordinal);
            Assert.Contains("--from-file=authKey=./authKey", run.Output, StringComparison.Ordinal);
            Assert.Contains("umask 077", run.Output, StringComparison.Ordinal);
            Assert.Contains("rm authKey", run.Output, StringComparison.Ordinal);
            var keyLines = run.Output.Split('\n').Where(l => l.Contains(key, StringComparison.Ordinal)).ToList();
            Assert.Equal(["Key:      " + key], keyLines.Select(l => l.TrimEnd('\r')));
        }

        Assert.Contains("kubectl apply -f -", rotated.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowKey_IsAuditLogged_WithPoolHostAndUser_ButNeverTheKey()
    {
        // R2-009: disclosing a key left no trace in the agent log.
        Auth("init", "--pool", "cluster-a");
        var key = TestKeys.KeyIn(PoolPath("cluster-a"));

        var run = Auth("show-key", "--pool", "cluster-a");

        var logged = Assert.Single(run.Log.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Information, logged.Level);
        var text = logged.RenderMessage();
        Assert.Contains("cluster-a", text, StringComparison.Ordinal);
        Assert.Contains("hv01", text, StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\admin1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(key[..8], text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("unknown")]
    public void ShowKey_OfAKeyTheAgentDoesntTrust_IsRefused_WithTheReasonAndTheRotateAdvice(string acl)
    {
        // R3-007: show-key printed a possibly planted key that the agent refuses anyway.
        Auth("init", "--pool", "cluster-a");
        var key = TestKeys.KeyIn(PoolPath("cluster-a"));
        _acl.Result = AclOf(acl);

        var run = Auth("show-key", "--pool", "cluster-a");

        Assert.Equal(AuthCommand.ExitUsage, run.ExitCode);
        Assert.DoesNotContain(key, run.Output + run.Error, StringComparison.Ordinal);
        Assert.Contains(acl == "unsafe" ? @"CONTOSO\mallory (owner)" : "access denied", run.Error, StringComparison.Ordinal);
        Assert.Contains("auth rotate-key --pool cluster-a --confirm --grace-minutes 0", run.Error, StringComparison.Ordinal);
        Assert.Contains("--force", run.Error, StringComparison.Ordinal);
        Assert.Empty(run.Log.Events);
        Assert.Contains(PoolKeyFiles.PathFor(PoolPath("cluster-a")), _acl.CheckedByHandle); // the same check as the agent's
    }

    [Fact]
    public void ShowKey_OfAKeyTheAgentDoesntTrust_WithForce_PrintsIt_WithAProminentWarning_AndAuditsIt()
    {
        Auth("init");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));
        _acl.Result = AclOf("unsafe");

        var run = Auth("show-key", "--force");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("Key:      " + key, run.Output, StringComparison.Ordinal);
        Assert.Contains("WARNING", run.Error, StringComparison.Ordinal);
        Assert.Contains("does NOT trust this key", run.Error, StringComparison.Ordinal);
        Assert.Contains("--grace-minutes 0", run.Error, StringComparison.Ordinal);
        var logged = Assert.Single(run.Log.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, logged.Level);
        Assert.Contains("--force", logged.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(key[..8], logged.RenderMessage(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShowKey_OfAKeyOthersCanRead_PrintsIt_WithAWarning()
    {
        // The agent still uses a key that others can only read (logged at Error), so it is shown, with the advice.
        Auth("init");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));
        _acl.Result = AclOf("tooOpen");

        var run = Auth("show-key");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Contains(key, run.Output, StringComparison.Ordinal);
        Assert.Contains(@"WARNING: pool _default's key file is readable by BUILTIN\Users", run.Error, StringComparison.Ordinal);
        Assert.Contains("--grace-minutes 0", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void ShowKey_OfATrustedKey_HasNoWarning()
    {
        Auth("init");

        var run = Auth("show-key");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Empty(run.Error);
    }

    [Fact]
    public void ShowKey_WithoutAKey_Fails()
    {
        Assert.Equal(AuthCommand.ExitFailure, Auth("show-key", "--pool", "nothing").ExitCode);
    }

    [Fact]
    public void RotateKey_WithoutConfirm_IsRefused_AndChangesNothing()
    {
        Auth("init");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));

        var run = Auth("rotate-key");

        Assert.Equal(AuthCommand.ExitUsage, run.ExitCode);
        Assert.Contains("--confirm", run.Error, StringComparison.Ordinal);
        Assert.Equal(key, TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder)));
        Assert.Empty(run.Log.Events);
    }

    [Fact]
    public void RotateKey_KeepsThePreviousKeyForTheGracePeriod_LogsAWarningWithoutKeys_AndLeavesOtherPoolsAlone()
    {
        Auth("init", "--pool", "cluster-a");
        Auth("init", "--pool", "cluster-b");
        var oldA = TestKeys.KeyIn(PoolPath("cluster-a"));
        var keyB = TestKeys.KeyIn(PoolPath("cluster-b"));

        var run = Auth("rotate-key", "--pool", "cluster-a", "--confirm", "--grace-minutes", "30");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        var a = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath("cluster-a")).Value).Key;
        Assert.NotEqual(oldA, a.AuthKey);
        Assert.Equal(oldA, a.PreviousAuthKey);
        Assert.Equal(Now.AddMinutes(30), a.PreviousAuthKeyExpiresUtc);
        Assert.Contains(a.AuthKey, run.Output, StringComparison.Ordinal);
        Assert.Equal(keyB, TestKeys.KeyIn(PoolPath("cluster-b")));
        var logged = Assert.Single(run.Log.Events);
        Assert.Equal(Serilog.Events.LogEventLevel.Warning, logged.Level);
        Assert.Contains("cluster-a", logged.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains(@"CONTOSO\admin1", logged.RenderMessage(), StringComparison.Ordinal);
        Assert.Contains("hv01", logged.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(oldA, logged.RenderMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(a.AuthKey, logged.RenderMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void RotateKey_DefaultsToSixtyMinutesGrace_OnTheDefaultPool()
    {
        Auth("init");

        Assert.Equal(AuthCommand.ExitSuccess, Auth("rotate-key", "--confirm").ExitCode);

        Assert.Equal(Now.AddMinutes(60), Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(PoolNames.DefaultFolder)).Value).Key.PreviousAuthKeyExpiresUtc);
    }

    [Fact]
    public void RotateKey_AgainWithinTheGracePeriod_IsRefused_UnlessForced()
    {
        // AUTH-007: a second rotation silently dropped the previous key that nodes might still be using.
        Auth("init");
        Assert.Equal(AuthCommand.ExitSuccess, Auth("rotate-key", "--confirm").ExitCode);
        var path = PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder));
        var afterFirst = File.ReadAllText(path);
        _clock.Advance(TimeSpan.FromMinutes(10));

        var refused = Auth("rotate-key", "--confirm");

        Assert.Equal(AuthCommand.ExitUsage, refused.ExitCode);
        Assert.Contains("2026-12-02 13:00:00Z", refused.Error, StringComparison.Ordinal);
        Assert.Contains("--force", refused.Error, StringComparison.Ordinal);
        Assert.Equal(afterFirst, File.ReadAllText(path));
        Assert.Empty(refused.Log.Events);

        var current = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(PoolNames.DefaultFolder)).Value).Key.AuthKey;
        var forced = Auth("rotate-key", "--confirm", "--force");

        Assert.Equal(AuthCommand.ExitSuccess, forced.ExitCode);
        Assert.Equal(current, Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(PoolNames.DefaultFolder)).Value).Key.PreviousAuthKey);
        Assert.Contains("no longer accepted", forced.Output, StringComparison.Ordinal);
        Assert.Equal(2, forced.Log.Events.Count(e => e.Level == Serilog.Events.LogEventLevel.Warning));
    }

    public static TheoryData<string> UntrustedAcls => ["unsafe", "tooOpen", "unknown"];

    private static PoolKeyAclResult AclOf(string kind) => kind switch
    {
        "unsafe" => new PoolKeyAclUnsafe([@"CONTOSO\mallory (owner)"]),
        "tooOpen" => new PoolKeyAclTooOpen([@"BUILTIN\Users"]),
        _ => new PoolKeyAclUnknown("access denied"),
    };

    [Theory]
    [MemberData(nameof(UntrustedAcls))]
    public void RotateKey_WithAGracePeriod_IsRefused_WhileTheKeyFilesAclIsntRestricted(string acl)
    {
        // R3-002: a grace period keeps the current key, which others could have planted or read, valid as the previous key.
        Auth("init");
        var path = PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder));
        var before = File.ReadAllText(path);
        _acl.Result = AclOf(acl);

        foreach (var run in new[] { Auth("rotate-key", "--confirm"), Auth("rotate-key", "--confirm", "--grace-minutes", "5", "--force") })
        {
            Assert.Equal(AuthCommand.ExitUsage, run.ExitCode);
            Assert.Contains("may be known to someone else", run.Error, StringComparison.Ordinal);
            Assert.Contains("auth rotate-key --confirm --grace-minutes 0", run.Error, StringComparison.Ordinal);
            Assert.Contains("--force", run.Error, StringComparison.Ordinal);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Empty(run.Log.Events);
        }
    }

    [Theory]
    [MemberData(nameof(UntrustedAcls))]
    public void RotateKey_WithNoGracePeriod_DropsTheUntrustedKeyAtOnce(string acl)
    {
        Auth("init", "--pool", "cluster-a");
        var old = TestKeys.KeyIn(PoolPath("cluster-a"));
        _acl.Result = AclOf(acl);

        var run = Auth("rotate-key", "--pool", "cluster-a", "--confirm", "--grace-minutes", "0");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        var key = Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath("cluster-a")).Value).Key;
        Assert.NotEqual(old, key.AuthKey);
        Assert.Null(key.PreviousAuthKey);
        Assert.Contains("previous key is no longer accepted", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void RotateKey_WithAGracePeriod_StillWorks_WhenTheAclIsRestricted()
    {
        Auth("init");
        Assert.Equal(AuthCommand.ExitSuccess, Auth("rotate-key", "--confirm", "--grace-minutes", "15").ExitCode);
        Assert.NotNull(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(PoolNames.DefaultFolder)).Value).Key.PreviousAuthKey);
    }

    [Fact]
    public void UntrustedKeyAdvice_SaysToRotateWithoutGrace_ForThePool()
    {
        Assert.Contains("'HyperVolume.Agent.exe auth rotate-key --confirm --grace-minutes 0'", AuthCommand.UntrustedKeyAdvice(PoolNames.DefaultFolder), StringComparison.Ordinal);
        Assert.Contains("'HyperVolume.Agent.exe auth rotate-key --pool cluster-a --confirm --grace-minutes 0'", AuthCommand.UntrustedKeyAdvice("cluster-a"), StringComparison.Ordinal);
        Assert.Contains("--force", AuthCommand.UntrustedKeyAdvice("cluster-a"), StringComparison.Ordinal);
    }

    [Fact]
    public void RotateKey_AfterTheGracePeriod_NeedsNoForce()
    {
        Auth("init");
        Auth("rotate-key", "--confirm", "--grace-minutes", "30");
        _clock.Advance(TimeSpan.FromMinutes(30));

        Assert.Equal(AuthCommand.ExitSuccess, Auth("rotate-key", "--confirm").ExitCode);
    }

    [Fact]
    public void List_ShowsPoolsCreationAndGrace_ButNeverKeys()
    {
        Auth("init");
        Auth("init", "--pool", "cluster-a");
        Auth("rotate-key", "--pool", "cluster-a", "--confirm");
        Directory.CreateDirectory(PoolPath("no-key-yet"));
        var keys = new[] { PoolNames.DefaultFolder, "cluster-a" }
            .Select(p => Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(PoolPath(p)).Value).Key)
            .SelectMany(k => new[] { k.AuthKey, k.PreviousAuthKey })
            .OfType<string>()
            .ToList();

        var run = Auth("list");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        var lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, l => l.StartsWith("_default", StringComparison.Ordinal) && l.Contains("no previous key in grace", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("cluster-a", StringComparison.Ordinal) && l.Contains("previous key in grace until", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("no-key-yet", StringComparison.Ordinal) && l.Contains("no key", StringComparison.Ordinal));
        Assert.All(keys, k => Assert.DoesNotContain(k, run.Output, StringComparison.Ordinal));
    }

    [Fact]
    public void List_ReportsEachKeyFilesAcl()
    {
        Auth("init");
        _acl.Result = new PoolKeyAclTooOpen(["BUILTIN\\Users"]);

        var run = Auth("list");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Contains("ACL TOO OPEN: BUILTIN\\Users", run.Output, StringComparison.Ordinal);
        Assert.Contains("key folder ACL ok", run.Output, StringComparison.Ordinal);
        Assert.Equal([KeysFolder], _acl.FoldersChecked.Distinct()); // never the pool folder (Hyper-V re-permissions it)
    }

    [Fact]
    public void List_ReportsAnUnsafeKeyFile()
    {
        // R2-004: a key file others can modify is not trusted.
        Auth("init");
        _acl.Result = new PoolKeyAclUnsafe(["S-1-5-21-1-2-3-1001 (owner)"]);

        var run = Auth("list");

        Assert.Contains("ACL UNSAFE, key not trusted (requests refused): S-1-5-21-1-2-3-1001 (owner)", run.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unsafe", "KEY FOLDER ACL UNSAFE, keys not trusted (requests refused): S-1-5-21-1-2-3-1001 (owner), NT AUTHORITY\\Authenticated Users")]
    [InlineData("open", "KEY FOLDER ACL TOO OPEN: BUILTIN\\Users")]
    [InlineData("unknown", "key folder ACL unknown, keys not trusted (requests refused): access denied (test)")]
    public void List_ShowsTheKeysFolderVerdict_OnEveryPoolsLine(string problem, string expected)
    {
        Auth("init");
        Auth("init", "--pool", "cluster-a");
        _acl.FolderResult = problem switch
        {
            "unsafe" => new PoolKeyAclUnsafe(["S-1-5-21-1-2-3-1001 (owner)", "NT AUTHORITY\\Authenticated Users"]),
            "open" => new PoolKeyAclTooOpen(["BUILTIN\\Users"]),
            _ => new PoolKeyAclUnknown("access denied (test)"),
        };

        var run = Auth("list");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        var lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Count(l => l.Contains(expected, StringComparison.Ordinal)));
    }

    [Fact]
    public void List_BeforeAnyKey_SaysThereIsNoKeyFolderYet_AndNeverListsKeysAsAPool()
    {
        Directory.CreateDirectory(PoolPath("cluster-a"));

        var run = Auth("list");

        Assert.Contains("no key folder yet", run.Output, StringComparison.Ordinal);
        Auth("init");
        Assert.DoesNotContain(Auth("list").Output.Split('\n'), l => l.StartsWith("_keys", StringComparison.Ordinal));
        Directory.CreateDirectory(Path.Combine(Root, Volumes.VolumeFiles.SupportFolder, "HV01_20261204T104102345Z"));
        Assert.DoesNotContain(Volumes.VolumeFiles.SupportFolder, Auth("list").Output, StringComparison.Ordinal);
    }

    [Fact]
    public void List_MentionsALegacyPoolJson_WhichIsNeverRead()
    {
        Auth("init");
        File.WriteAllText(Path.Combine(PoolPath(PoolNames.DefaultFolder), "_pool.json"), """{ "authKey": "legacy-key-0000", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""");

        var run = Auth("list");

        var line = Assert.Single(run.Output.Split('\n'), l => l.StartsWith("_default", StringComparison.Ordinal));
        Assert.Contains("old _pool.json in the pool folder is not used (delete it)", line, StringComparison.Ordinal);
        Assert.Contains("key created 2026-12-02", line, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy-key", run.Output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("unknown")]
    public void ShowKey_InAnUntrustedKeysFolder_IsRefused_AndRotateNeedsNoGrace(string problem)
    {
        // The same trust check as the agent's (R3-007): a key in a _keys others can write to may be planted.
        Auth("init");
        _acl.FolderResult = problem == "unsafe" ? new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"]) : new PoolKeyAclUnknown("access denied (test)");
        var key = TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder));

        var show = Auth("show-key");
        var rotate = Auth("rotate-key", "--confirm");

        Assert.Equal(AuthCommand.ExitUsage, show.ExitCode);
        Assert.Contains("key folder", show.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(key, show.Output + show.Error, StringComparison.Ordinal);
        Assert.Equal(AuthCommand.ExitUsage, rotate.ExitCode);
        Assert.Contains("--grace-minutes 0", rotate.Error, StringComparison.Ordinal);
        Assert.Equal(key, TestKeys.KeyIn(PoolPath(PoolNames.DefaultFolder)));
        Assert.Equal(AuthCommand.ExitSuccess, Auth("rotate-key", "--confirm", "--grace-minutes", "0").ExitCode);
    }

    [Fact]
    public void Init_ReportsAnUnsafeKeysFolder()
    {
        _acl.FolderResult = new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"]);

        var run = Auth("init");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        Assert.Contains($"ERROR: {KeysFolder} can be modified or is owned by CONTOSO\\mallory (owner)", run.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("init")]
    [InlineData("show-key")]
    [InlineData("rotate-key", "--confirm")]
    [InlineData("list")]
    public void EveryVerb_NeedsElevation(params string[] args)
    {
        var run = Auth(false, args);

        Assert.Equal(AuthCommand.ExitFailure, run.ExitCode);
        Assert.Contains("elevated", run.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(PoolPath(PoolNames.DefaultFolder)));
    }

    [Fact]
    public void RootWithoutMarker_IsRefused_AndNothingIsCreated()
    {
        File.Delete(VhdRootMarker.PathFor(Root));

        Assert.Equal(AuthCommand.ExitFailure, Auth("init").ExitCode);
        Assert.False(Directory.Exists(PoolPath(PoolNames.DefaultFolder)));
    }

    [Theory]
    [InlineData]
    [InlineData("bogus")]
    [InlineData("init", "--confirm")]
    [InlineData("list", "--pool", "x")]
    [InlineData("rotate-key", "--confirm", "--grace-minutes", "-5")]
    [InlineData("rotate-key", "--confirm", "--grace-minutes", "lots")]
    [InlineData("show-key", "--pool")]
    public void BadArguments_AreUsageErrors(params string[] args)
    {
        Assert.Equal(AuthCommand.ExitUsage, Auth(args).ExitCode);
    }

    private const string DuplicateKeyFile = """{ "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", "authKey": "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2b", "authKeyCreatedUtc": "2026-12-02T12:00:00Z" }""";

    [Fact]
    public void List_WithAPoolWhoseKeyFileHasADuplicateProperty_ListsEveryPool()
    {
        Auth("init", "--pool", "good");
        PoolFolderAndKeysFolder("bad");
        File.WriteAllText(PoolKeyFiles.PathFor(PoolPath("bad")), DuplicateKeyFile);

        var run = Auth("list");

        Assert.Equal(AuthCommand.ExitSuccess, run.ExitCode);
        var lines = run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(lines, l => l.StartsWith("bad", StringComparison.Ordinal) && l.Contains("UNREADABLE", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("good", StringComparison.Ordinal) && l.Contains("key created", StringComparison.Ordinal));
        Assert.DoesNotContain("0f3c2a9e", run.Output + run.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("show-key")]
    [InlineData("rotate-key", "--confirm")]
    public void ShowAndRotate_OnADuplicatePropertyKeyFile_FailCleanly_AndChangeNothing(params string[] args)
    {
        PoolFolderAndKeysFolder(PoolNames.DefaultFolder);
        File.WriteAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder)), DuplicateKeyFile);

        var run = Auth(args);

        Assert.Equal(AuthCommand.ExitFailure, run.ExitCode);
        Assert.Contains("unreadable", run.Error, StringComparison.Ordinal);
        Assert.Equal(DuplicateKeyFile, File.ReadAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder))));
    }

    [Fact]
    public void Init_OnUnreadableKey_FailsAndNeverReplacesIt()
    {
        PoolFolderAndKeysFolder(PoolNames.DefaultFolder);
        File.WriteAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder)), "garbage");

        Assert.Equal(AuthCommand.ExitFailure, Auth("init").ExitCode);
        Assert.Equal(AuthCommand.ExitFailure, Auth("rotate-key", "--confirm").ExitCode);
        Assert.Equal("garbage", File.ReadAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder))));
    }

    /// <summary>Makes a folder refuse new files: chmod 555 on Linux, a Deny ACE for the current user on Windows.</summary>
    private static Action DenyNewFiles(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(folder);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return () =>
            {
                var restored = info.GetAccessControl();
                restored.RemoveAccessRule(rule);
                info.SetAccessControl(restored);
            };
        }

        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return () =>
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(folder, mode);
            }
        };
    }

    [Fact]
    public void RotateKey_WhenTheNewKeyCantBeWritten_SaysTheKeyIsUnchanged_AndNeverToRemoveTheFile()
    {
        // R2-003: a failed write was reported as "the key file is unreadable ... fix or remove it by hand"; removing it
        // makes the agent mint a new key and locks the whole pool out.
        Assert.Equal(AuthCommand.ExitSuccess, Auth("init").ExitCode);
        var poolPath = PoolPath(PoolNames.DefaultFolder);
        var key = TestKeys.KeyIn(poolPath);
        var before = File.ReadAllText(PoolKeyFiles.PathFor(poolPath));

        var restore = DenyNewFiles(KeysFolder);
        CommandRun run;
        try
        {
            run = Auth("rotate-key", "--confirm");
        }
        finally
        {
            restore();
        }

        Assert.Equal(AuthCommand.ExitFailure, run.ExitCode);
        Assert.DoesNotContain("unreadable", run.Error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("remove", run.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NOT rotated", run.Error, StringComparison.Ordinal);
        Assert.Contains("intact", run.Error, StringComparison.Ordinal);
        Assert.Equal(key, TestKeys.KeyIn(poolPath));
        Assert.Equal(before, File.ReadAllText(PoolKeyFiles.PathFor(poolPath)));
        Assert.DoesNotContain(run.LogMessages, m => m.Contains("rotated", StringComparison.Ordinal));
    }

    [Fact]
    public void UnreadableKeyFile_AdviceNeverSaysToRemoveIt()
    {
        PoolFolderAndKeysFolder(PoolNames.DefaultFolder);
        File.WriteAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder)), "garbage");

        foreach (var run in new[] { Auth("init"), Auth("rotate-key", "--confirm") })
        {
            Assert.DoesNotContain("remove", run.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Don't delete it", run.Error, StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Skipped unless the test process is elevated: the restricted ACL (SYSTEM + Administrators) only lets a
/// process write into the folder with an unfiltered Administrators token, exactly like the agent service.
/// </summary>
public sealed class ElevatedFactAttribute : FactAttribute
{
    public ElevatedFactAttribute() => Skip = Elevation.SkipReason();
}

/// <summary>The <see cref="ElevatedFactAttribute"/> rule for theories.</summary>
public sealed class ElevatedTheoryAttribute : TheoryAttribute
{
    public ElevatedTheoryAttribute() => Skip = Elevation.SkipReason();
}

internal static class Elevation
{
    public static string? SkipReason()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)
            ? null
            : "Needs an elevated (administrator) test run: the restricted pool-folder ACL denies a filtered token.";
    }
}

/// <summary>Real Windows ACLs: these need Windows (PlatformNotSupportedException elsewhere).</summary>
public sealed class PoolKeyAclWindowsTests : IDisposable
{
    /// <summary>The capability SID Hyper-V granted Full control on a real pool folder after its first attach (2026-12-03).</summary>
    private const string HyperVCapabilitySid = "S-1-15-3-1024-2268835264-3721307629-241982045-173645152-1490879176-104643441-2915960892-1612460704";

    /// <summary>NT VIRTUAL MACHINE\Virtual Machines.</summary>
    private const string VirtualMachinesSid = "S-1-5-83-0";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static SecurityIdentifier Users => new(WellKnownSidType.BuiltinUsersSid, null);

    /// <summary>
    /// A VHDX root like a real CSV one (Authenticated Users Modify and Users read, inherited by everything below it), with
    /// a marker, and the path of a pool folder in it (not created).
    /// </summary>
    private string RootWithOpenAcl()
    {
        var root = _temp.Combine("root");
        Directory.CreateDirectory(root);
        var security = new DirectoryInfo(root).GetAccessControl();
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(Users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).SetAccessControl(security);
        File.WriteAllText(VhdRootMarker.PathFor(root), "");
        return Path.Combine(root, "pool");
    }

    /// <summary>Creates <c>_keys</c> (restricted, like the agent) and the pool's key file in it; returns the pool folder path.</summary>
    private string PoolWithKey()
    {
        var pool = RootWithOpenAcl();
        Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(pool), new RestrictedPoolFolderCreator()).Value);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        return pool;
    }

    private static void Grant(string path, SecurityIdentifier sid, FileSystemRights rights, InheritanceFlags inherit = InheritanceFlags.None, PropagationFlags propagation = PropagationFlags.None)
    {
        if (Directory.Exists(path))
        {
            var folder = new DirectoryInfo(path).GetAccessControl();
            folder.AddAccessRule(new FileSystemAccessRule(sid, rights, inherit, propagation, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(folder);
        }
        else
        {
            var file = new FileInfo(path).GetAccessControl();
            file.AddAccessRule(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(file);
        }
    }

    /// <summary>Asserts a protected DACL with exactly SYSTEM and Administrators full control, owned by Administrators.</summary>
    private static void AssertRestrictedAndProtected(FileSystemSecurity security)
    {
        Assert.True(security.AreAccessRulesProtected);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.All(rules, r => Assert.True(r.FileSystemRights.HasFlag(FileSystemRights.FullControl)));
        Assert.Equal(
            new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) }.Select(s => s.Value).Order(),
            rules.Select(r => ((SecurityIdentifier)r.IdentityReference).Value).Distinct().Order());
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), security.GetOwner(typeof(SecurityIdentifier)));
    }

    [ElevatedFact]
    public void KeysFolder_IsCreatedProtectedAndRestricted_UnderARootEveryUserCanModify()
    {
        // Verified on a real host: the VHDX root inherits Authenticated Users Modify from the CSV root.
        var pool = RootWithOpenAcl();

        var ready = Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(pool), new RestrictedPoolFolderCreator()).Value);

        Assert.True(ready.Created);
        Assert.Equal(PoolKeyFiles.KeysFolderFor(pool), ready.Path);
        AssertRestrictedAndProtected(new DirectoryInfo(ready.Path).GetAccessControl());
        Assert.IsType<PoolKeyAclRestricted>(new WindowsPoolKeyAclVerifier().VerifyKeysFolder(ready.Path).Value);
    }

    [ElevatedFact]
    public void KeyFile_GetsItsOwnProtectedDacl_AndAnExtraReaderIsReported()
    {
        var pool = PoolWithKey();
        var path = PoolKeyFiles.PathFor(pool);
        var verifier = new WindowsPoolKeyAclVerifier();

        AssertRestrictedAndProtected(new FileInfo(path).GetAccessControl());
        Assert.IsType<PoolKeyAclRestricted>(verifier.Verify(path).Value); // owner set to Administrators (needs an elevated run)

        Grant(path, Users, FileSystemRights.Read);

        Assert.Single(Assert.IsType<PoolKeyAclTooOpen>(verifier.Verify(path).Value).Principals);
    }

    [ElevatedFact]
    public void KeyFile_InheritsNothingGrantedOnTheKeysFolder_OnCreateAndRotate()
    {
        // Each version of the key file gets its own protected DACL, so an inheritable entry on _keys (which the folder check
        // reports) can't open the key itself up.
        var pool = RootWithOpenAcl();
        var keys = Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(pool), new RestrictedPoolFolderCreator()).Value).Path;
        Grant(keys, Users, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        Assert.IsType<PoolKeyAclRestricted>(verifier.Verify(PoolKeyFiles.PathFor(pool)).Value);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Rotate(pool, DateTimeOffset.UnixEpoch, TimeSpan.Zero).Value);
        Assert.IsType<PoolKeyAclRestricted>(verifier.Verify(PoolKeyFiles.PathFor(pool)).Value);
        AssertRestrictedAndProtected(new FileInfo(PoolKeyFiles.PathFor(pool)).GetAccessControl());
    }

    [ElevatedFact]
    public void KeyFile_CheckedThroughTheReadingHandle_GivesTheSameVerdictAsByPath()
    {
        // R3-003: the agent takes the verdict from the handle it read the key through (GetAccessControl on the FileStream).
        var pool = PoolWithKey();
        var path = PoolKeyFiles.PathFor(pool);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyAclRestricted>(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(pool, verifier.Verify).Value).Acl?.Value);

        Grant(path, Users, FileSystemRights.WriteData);

        Assert.IsType<PoolKeyAclUnsafe>(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(pool, verifier.Verify).Value).Acl?.Value);
    }

    [ElevatedTheory]
    [InlineData(FileSystemRights.WriteData)]
    [InlineData(FileSystemRights.AppendData)]
    [InlineData(FileSystemRights.ChangePermissions)]
    [InlineData(FileSystemRights.TakeOwnership)]
    [InlineData(FileSystemRights.Delete)]
    public void KeyFile_WritableOrRepermissionableByOthers_IsReported_EvenWithoutRead(FileSystemRights rights)
    {
        // AUTH-006: write access lets a local user replace the key with one it knows; WRITE_DAC/WRITE_OWNER let it grant itself read.
        var pool = PoolWithKey();
        var path = PoolKeyFiles.PathFor(pool);
        Grant(path, Users, rights);

        Assert.Single(Assert.IsType<PoolKeyAclUnsafe>(new WindowsPoolKeyAclVerifier().Verify(path).Value).Principals);
    }

    [ElevatedTheory]
    [InlineData(FileSystemRights.CreateFiles, PropagationFlags.None)]
    [InlineData(FileSystemRights.CreateDirectories, PropagationFlags.None)]
    [InlineData(FileSystemRights.DeleteSubdirectoriesAndFiles, PropagationFlags.None)]
    [InlineData(FileSystemRights.Delete, PropagationFlags.None)]
    [InlineData(FileSystemRights.ChangePermissions, PropagationFlags.None)]
    [InlineData(FileSystemRights.TakeOwnership, PropagationFlags.None)]
    [InlineData(FileSystemRights.Modify, PropagationFlags.InheritOnly)]
    public void KeysFolder_OthersCanCreateDeleteOrRepermission_IsUnsafe(FileSystemRights rights, PropagationFlags propagation)
    {
        // Someone who can create or delete files in _keys could plant a key file (or delete the real one and put theirs
        // there); one who can re-permission or take it over can give themselves that. Inherit-only entries count too.
        var pool = PoolWithKey();
        var keys = PoolKeyFiles.KeysFolderFor(pool);
        Grant(keys, Users, rights, propagation == PropagationFlags.InheritOnly ? InheritanceFlags.ObjectInherit : InheritanceFlags.None, propagation);

        Assert.Single(Assert.IsType<PoolKeyAclUnsafe>(new WindowsPoolKeyAclVerifier().VerifyKeysFolder(keys).Value).Principals);
    }

    [ElevatedFact]
    public void KeysFolder_OthersCanOnlyList_IsTooOpen()
    {
        var pool = PoolWithKey();
        var keys = PoolKeyFiles.KeysFolderFor(pool);
        Grant(keys, Users, FileSystemRights.ListDirectory);

        Assert.Single(Assert.IsType<PoolKeyAclTooOpen>(new WindowsPoolKeyAclVerifier().VerifyKeysFolder(keys).Value).Principals);
    }

    [ElevatedFact]
    public void KeysFolder_PreCreatedByAnotherUnderTheOpenRoot_IsUnsafe()
    {
        // The root grants Authenticated Users Modify: anyone could create _keys first. Such a folder inherits that grant (and
        // would be owned by its creator), so it is never trusted; EnsureKeysFolder leaves an existing folder as it is.
        var pool = RootWithOpenAcl();
        var keys = PoolKeyFiles.KeysFolderFor(pool);
        Directory.CreateDirectory(keys); // plain create: inherits the root's entries

        Assert.False(Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(pool), new RestrictedPoolFolderCreator()).Value).Created);
        Assert.IsType<PoolKeyAclUnsafe>(new WindowsPoolKeyAclVerifier().VerifyKeysFolder(keys).Value);
    }

    [ElevatedFact]
    public async Task PoolFolderWithHyperVEntries_DoesNotAffectTheKey()
    {
        // Verified on a real host 2026-12-03: after the first attach from a pool folder, Hyper-V adds Full control for a
        // capability SID (also inheritable) and entries for NT VIRTUAL MACHINE\Virtual Machines. With the key in the pool
        // folder, _pool.json inherited them and the whole pool was refused. Now the key is in _keys and nothing in the pool
        // folder is checked.
        var pool = RootWithOpenAcl();
        new RestrictedPoolFolderCreator().Create(pool);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        Grant(pool, new SecurityIdentifier(HyperVCapabilitySid), FileSystemRights.FullControl);
        Grant(pool, new SecurityIdentifier(HyperVCapabilitySid), FileSystemRights.FullControl, inherit, PropagationFlags.InheritOnly);
        Grant(pool, new SecurityIdentifier(VirtualMachinesSid), FileSystemRights.Read | FileSystemRights.WriteData | FileSystemRights.AppendData);
        Grant(pool, new SecurityIdentifier(VirtualMachinesSid), FileSystemRights.Read | FileSystemRights.WriteData | FileSystemRights.AppendData, InheritanceFlags.ContainerInherit, PropagationFlags.InheritOnly);
        File.WriteAllText(Path.Combine(pool, "pvc-a.vhdx"), ""); // in use: inherits the entries above
        Assert.IsType<PoolFolderReady>(PoolKeyFiles.EnsureKeysFolder(PoolKeyFiles.RootOf(pool), new RestrictedPoolFolderCreator()).Value);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        var log = new ListLogger<PoolKeyStore>();
        var store = new PoolKeyStore(new WindowsPoolKeyAclVerifier(), new RestrictedPoolFolderCreator(), TimeProvider.System, log);

        Assert.IsType<PoolKeyFound>((await store.GetAsync(pool, "pool", CancellationToken.None)).Value);
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
    }
}
