using System.Security.AccessControl;
using System.Security.Principal;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;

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
        Assert.Equal([PoolPath(PoolNames.DefaultFolder)], _creator.Created);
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
        Assert.Contains("folder ACL ok", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void List_ReportsAnUnsafeKeyFile_AndATooOpenPoolFolder()
    {
        // R2-004: a key file others can modify is not trusted; a folder others can create files in is reported.
        Auth("init");
        _acl.Result = new PoolKeyAclUnsafe(["S-1-5-21-1-2-3-1001 (owner)"]);
        _acl.FolderResult = new PoolKeyAclTooOpen(["NT AUTHORITY\\Authenticated Users"]);

        var run = Auth("list");

        Assert.Contains("ACL UNSAFE, key not trusted (requests refused): S-1-5-21-1-2-3-1001 (owner)", run.Output, StringComparison.Ordinal);
        Assert.Contains("FOLDER ACL TOO OPEN (others can create or delete files): NT AUTHORITY\\Authenticated Users", run.Output, StringComparison.Ordinal);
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
        Directory.CreateDirectory(PoolPath("bad"));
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
        Directory.CreateDirectory(PoolPath(PoolNames.DefaultFolder));
        File.WriteAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder)), DuplicateKeyFile);

        var run = Auth(args);

        Assert.Equal(AuthCommand.ExitFailure, run.ExitCode);
        Assert.Contains("unreadable", run.Error, StringComparison.Ordinal);
        Assert.Equal(DuplicateKeyFile, File.ReadAllText(PoolKeyFiles.PathFor(PoolPath(PoolNames.DefaultFolder))));
    }

    [Fact]
    public void Init_OnUnreadableKey_FailsAndNeverReplacesIt()
    {
        Directory.CreateDirectory(PoolPath(PoolNames.DefaultFolder));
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

        var restore = DenyNewFiles(poolPath);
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
        Directory.CreateDirectory(PoolPath(PoolNames.DefaultFolder));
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
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [ElevatedFact]
    public void KeyFile_InheritsTheRestrictedPoolFolderAcl_AndAnExtraReaderIsReported()
    {
        var pool = _temp.Combine("pool");
        new RestrictedPoolFolderCreator().Create(pool);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        var path = PoolKeyFiles.PathFor(pool);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyAclRestricted>(verifier.Verify(path).Value); // owner set to Administrators (needs an elevated run)
        Assert.IsType<PoolKeyAclRestricted>(verifier.VerifyFolder(pool).Value);

        var security = new FileInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Read, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);

        Assert.Single(Assert.IsType<PoolKeyAclTooOpen>(verifier.Verify(path).Value).Principals);
    }

    [ElevatedFact]
    public void KeyFile_CheckedThroughTheReadingHandle_GivesTheSameVerdictAsByPath()
    {
        // R3-003: the agent takes the verdict from the handle it read the key through (GetAccessControl on the FileStream).
        var pool = _temp.Combine("pool");
        new RestrictedPoolFolderCreator().Create(pool);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        var path = PoolKeyFiles.PathFor(pool);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyAclRestricted>(Assert.IsType<PoolKeyFound>(PoolKeyFiles.Read(pool, verifier.Verify).Value).Acl?.Value);

        var security = new FileInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.WriteData, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);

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
        var pool = _temp.Combine("pool");
        new RestrictedPoolFolderCreator().Create(pool);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        var path = PoolKeyFiles.PathFor(pool);
        var security = new FileInfo(path).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), rights, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);

        Assert.Single(Assert.IsType<PoolKeyAclUnsafe>(new WindowsPoolKeyAclVerifier().Verify(path).Value).Principals);
    }

    [ElevatedFact]
    public void RestrictedPoolFolder_IsOk_AndOneOthersCanCreateFilesIn_IsReported()
    {
        // R2-004: a principal with create-files + delete-children on the folder can replace _pool.json without any right on it.
        var pool = _temp.Combine("pool");
        new RestrictedPoolFolderCreator().Create(pool);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyAclRestricted>(verifier.VerifyFolder(pool).Value);

        var security = new DirectoryInfo(pool).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.CreateFiles | FileSystemRights.DeleteSubdirectoriesAndFiles, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(pool).SetAccessControl(security);

        Assert.Single(Assert.IsType<PoolKeyAclTooOpen>(verifier.VerifyFolder(pool).Value).Principals);
    }

    [ElevatedFact]
    public void PoolFolder_InheritOnlyReadForOthers_IsNotAFolderProblem_ButTheKeyFileReportsIt()
    {
        var pool = _temp.Combine("pool");
        new RestrictedPoolFolderCreator().Create(pool);
        var security = new DirectoryInfo(pool).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        new DirectoryInfo(pool).SetAccessControl(security);
        Assert.IsType<PoolKeyFound>(PoolKeyFiles.Create(pool, DateTimeOffset.UnixEpoch).Value);
        var verifier = new WindowsPoolKeyAclVerifier();

        Assert.IsType<PoolKeyAclRestricted>(verifier.VerifyFolder(pool).Value);
        Assert.IsType<PoolKeyAclTooOpen>(verifier.Verify(PoolKeyFiles.PathFor(pool)).Value);
    }
}
