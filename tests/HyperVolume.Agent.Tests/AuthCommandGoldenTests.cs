using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;

namespace HyperVolume.Agent.Tests;

/// <summary>
/// <c>auth</c>'s whole output, plain (a bare <see cref="StringWriter"/>) and coloured (stripped of its SGR codes):
/// the integration guide quotes it, so it must not change by accident.
/// </summary>
public sealed class AuthCommandGoldenTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _clock = new(Now);
    private readonly FakeAclVerifier _acl = new();
    private readonly PlainPoolFolderCreator _creator = new();

    public AuthCommandGoldenTests()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(VhdRootMarker.PathFor(Root), "");
    }

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("root");

    private string PoolPath(string folder) => Path.Combine(Root, folder);

    internal CliRun Auth(CliMode colour, params string[] args)
    {
        var settingsPath = _temp.Combine("local", "agent.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, $$"""{ "Agent": { "VhdRoot": {{System.Text.Json.JsonSerializer.Serialize(Root)}} } }""");
        var capture = new CliCapture(colour);
        var sink = new ListLogSink();
        using var log = new Serilog.LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var code = AuthCommand.Run(args, new AuthCommandContext(settingsPath, "hv01", _clock, () => true, _creator, _acl, log, capture.Output, capture.Error, @"CONTOSO\admin1"));
        return capture.Result(code, _temp.Path, sink);
    }

    private string Key(string pool = PoolNames.DefaultFolder) => TestKeys.KeyIn(PoolPath(pool));

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Init_ThenInitAgain(CliMode colour)
    {
        Golden.Equal(Auth(colour, "init"), AuthCommand.ExitSuccess, """
            Created pool folder <temp>/root/_default.
            Pool _default: key created 2026-12-02 12:00:00Z.
            Run 'HyperVolume.Agent.exe auth show-key' to put it into the cluster's Secret.
            """, "");
        Golden.Equal(Auth(colour, "init"), AuthCommand.ExitSuccess, """
            Pool _default already has a key (created 2026-12-02 12:00:00Z); nothing changed.
            """, "");
        Golden.Equal(Auth(colour, "init", "--pool", "Team-A"), AuthCommand.ExitSuccess, """
            Created pool folder <temp>/root/team-a.
            Pool team-a: key created 2026-12-02 12:00:00Z.
            Run 'HyperVolume.Agent.exe auth show-key --pool team-a' to put it into the cluster's Secret.
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Init_WithOpenKeyFolderAndKeyFile_ReportsBoth(CliMode colour)
    {
        _acl.FolderResult = new PoolKeyAclUnsafe([@"CONTOSO\mallory (owner)"]);
        _acl.Result = new PoolKeyAclTooOpen([@"BUILTIN\Users"]);

        Golden.Equal(Auth(colour, "init", "--pool", "team"), AuthCommand.ExitSuccess, """
            Created pool folder <temp>/root/team.
            Pool team: key created 2026-12-02 12:00:00Z.
            Run 'HyperVolume.Agent.exe auth show-key --pool team' to put it into the cluster's Secret.
            """, """
            ERROR: <temp>/root/_keys can be modified or is owned by CONTOSO\mallory (owner); the agent refuses every pool's requests until it is fixed. Restrict <temp>/root/_keys to SYSTEM and Administrators only (owner BUILTIN\Administrators, inheritance disabled), then run 'HyperVolume.Agent.exe auth rotate-key [--pool <name>] --confirm --grace-minutes 0' for every pool (add --force if a previous key is still in its grace period) and put each new key into its cluster's hypervolume-auth Secret. No grace period: the old keys may be known to someone else, and a grace period would keep them valid.
            WARNING: <temp>/root/_keys/team.json is accessible by BUILTIN\Users. Restrict the key file and the _keys folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth rotate-key --pool team --confirm --grace-minutes 0' (add --force if a previous key is still in its grace period) and put the new key into the cluster's hypervolume-auth Secret. No grace period: the old key may be known to someone else, and a grace period would keep it valid.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ShowKey(CliMode colour)
    {
        Auth(CliMode.Bare, "init");

        Golden.Equal(Auth(colour, "show-key"), AuthCommand.ExitSuccess, """
            Pool:     _default
            Key:      <key>
            Created:  2026-12-02 12:00:00Z

            Create the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:
              1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):
                   bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)
                   PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k
              2. kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey
              3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)
            """, "", (Key(), "<key>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ShowKey_ReadableByOthers_Warns(CliMode colour)
    {
        Auth(CliMode.Bare, "init", "--pool", "team");
        _acl.Result = new PoolKeyAclTooOpen([@"BUILTIN\Users"]);

        Golden.Equal(Auth(colour, "show-key", "--pool", "team"), AuthCommand.ExitSuccess, """
            Pool:     team
            Key:      <key>
            Created:  2026-12-02 12:00:00Z

            Create the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:
              1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):
                   bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)
                   PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k
              2. kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey
              3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)
            """, """
            WARNING: pool team's key file is readable by BUILTIN\Users, so this key may be known to someone else. Restrict the key file and the _keys folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth rotate-key --pool team --confirm --grace-minutes 0' (add --force if a previous key is still in its grace period) and put the new key into the cluster's hypervolume-auth Secret. No grace period: the old key may be known to someone else, and a grace period would keep it valid.
            """, (Key("team"), "<key>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ShowKey_Untrusted_IsRefused_UnlessForced(CliMode colour)
    {
        Auth(CliMode.Bare, "init");
        _acl.Result = new PoolKeyAclUnsafe([@"CONTOSO\mallory (owner)"]);

        Golden.Equal(Auth(colour, "show-key"), AuthCommand.ExitUsage, "", """
            Refused: pool _default's key file can be modified or is owned by CONTOSO\mallory (owner). The agent doesn't trust this key (someone could have planted it) and refuses the pool's requests, so putting it into the Secret wouldn't help.
            Restrict the key file and the _keys folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth rotate-key --confirm --grace-minutes 0' (add --force if a previous key is still in its grace period) and put the new key into the cluster's hypervolume-auth Secret. No grace period: the old key may be known to someone else, and a grace period would keep it valid.
            To print it anyway, add --force.
            """, (Key(), "<key>"));
        Golden.Equal(Auth(colour, "show-key", "--force"), AuthCommand.ExitSuccess, """
            Pool:     _default
            Key:      <key>
            Created:  2026-12-02 12:00:00Z

            Create the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:
              1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):
                   bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)
                   PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k
              2. kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey
              3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)
            """, """
            WARNING: pool _default's key file can be modified or is owned by CONTOSO\mallory (owner). The agent does NOT trust this key and refuses the pool's requests; it may be known to someone else. Don't put it into the Secret: Restrict the key file and the _keys folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth rotate-key --confirm --grace-minutes 0' (add --force if a previous key is still in its grace period) and put the new key into the cluster's hypervolume-auth Secret. No grace period: the old key may be known to someone else, and a grace period would keep it valid.
            """, (Key(), "<key>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void ShowKey_NoKey(CliMode colour) =>
        Golden.Equal(Auth(colour, "show-key", "--pool", "team"), AuthCommand.ExitFailure, "", """
            Pool team has no key yet. Run 'HyperVolume.Agent.exe auth init --pool team'.
            """);

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void RotateKey_ThenAgainInGrace_ThenForced(CliMode colour)
    {
        Auth(CliMode.Bare, "init");

        var rotated = Auth(colour, "rotate-key", "--confirm");
        Golden.Equal(rotated, AuthCommand.ExitSuccess, """
            Pool _default: new key created 2026-12-02 12:00:00Z.
            The previous key is accepted until 2026-12-02 13:00:00Z (60 minutes); update the cluster's Secret before then.
            Key:      <key>

            Update the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:
              1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):
                   bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)
                   PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k
              2. kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey --dry-run=client -o yaml | kubectl apply -f -
              3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)
            """, "", (Key(), "<key>"));
        Golden.Equal(Auth(colour, "rotate-key", "--confirm"), AuthCommand.ExitUsage, "", """
            Refused: pool _default's previous key is still accepted until 2026-12-02 13:00:00Z (grace period of the last rotation).
            Rotating again now would drop it at once, and nodes whose Secret still has it would be refused. Wait until then, or add --force.
            """);
        Golden.Equal(Auth(colour, "rotate-key", "--confirm", "--force", "--grace-minutes", "0"), AuthCommand.ExitSuccess, """
            --force: the older key that was in its grace period until 2026-12-02 13:00:00Z is no longer accepted.
            Pool _default: new key created 2026-12-02 12:00:00Z.
            The previous key is no longer accepted; update the cluster's Secret now.
            Key:      <key>

            Update the Secret in the pool's Kubernetes cluster (namespace of the HyperVolume CSI pods). Never put the key on a command line:
              1. Save the key above to a file only you can read (paste it at the prompt; nothing is echoed):
                   bash:       (umask 077; read -rs -p 'authKey: ' k; printf %s "$k" > authKey; unset k)
                   PowerShell: $k = Read-Host 'authKey' -MaskInput; New-Item authKey -ItemType File -Force | Out-Null; icacls authKey /inheritance:r /grant:r "${env:USERNAME}:F" | Out-Null; Set-Content authKey $k -NoNewline; Remove-Variable k
              2. kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey --dry-run=client -o yaml | kubectl apply -f -
              3. Delete the file: rm authKey (PowerShell: Remove-Item authKey)
            """, "", (Key(), "<key>"));
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void RotateKey_WithoutConfirm_OrWithAnOpenKeyFile_IsRefused(CliMode colour)
    {
        Auth(CliMode.Bare, "init");
        Golden.Equal(Auth(colour, "rotate-key"), AuthCommand.ExitUsage, "", """
            Refused: rotate-key needs --confirm.
            A new key must be put into the pool's Kubernetes Secret before the grace period ends, or that cluster's CSI pods are refused.
            """);

        _acl.Result = new PoolKeyAclTooOpen([@"BUILTIN\Users"]);
        Golden.Equal(Auth(colour, "rotate-key", "--confirm"), AuthCommand.ExitUsage, "", """
            Refused: pool _default's key file is readable by BUILTIN\Users, so its current key may be known to someone else.
            Rotating with a grace period would keep that key valid for 60 more minutes as the previous key.
            Restrict the key file and the _keys folder to SYSTEM and Administrators (owner included), then run 'HyperVolume.Agent.exe auth rotate-key --confirm --grace-minutes 0' (add --force if a previous key is still in its grace period) and put the new key into the cluster's hypervolume-auth Secret. No grace period: the old key may be known to someone else, and a grace period would keep it valid.
            """);
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void List(CliMode colour)
    {
        Golden.Equal(Auth(colour, "list"), AuthCommand.ExitSuccess, """
            No pool folders yet.
            """, "");

        Auth(CliMode.Bare, "init");
        Auth(CliMode.Bare, "init", "--pool", "team");
        Directory.CreateDirectory(PoolPath("idle"));
        File.WriteAllText(Path.Combine(PoolPath("team"), "_pool.json"), "{}");
        _clock.Advance(TimeSpan.FromMinutes(5));
        Auth(CliMode.Bare, "rotate-key", "--pool", "team", "--confirm");

        Golden.Equal(Auth(colour, "list"), AuthCommand.ExitSuccess, """
            _default                 key created 2026-12-02 12:00:00Z; no previous key in grace; ACL ok; key folder ACL ok
            idle                     no key yet (created on first use, or run 'auth init'); key folder ACL ok
            team                     key created 2026-12-02 12:05:00Z; previous key in grace until 2026-12-02 13:05:00Z; ACL ok; key folder ACL ok; old _pool.json in the pool folder is not used (delete it)
            """, "");

        _acl.Result = new PoolKeyAclTooOpen([@"BUILTIN\Users"]);
        _acl.FolderResult = new PoolKeyAclUnknown("access denied");
        Golden.Equal(Auth(colour, "list"), AuthCommand.ExitSuccess, """
            _default                 key created 2026-12-02 12:00:00Z; no previous key in grace; ACL TOO OPEN: BUILTIN\Users; key folder ACL unknown, keys not trusted (requests refused): access denied
            idle                     no key yet (created on first use, or run 'auth init'); key folder ACL unknown, keys not trusted (requests refused): access denied
            team                     key created 2026-12-02 12:05:00Z; previous key in grace until 2026-12-02 13:05:00Z; ACL TOO OPEN: BUILTIN\Users; key folder ACL unknown, keys not trusted (requests refused): access denied; old _pool.json in the pool folder is not used (delete it)
            """, "");
    }

    [Theory]
    [InlineData(CliMode.Bare)]
    [InlineData(CliMode.Plain)]
    [InlineData(CliMode.Colour)]
    public void Usage(CliMode colour)
    {
        Golden.Equal(Auth(colour, "--help"), AuthCommand.ExitSuccess, """
            Usage (--pool is optional; omit it for the default pool, never '--pool _default'):
              HyperVolume.Agent.exe auth init [--pool <name>]                 Create the pool folder and its key (in _keys) if missing.
              HyperVolume.Agent.exe auth show-key [--pool <name>] [--force]   Print the pool's key and a kubectl example.
                                                                              Refused if the agent wouldn't trust the key (its ACL), unless --force.
              HyperVolume.Agent.exe auth rotate-key [--pool <name>] --confirm [--grace-minutes 60] [--force]
                                                                              New key; the old one is accepted for the grace period.
                                                                              Refused while a previous key is still in grace, unless --force.
                                                                              Refused with a grace period while the key file's ACL isn't
                                                                              restricted: fix it, then use --grace-minutes 0.
              HyperVolume.Agent.exe auth list                                 Pools, key creation, grace periods, ACL check (never keys).
            """, "");
        Golden.Equal(Auth(colour, "bogus"), AuthCommand.ExitUsage, "", """
            Usage (--pool is optional; omit it for the default pool, never '--pool _default'):
              HyperVolume.Agent.exe auth init [--pool <name>]                 Create the pool folder and its key (in _keys) if missing.
              HyperVolume.Agent.exe auth show-key [--pool <name>] [--force]   Print the pool's key and a kubectl example.
                                                                              Refused if the agent wouldn't trust the key (its ACL), unless --force.
              HyperVolume.Agent.exe auth rotate-key [--pool <name>] --confirm [--grace-minutes 60] [--force]
                                                                              New key; the old one is accepted for the grace period.
                                                                              Refused while a previous key is still in grace, unless --force.
                                                                              Refused with a grace period while the key file's ACL isn't
                                                                              restricted: fix it, then use --grace-minutes 0.
              HyperVolume.Agent.exe auth list                                 Pools, key creation, grace periods, ACL check (never keys).
            """);
    }


    // ---- Coloured output: which spans carry which meaning (asserted on spans, so palette changes don't churn) ----

    [Fact]
    public void Coloured_ShowKey_TheKeyIsTheSecret_TheStepsAreCommands_AndTheAuditLogHasNoSgr()
    {
        Auth(CliMode.Bare, "init");

        var run = Auth(CliMode.Colour, "show-key");

        Assert.Contains(Golden.Styled(CliStyle.Secret, Key()), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Label, "Pool:") + "     " + Golden.Styled(CliStyle.Value, PoolNames.DefaultFolder), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Command, "kubectl create secret generic hypervolume-auth -n <namespace> --from-file=authKey=./authKey"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Heading, "1."), run.Output, StringComparison.Ordinal);
        var logged = Assert.Single(run.Log!.Events);
        Assert.DoesNotContain("\u001b", logged.RenderMessage() + string.Join(" ", logged.Properties.Values), StringComparison.Ordinal);
    }

    [Fact]
    public void Redirected_ShowKey_HasTheKeyAloneOnItsLine_WithNoEscapeSequence()
    {
        // 'auth show-key > k.txt': Program.cs wraps the redirected stdout in a CliWriter without colour.
        Auth(CliMode.Bare, "init");

        var run = Auth(CliMode.Plain, "show-key");

        Assert.DoesNotContain("\u001b", run.Output, StringComparison.Ordinal);
        Assert.Contains($"{Environment.NewLine}Key:      {Key()}{Environment.NewLine}", run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Coloured_Refusal_LeadsWithTheErrorStyle()
    {
        Auth(CliMode.Bare, "init");
        _acl.Result = new PoolKeyAclUnsafe([@"CONTOSO\mallory (owner)"]);

        var run = Auth(CliMode.Colour, "show-key");

        Assert.StartsWith(Golden.Styled(CliStyle.Error, "Refused:") + " " + CliWriter.Start(CliStyle.ErrorText) + "pool _default's key file", run.Error, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Info, "To print it anyway, add --force."), run.Error, StringComparison.Ordinal);
        Assert.Empty(run.Output);
    }

    [Fact]
    public void Coloured_List_AclVerdicts()
    {
        Auth(CliMode.Bare, "init");
        Auth(CliMode.Bare, "init", "--pool", "team");
        Directory.CreateDirectory(PoolPath("idle"));

        var ok = Auth(CliMode.Colour, "list");
        _acl.Result = new PoolKeyAclTooOpen([@"BUILTIN\Users"]);
        _acl.FolderResult = new PoolKeyAclUnsafe([@"CONTOSO\mallory (owner)"]);
        var open = Auth(CliMode.Colour, "list");

        Assert.Contains(Golden.Styled(CliStyle.Value, "team") + new string(' ', 21), ok.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Success, "ACL ok") + "; " + Golden.Styled(CliStyle.Success, "key folder ACL ok"), ok.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Setting, "no key yet") + " " + Golden.Styled(CliStyle.Dim, "(created on first use, or run 'auth init')"), ok.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.WarningText, @"ACL TOO OPEN: BUILTIN\Users"), open.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.ErrorText, @"KEY FOLDER ACL UNSAFE, keys not trusted (requests refused): CONTOSO\mallory (owner)"), open.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Coloured_Rotate_NewKeyIsASuccess_AndForceIsAWarning()
    {
        Auth(CliMode.Bare, "init");
        Auth(CliMode.Bare, "rotate-key", "--confirm");

        var run = Auth(CliMode.Colour, "rotate-key", "--confirm", "--force");

        Assert.Contains(Golden.Styled(CliStyle.Success, "new key created"), run.Output, StringComparison.Ordinal);
        Assert.StartsWith(Golden.Styled(CliStyle.Warning, "--force:"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Golden.Styled(CliStyle.Secret, Key()), run.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void Coloured_PrincipalNames_CantDriveTheConsole()
    {
        Auth(CliMode.Bare, "init");
        _acl.Result = new PoolKeyAclTooOpen(["EVIL\u001b]0;pwned\u0007"]);

        var run = Auth(CliMode.Colour, "list");

        Assert.Contains(@"EVIL\u001B]0;pwned\u0007", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b]", run.Output, StringComparison.Ordinal);
    }
}
