using System.Text;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>A collector for orchestration tests: does what it's told.</summary>
internal sealed class TestCollector(string name, Func<SupportContext, SupportOutput, CancellationToken, Task> run, TimeSpan? timeout = null) : ISupportCollector
{
    public string Name => name;

    public TimeSpan Timeout(SupportContext context) => timeout ?? context.Options.CollectorTimeout;

    public Task CollectAsync(SupportContext context, SupportOutput output, CancellationToken cancellationToken) => run(context, output, cancellationToken);
}

/// <summary><c>support snapshot</c>: orchestration, target choice, the space check and the secrets layers (decision 5).</summary>
public sealed class SupportSnapshotTests : IDisposable
{
    private const string Key = "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";
    private const string PreviousKey = "9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d";
    private const string ProdKey = "c0ffee00-7f3e-4abc-9d2e-5b1a8e6c4d39";
    private const string LegacyKey = "deadbeef-5555-4666-8777-888899990000";
    private const string NotesMarker = "NOTES-MARKER-DO-NOT-SHIP";

    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    private Task<SnapshotOutcome> Run(SupportOptions? options = null, IReadOnlyList<ISupportCollector>? collectors = null, CancellationToken cancellationToken = default) =>
        new SupportSnapshot(_f.Environment(collectors)).RunAsync(options ?? new SupportOptions(), cancellationToken);

    private static ISupportCollector Writes(string name, string path, string text) =>
        new TestCollector(name, (_, o, _) =>
        {
            o.Text(path, text);
            return Task.CompletedTask;
        });

    // ---- Orchestration ----

    [Fact]
    public async Task AFailingCollector_IsRecorded_TheOthersStillRun_AndTheSnapshotIsWritten()
    {
        var outcome = await Run(collectors:
        [
            Writes("first", "a/one.txt", "1"),
            new TestCollector("broken", (_, _, _) => throw new InvalidOperationException("WMI exploded")),
            Writes("last", "b/two.txt", "2"),
        ]);

        var written = Assert.IsType<SnapshotWritten>(outcome.Value);
        Assert.Equal(["ok", "failed", "ok"], written.Collectors.Select(c => c.Status));
        Assert.Equal("InvalidOperationException: WMI exploded", written.Collectors[1].Error);
        Assert.True(File.Exists(Path.Combine(written.Folder, "a", "one.txt")));
        Assert.True(File.Exists(Path.Combine(written.Folder, "b", "two.txt")));
        var manifest = SupportJson.Deserialize<SupportManifest>(File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)))!;
        Assert.Equal("failed", manifest.Collectors.Single(c => c.Name == "broken").Status);
        Assert.Contains("collector broken failed", File.ReadAllText(Path.Combine(written.Folder, "summary.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHangingCollector_TimesOut_ItsFilesAreDropped_AndWhatItWritesLaterNeverLands()
    {
        using var f = new SupportFixture(controlTimers: true);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var lateWrite = new TaskCompletionSource<Exception?>();
        var hang = new TestCollector("hangs", async (_, o, _) =>
        {
            o.Text("hang/early.txt", "written before the timeout");
            started.SetResult();
            await release.Task;
            try
            {
                o.Text("hang/late.txt", "written after the timeout");
                lateWrite.SetResult(null);
            }
            catch (Exception ex)
            {
                lateWrite.SetResult(ex);
            }
        }, TimeSpan.FromSeconds(30));

        var run = new SupportSnapshot(f.Environment([hang, Writes("after", "after.txt", "x")])).RunAsync(new SupportOptions());
        await started.Task;
        f.Time.Advance(TimeSpan.FromSeconds(31));
        var written = Assert.IsType<SnapshotWritten>((await run).Value);

        var record = written.Collectors[0];
        Assert.Equal(CollectorStatus.TimedOut, record.Status);
        Assert.True(record.ThreadAbandoned);
        Assert.Equal(CollectorStatus.Ok, written.Collectors[1].Status);
        Assert.False(File.Exists(Path.Combine(written.Folder, "hang", "early.txt")));

        release.SetResult();
        Assert.IsType<SupportOutputSealedException>(await lateWrite.Task);
        Assert.False(Directory.Exists(Path.Combine(written.Folder, "hang")));
        Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(written.Folder)!, ".*"));
    }

    [Fact]
    public async Task ACollectorThatStopsWhenItsTimeIsUp_KeepsWhatItMarkedToKeep_AndItsClosedFile()
    {
        using var f = new SupportFixture(controlTimers: true);
        var started = new TaskCompletionSource();
        var cooperative = new TestCollector("slow", async (_, o, token) =>
        {
            o.Text("slow/rows.txt", "rows so far", keepOnTimeout: true);
            o.Text("slow/final.txt", "only when complete");
            using (var stream = o.CreateFile("slow/data.bin"))
            {
                stream.WriteByte(1);
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token).ContinueWith(_ => { }, TaskScheduler.Default);
                stream.WriteByte(2); // still within the grace: allowed, then closed
            }
        }, TimeSpan.FromSeconds(30));
        var env = f.Environment([cooperative]) with { CooperativeGrace = TimeSpan.FromSeconds(10) };
        var run = new SupportSnapshot(env).RunAsync(new SupportOptions());
        await started.Task;
        f.Time.Advance(TimeSpan.FromSeconds(31));
        var written = Assert.IsType<SnapshotWritten>((await run).Value);
        Assert.Equal(CollectorStatus.TimedOut, written.Collectors[0].Status);
        Assert.False(written.Collectors[0].ThreadAbandoned);
        Assert.True(File.Exists(Path.Combine(written.Folder, "slow", "rows.txt")));
        Assert.False(File.Exists(Path.Combine(written.Folder, "slow", "final.txt")));
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(Path.Combine(written.Folder, "slow", "data.bin")));
    }

    [Fact]
    public async Task TheSnapshot_IsCollectedInAPartialFolder_AndMovedOnlyAtTheEnd()
    {
        string? seenFinal = null;
        string? seenStaging = null;
        var outcome = await Run(collectors:
        [
            new TestCollector("look", (c, _, _) =>
            {
                var support = VolumeFiles.SupportFolderPath(_f.Root);
                seenStaging = Directory.EnumerateDirectories(support).Single();
                seenFinal = Directory.EnumerateDirectories(support).SingleOrDefault(d => !Path.GetFileName(d).StartsWith('.'));
                return Task.CompletedTask;
            }),
        ]);

        var written = Assert.IsType<SnapshotWritten>(outcome.Value);
        Assert.Null(seenFinal);
        Assert.Equal("." + Path.GetFileName(written.Folder) + ".partial", Path.GetFileName(seenStaging));
        Assert.Matches(@"^HV01_20261204T104102000Z$", Path.GetFileName(written.Folder));
        Assert.False(Directory.Exists(seenStaging));
        Assert.Contains(seenStaging!, _f.Folders.Created);
    }

    [Fact]
    public async Task ACancel_RemovesThePartialFolder_AndAnInterruptedOneIsListedIncomplete()
    {
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(collectors:
        [
            new TestCollector("crash", (_, _, _) =>
            {
                cancel.Cancel();
                return Task.CompletedTask;
            }),
            Writes("never", "x.txt", "x"),
        ], cancellationToken: cancel.Token));

        // Ctrl+C (C1): nothing half-made is left.
        Assert.Empty(Directory.EnumerateFileSystemEntries(VolumeFiles.SupportFolderPath(_f.Root)));

        // A crash (power loss, kill) can't clean up: such a folder is listed as incomplete.
        Directory.CreateDirectory(Path.Combine(VolumeFiles.SupportFolderPath(_f.Root), ".HV01_20261204T104102000Z.partial"));
        var snapshot = Assert.Single(SupportStore.List(VolumeFiles.SupportFolderPath(_f.Root), SupportTargetKind.Share).Snapshots);
        Assert.True(snapshot.Name.Partial);
    }

    [Fact]
    public async Task ASecondSnapshotInTheSameMillisecond_GetsASequence()
    {
        var first = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        var second = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(Path.GetFileName(first.Folder) + "-2", Path.GetFileName(second.Folder));
    }

    // ---- Where it's written ----

    [Fact]
    public async Task RootAvailable_WritesToTheShare_CreatingSupportRestricted()
    {
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Share, written.Target);
        Assert.Equal(VolumeFiles.SupportFolderPath(_f.Root), Path.GetDirectoryName(written.Folder));
        Assert.Contains(VolumeFiles.SupportFolderPath(_f.Root), _f.Folders.Created);
        Assert.Null(written.FallbackReason);
    }

    [Fact]
    public async Task MarkerMissing_FallsBackToTheLocalFolder_WithTheReason_AndNeverWritesUnderTheRoot()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Local, written.Target);
        Assert.Equal(SupportPaths.LocalFolder(_f.DataDirectory), Path.GetDirectoryName(written.Folder));
        Assert.Contains("marker", written.FallbackReason, StringComparison.Ordinal);
        Assert.False(Directory.Exists(VolumeFiles.SupportFolderPath(_f.Root)));
    }

    [Fact]
    public async Task NoRootConfigured_FallsBackToTheLocalFolder()
    {
        _f.WriteSettings(null);
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Local, written.Target);
        Assert.Contains("no VHDX root is configured", written.FallbackReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Out_IsHonoured()
    {
        var folder = _f.Combine("out");
        Directory.CreateDirectory(folder);
        var written = Assert.IsType<SnapshotWritten>((await Run(new SupportOptions(Out: folder), collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Out, written.Target);
        Assert.Equal(folder, Path.GetDirectoryName(written.Folder));
    }

    [Fact]
    public async Task Out_ThatDoesntExist_OrIsUnderTheRoot_IsAUsageError()
    {
        Assert.Equal(2, Assert.IsType<SnapshotRefused>((await Run(new SupportOptions(Out: _f.Combine("missing")), collectors: [])).Value).ExitCode);
        var refused = Assert.IsType<SnapshotRefused>((await Run(new SupportOptions(Out: Path.Combine(_f.Root, "_default")), collectors: [])).Value);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("under the VHDX root", refused.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUntrustedSupportFolder_IsNotUsed_TheLocalOneIs_AndItIsNotRepermissioned()
    {
        // Amendment 1: anyone can pre-create _support (VhdRoot inherits Authenticated Users: Modify) and own it.
        Directory.CreateDirectory(VolumeFiles.SupportFolderPath(_f.Root));
        _f.Acl.Untrust(VolumeFiles.SupportFolderPath(_f.Root));
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Local, written.Target);
        Assert.Contains("UNSAFE", written.FallbackReason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(VolumeFiles.SupportFolderPath(_f.Root)));
    }

    [Fact]
    public async Task ASupportFolderWithOneUserAdded_SaysHowExplorerDoesThat_AndHowToRemoveIt()
    {
        // Test cluster 2026-12-15: File Explorer's "Continue" on the Administrators-only local folder had added the
        // signed-in admin's own account, and every later fallback was refused.
        var share = VolumeFiles.SupportFolderPath(_f.Root);
        Directory.CreateDirectory(share);
        _f.Acl.Results[Path.GetFullPath(share)] = new PoolKeyAclUnsafe(["VDGL\\oliver.dickins"]);
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Contains("File Explorer", written.FallbackReason, StringComparison.Ordinal);
        Assert.Contains($"icacls \"{share}\" /remove:g \"VDGL\\oliver.dickins\"", written.FallbackReason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CONTOSO\\mallory (owner)")]
    [InlineData("BUILTIN\\Users")]
    [InlineData("NT AUTHORITY\\Authenticated Users")]
    [InlineData("CREATOR OWNER")]
    [InlineData("CONTOSO\\Domain Users")]
    public void TheExplorerHint_IsOnlyForASingleNamedAccountsEntry(string principal) =>
        Assert.False(SupportTarget.IsPersonalAccount(principal));

    [Fact]
    public void ANamedAccount_GetsTheExplorerHint() => Assert.True(SupportTarget.IsPersonalAccount("VDGL\\oliver.dickins"));

    [Fact]
    public async Task BothFoldersUntrusted_NothingIsWritten_Exit1()
    {
        Directory.CreateDirectory(VolumeFiles.SupportFolderPath(_f.Root));
        Directory.CreateDirectory(SupportPaths.LocalFolder(_f.DataDirectory));
        _f.Acl.Untrust(VolumeFiles.SupportFolderPath(_f.Root));
        _f.Acl.Untrust(SupportPaths.LocalFolder(_f.DataDirectory));
        var refused = Assert.IsType<SnapshotRefused>((await Run(collectors: [])).Value);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("never re-permissioned automatically", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(SupportPaths.LocalFolder(_f.DataDirectory)));
    }

    [Fact]
    public async Task ASupportFolderThatIsAReparsePoint_IsNeverUsed()
    {
        var elsewhere = _f.Combine("elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(VolumeFiles.SupportFolderPath(_f.Root), elsewhere);
        var written = Assert.IsType<SnapshotWritten>((await Run(collectors: [])).Value);
        Assert.Equal(SupportTargetKind.Local, written.Target);
        Assert.Contains("reparse point", written.FallbackReason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    [Fact]
    public async Task NotEnoughSpaceAboveTheReserve_IsRefused_AndNothingIsWritten()
    {
        // 1 TiB volume, 10% reserve: 100 GiB free leaves nothing above it.
        _f.DiskSpace.FreeBytes = 100L * FakeDiskSpace.GiB;
        var refused = Assert.IsType<SnapshotRefused>((await Run(collectors: [Writes("x", "x.txt", "x")])).Value);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("--out", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(VolumeFiles.SupportFolderPath(_f.Root)));
    }

    // ---- Secrets: never collected, masked, scrubbed (decision 5) ----

    /// <summary>A host with keys everywhere they must never leak from: key files, a legacy file, logs, an event, cluster.json.</summary>
    private void PlantKeys()
    {
        Directory.CreateDirectory(VolumeFiles.PoolPath(_f.Root, "prod"));
        _f.WriteKey(PoolNames.DefaultFolder, Key, PreviousKey);
        _f.WriteKey("prod", ProdKey);
        File.WriteAllText(Path.Combine(VolumeFiles.PoolPath(_f.Root, "prod"), VolumeFiles.LegacyPoolKeyFileName),
            PoolKeyFiles.Serialise(new PoolKey(LegacyKey, SupportFixture.Now.AddYears(-1), null, null)));

        var log = new StringBuilder();
        log.Append("2026-12-04 10:00:00.000 +00:00 [INF] {HyperVolume.Agent} started\n");
        log.Append($"2026-12-04 10:00:01.000 +00:00 [DBG] bug: key {Key} logged\n");
        log.Append($"2026-12-04 10:00:02.000 +00:00 [DBG] upper {ProdKey.ToUpperInvariant()} and dashless {PreviousKey.Replace("-", "", StringComparison.Ordinal)}\n");
        log.Append($"2026-12-04 10:00:03.000 +00:00 [DBG] base64 {Convert.ToBase64String(Encoding.UTF8.GetBytes("x" + Key))}\n");

        // A key across every buffer boundary a stream reader or a zip deflater might use.
        log.Append(new string('a', 4093)).Append(Key).Append(new string('b', 81920 - 4093 - Key.Length - 3)).Append(LegacyKey).Append(" pvc-target here\n");
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), log.ToString());
        File.WriteAllText(Path.Combine(_f.Logs, "audit-20261204.log"), $"2026-12-04 [INF] auth show-key printed {Key}\n");

        _f.EventLog.Channels["Application"] = new SupportEvents([new SupportEvent(SupportFixture.Now, 1, "Error", "HyperVolume Agent", $"request with key {Key} refused")], false);
        _f.EventLog.Channels["System"] = new SupportEvents([], false);

        // A future secret-looking property in cluster.json, holding a key (masked, and scrubbed anyway).
        var cluster = Path.Combine(VolumeFiles.ConfigFolderPath(_f.Root), "cluster.json");
        File.WriteAllText(cluster, File.ReadAllText(cluster).TrimEnd().TrimEnd('}') + $", \"Webhook\": {{ \"Token\": \"{ProdKey}\" }} }}");

        var disk = VolumeFiles.DiskPath(_f.Root, new VolumeKey("prod", "pvc-target"));
        File.WriteAllBytes(disk, new byte[10]);
        _f.HyperV.AddVm("k8s-node-1", VmState.Running, $"hypervolume:pool=prod {NotesMarker} and more notes", FakeHyperVHost.Disk(disk));
        _f.HyperV.AddVm("unrelated-vm", VmState.Running, $"{NotesMarker}", FakeHyperVHost.Disk(_f.Combine("os", "unrelated-os.vhdx")));

        _f.Cim.Set("Win32_OperatingSystem", new Dictionary<string, object?> { ["Caption"] = "Microsoft Windows Server 2025 Datacenter", ["BuildNumber"] = "26100", ["LastBootUpTime"] = SupportFixture.Now.AddDays(-3).UtcDateTime });
        _f.Cim.Set("Win32_Service", new Dictionary<string, object?> { ["Name"] = "HyperVolumeAgent", ["State"] = "Running", ["StartMode"] = "Auto", ["ProcessId"] = 4242u, ["PathName"] = "\"C:\\Program Files\\HyperVolume\\HyperVolume.Agent.exe\" run" });
        _f.Cim.Set("Msvm_VirtualSystemManagementServiceSettingData", new Dictionary<string, object?> { ["DefaultVirtualHardDiskPath"] = @"C:\VMs" });
        _f.Registry.Set(HostOsCollector.CurrentVersionKey, "UBR", 2033);
    }

    [Fact]
    public async Task WholeOutput_HoldsNoPartOfAnyKey_NorAKeyFile_NorVmNotes()
    {
        PlantKeys();
        var written = Assert.IsType<SnapshotWritten>((await Run(new SupportOptions(Volumes: [new VolumeKey("prod", "pvc-target")]))).Value);

        var files = SupportOutputScan.AllText(written.Folder);
        SupportOutputScan.AssertNoKey(files, [Key, PreviousKey, ProdKey, LegacyKey]);
        Assert.DoesNotContain(files, f => f.Text.Contains(NotesMarker, StringComparison.Ordinal));
        var keyFile = File.ReadAllText(PoolKeyFiles.PathFor(VolumeFiles.PoolPath(_f.Root, PoolNames.DefaultFolder)));
        Assert.DoesNotContain(files, f => f.Text.Contains(keyFile, StringComparison.Ordinal));
        Assert.DoesNotContain(files, f => f.Text.Contains("authKey", StringComparison.Ordinal));

        // Every base64 form the scrubber knows is gone too.
        foreach (var form in KeyScrubber.Base64Forms(Encoding.UTF8.GetBytes(Key)))
        {
            Assert.DoesNotContain(files, f => f.Text.Contains(form, StringComparison.Ordinal));
        }

        // The hits were found, counted per file (never which key), and warned about.
        Assert.True(written.ScrubbedKeys >= 7, $"{written.ScrubbedKeys} hits");
        Assert.Contains(written.ScrubbedFiles, f => f.Path == LogsCollector.ZipName);
        Assert.Contains(written.ScrubbedFiles, f => f.Path == "eventlog/hypervolume.json");
        var manifest = SupportJson.Deserialize<SupportManifest>(File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)))!;
        Assert.Equal(4, manifest.Scrubber.KeysLoaded);
        Assert.Equal(2, manifest.Scrubber.PoolsLoaded);
        Assert.Contains(manifest.MaskedFiles, m => m.Path == "hypervolume/cluster.json" && m.MaskedProperties.Contains("Webhook.Token"));
        Assert.Contains("pool key occurrence(s) were scrubbed", File.ReadAllText(Path.Combine(written.Folder, "summary.txt")), StringComparison.Ordinal);

        // The log line that was cut across buffers is intact around the replacement.
        var log = files.Single(f => f.Name.EndsWith("agent-20261204.log", StringComparison.Ordinal)).Text;
        Assert.Contains(new string('a', 4093) + KeyScrubber.Replacement + "bbb", log, StringComparison.Ordinal);
        Assert.Contains(KeyScrubber.Replacement + " pvc-target here", log, StringComparison.Ordinal);

        // --volume: its file has the view entry and its log lines (scrubbed).
        var volume = File.ReadAllText(Path.Combine(written.Folder, "view", LogsCollector.VolumeFileName(new VolumeKey("prod", "pvc-target"))));
        Assert.Contains("\"name\": \"pvc-target\"", volume, StringComparison.Ordinal);
        Assert.Contains("pvc-target here", volume, StringComparison.Ordinal);
        Assert.StartsWith("HyperVolume support snapshot: hv01", File.ReadAllText(Path.Combine(written.Folder, "summary.txt")), StringComparison.Ordinal);
        Assert.Contains("prod/pvc-target: VHDX yes", File.ReadAllText(Path.Combine(written.Folder, "summary.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FullRun_WritesEveryPartOfTheLayout()
    {
        PlantKeys();
        var written = Assert.IsType<SnapshotWritten>((await Run()).Value);
        foreach (var path in new[]
                 {
                     "README.txt", "manifest.json", "summary.txt", "host/os.json", "host/dotnet.json", "host/time.json", "hyperv/host.json", "hyperv/vms.json",
                     "agent/service.json", "agent/agent.json", "agent/settings-validation.txt", "agent/environment.json", "hypervolume/cluster.json",
                     "hypervolume/cluster-validation.txt", "hypervolume/config.json", "hypervolume/marker.json", "hypervolume/pools.json", "hypervolume/keys.json",
                     "hypervolume/acls.json", "view/tree.txt", "view/volumes.txt", "view/volumes.json", "view/attachments.json", "view/held-by-this-host.txt",
                     "view/held-by-this-host.json", "view/problems.txt", "eventlog/hypervolume.json", "eventlog/system.json", "logs.zip",
                 })
        {
            Assert.True(File.Exists(Path.Combine([written.Folder, .. path.Split('/')])), path);
        }

        var manifest = SupportJson.Deserialize<SupportManifest>(File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)))!;
        var status = manifest.Collectors.ToDictionary(c => c.Name, c => c.Status);
        Assert.Equal(SupportSnapshot.DefaultCollectors().Select(c => c.Name), manifest.Collectors.Select(c => c.Name));
        Assert.Equal(CollectorStatus.Skipped, status["cluster"]);
        Assert.Equal(CollectorStatus.Skipped, status["eventlog.hyperv-vmms"]);
        Assert.Equal(CollectorStatus.Ok, status["eventlog.system"]);
        Assert.Equal(CollectorStatus.Ok, status["hypervolume.view"]);
        Assert.Equal(CollectorStatus.Ok, status["logs"]);
        Assert.All(manifest.Collectors, c => Assert.True(c.Status != CollectorStatus.TimedOut, c.Name));

        // Per-VM detail only for VMs in scope; the unrelated VM is counted (default allow-list "*" puts it in scope, so check the pattern case).
        var vms = File.ReadAllText(Path.Combine(written.Folder, "hyperv", "vms.json"));
        Assert.Contains("\"poolTags\"", vms, StringComparison.Ordinal);
        Assert.DoesNotContain(_f.Combine("os"), vms, StringComparison.Ordinal);
        Assert.Contains("unrelated-os.vhdx", vms, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VmsOutsideTheScope_AreOnlyCounted_UnlessAllVms()
    {
        PlantKeys();
        var cluster = Path.Combine(VolumeFiles.ConfigFolderPath(_f.Root), "cluster.json");
        File.WriteAllText(cluster, """
            { "schemaVersion": 1, "Reconciler": { "AllowedVmNamePatterns": [ "k8s-*" ] }, "Pools": { "Default": { "Enabled": false } } }
            """);
        var written = Assert.IsType<SnapshotWritten>((await Run()).Value);
        var vms = File.ReadAllText(Path.Combine(written.Folder, "hyperv", "vms.json"));
        Assert.Contains("k8s-node-1", vms, StringComparison.Ordinal);
        Assert.DoesNotContain("unrelated-vm", vms, StringComparison.Ordinal);
        Assert.Contains("\"otherVms\": 1", vms, StringComparison.Ordinal);

        var all = Assert.IsType<SnapshotWritten>((await Run(new SupportOptions(AllVms: true))).Value);
        Assert.Contains("unrelated-vm", File.ReadAllText(Path.Combine(all.Folder, "hyperv", "vms.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysJson_HoldsMetadataOnly()
    {
        PlantKeys();
        var written = Assert.IsType<SnapshotWritten>((await Run()).Value);
        var keys = File.ReadAllText(Path.Combine(written.Folder, "hypervolume", "keys.json"));
        Assert.Contains("\"keyFilePresent\": true", keys, StringComparison.Ordinal);
        Assert.Contains("\"previousKeyInGrace\": true", keys, StringComparison.Ordinal);
        Assert.Contains("\"legacyPoolJsonPresent\": true", keys, StringComparison.Ordinal);
        Assert.Contains("key created", keys, StringComparison.Ordinal);
        Assert.Equal(0, written.ScrubbedFiles.Count(f => f.Path == "hypervolume/keys.json"));
    }

    [Fact]
    public async Task HostsFiles_AreCopiedMasked_AndCompared()
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv01"), JsonSerializer.Serialize(new { hostName = "hv01", agentVersion = "0.1.0", appliedConfigHash = "aaa", lastHeartbeatUtc = SupportFixture.Now.AddMinutes(-1), storageId = SupportFixture.StorageId }));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv02"), JsonSerializer.Serialize(new { hostName = "hv02", agentVersion = "0.1.0", appliedConfigHash = "bbb", lastHeartbeatUtc = SupportFixture.Now.AddMinutes(-2), storageId = Guid.NewGuid() }));
        var written = Assert.IsType<SnapshotWritten>((await Run()).Value);
        Assert.True(File.Exists(Path.Combine(written.Folder, "hypervolume", "hosts", "hv02.json")));
        var summary = File.ReadAllText(Path.Combine(written.Folder, "summary.txt"));
        Assert.Contains("cluster settings out of sync: hv02 applied bbb", summary, StringComparison.Ordinal);
        Assert.Contains("storage ID mismatch: hv02 reports", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostsFiles_AChangeStillApplying_IsShownButNotAProblem()
    {
        // hv01 (this host) applied "aaa" 10 s before the snapshot; hv02 is still on its old hash. Two config polls
        // (60 s by default) haven't passed, so it's a change on its way, not a host on other settings.
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv01"), JsonSerializer.Serialize(new { hostName = "hv01", agentVersion = "0.1.0", appliedConfigHash = "aaa", appliedAtUtc = SupportFixture.Now.AddSeconds(-10), lastHeartbeatUtc = SupportFixture.Now.AddSeconds(-10), storageId = SupportFixture.StorageId }));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv02"), JsonSerializer.Serialize(new { hostName = "hv02", agentVersion = "0.1.0", appliedConfigHash = "bbb", appliedAtUtc = SupportFixture.Now.AddHours(-1), lastHeartbeatUtc = SupportFixture.Now.AddSeconds(-20), storageId = SupportFixture.StorageId }));
        var written = Assert.IsType<SnapshotWritten>((await Run()).Value);
        var summary = File.ReadAllText(Path.Combine(written.Folder, "summary.txt"));
        Assert.DoesNotContain("cluster settings out of sync", summary, StringComparison.Ordinal);
        Assert.Contains("hv02: live", summary, StringComparison.Ordinal);
        Assert.Contains("different (a change still applying) config hash", summary, StringComparison.Ordinal);
        var hosts = File.ReadAllText(Path.Combine(written.Folder, "hypervolume", "hosts.json"));
        Assert.Contains("\"configOutOfSync\": []", hosts, StringComparison.Ordinal);
        Assert.Contains("\"outOfSyncAfterSeconds\": 60", hosts, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSnapshot_ChangesNothingOnTheHost()
    {
        PlantKeys();
        var before = Directory.EnumerateFiles(_f.TempPath, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}_support{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), new FileInfo(p).Length));
        _ = Assert.IsType<SnapshotWritten>((await Run()).Value);
        var after = Directory.EnumerateFiles(_f.TempPath, "*", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}_support{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToDictionary(p => p, p => (File.GetLastWriteTimeUtc(p), new FileInfo(p).Length));
        Assert.Equal(before, after);
        Assert.Empty(_f.HyperV.Removed);
        Assert.Empty(_f.HyperV.Created);
        Assert.Empty(_f.HyperV.Attached);
    }

    [Fact]
    public async Task ReadOnlyHyperV_RefusesEveryChange()
    {
        var hyperV = new ReadOnlyHyperVHost(_f.HyperV);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hyperV.RemoveDiskAsync(Guid.Empty, FakeHyperVHost.Disk("x"), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hyperV.CreateVirtualDiskAsync("x", 1, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hyperV.AttachDiskAsync(Guid.Empty, "x", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => hyperV.ResizeVirtualDiskAsync("x", 1, default));
    }
}
