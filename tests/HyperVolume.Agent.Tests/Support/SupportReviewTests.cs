using System.IO.Compression;
using System.Text.Json;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Cli;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;
using Serilog;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>The security (S1–S9) and correctness (C1–C14) review items of plan 05, one or more tests each.</summary>
public sealed class SupportReviewTests : IDisposable
{
    private const string Key = "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";

    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    private async Task<SnapshotWritten> Snapshot(IReadOnlyList<ISupportCollector>? collectors = null, SupportOptions? options = null) =>
        Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment(collectors)).RunAsync(options ?? new SupportOptions())).Value);

    private static SupportManifest Manifest(SnapshotWritten written) =>
        SupportJson.Deserialize<SupportManifest>(File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)))!;

    private static ISupportCollector Writes(string path, string text) =>
        new TestCollector("writes", (_, o, _) =>
        {
            o.Text(path, text);
            return Task.CompletedTask;
        });

    // ---- S1: planted "keys" ----

    [Theory]
    [InlineData(Key, true)]
    [InlineData("0F3C2A9E1B4D4C5E8F6A7B8C9D0E1F2A", true)]
    [InlineData("a-long-hand-made-key-of-32-chars!", true)]
    [InlineData("e", false)]
    [InlineData("short-but-not-a-guid", false)]
    public void OnlyPlausibleKeys_AreScrubbed(string key, bool plausible) => Assert.Equal(plausible, SupportKeys.IsPlausible(key));

    [Fact]
    public async Task APlantedOneLetterKey_InAPoolShapedFolder_ErasesNothing_AndIsCounted()
    {
        // Anyone can create <root>\zzz (Authenticated Users: Modify on the root) with a legacy _pool.json.
        var planted = VolumeFiles.PoolPath(_f.Root, "zzz");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, VolumeFiles.LegacyPoolKeyFileName), PoolKeyFiles.Serialise(new PoolKey("e", SupportFixture.Now, null, null)));
        var written = await Snapshot([Writes("evidence.txt", "the quick brown fox jumped over the sleeping hen")]);
        Assert.Equal("the quick brown fox jumped over the sleeping hen", File.ReadAllText(Path.Combine(written.Folder, "evidence.txt")));
        Assert.Equal(1, Manifest(written).Scrubber.RejectedCandidates);
        Assert.Contains(written.Warnings, w => w.Contains("key candidate(s) were not used", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AKeyFile_OrALegacyFile_SomeoneElseCanWrite_IsNotUsed()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        _f.Acl.Untrust(PoolKeyFiles.PathFor(VolumeFiles.PoolPath(_f.Root, PoolNames.DefaultFolder)));
        var chosen = "c0ffee00-7f3e-4abc-9d2e-5b1a8e6c4d39";
        var planted = VolumeFiles.PoolPath(_f.Root, "zzz");
        Directory.CreateDirectory(planted);
        File.WriteAllText(Path.Combine(planted, VolumeFiles.LegacyPoolKeyFileName), PoolKeyFiles.Serialise(new PoolKey(chosen, SupportFixture.Now, null, null)));
        _f.Acl.Untrust(planted);

        var written = await Snapshot([Writes("evidence.txt", $"a chosen value {chosen} must survive")]);
        Assert.Contains(chosen, File.ReadAllText(Path.Combine(written.Folder, "evidence.txt")), StringComparison.Ordinal);
        Assert.Equal(0, Manifest(written).Scrubber.KeysLoaded);
        Assert.Equal(1, Manifest(written).Scrubber.RejectedCandidates); // the key file others can write
        Assert.Equal(1, Manifest(written).Scrubber.LegacyNotUsed);      // the legacy file in a folder others can write
    }

    [Fact]
    public async Task AnUntrustedKeysFolder_LoadsNothing_AndSaysSo()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        _f.Acl.Untrust(VolumeFiles.KeysFolderPath(_f.Root));
        var written = await Snapshot([]);
        Assert.Contains("_keys can be written by or is owned by someone other", Manifest(written).Scrubber.Problem, StringComparison.Ordinal);
    }

    // ---- S2: no silent "scrubbed" ----

    [Fact]
    public async Task RootUnavailable_NothingIsScrubbed_AndEverySurfaceSaysSo()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        var written = await Snapshot([]);
        var problem = Manifest(written).Scrubber.Problem;
        Assert.Contains("no pool key could be loaded", problem, StringComparison.Ordinal);
        Assert.Contains(written.Warnings, w => w.Contains("nothing was scrubbed for keys", StringComparison.Ordinal));
        Assert.Contains("scrubbing: no pool key could be loaded", File.ReadAllText(Path.Combine(written.Folder, "summary.txt")), StringComparison.Ordinal);
        var readme = File.ReadAllText(Path.Combine(written.Folder, "README.txt"));
        Assert.Contains("were NOT scanned for keys", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Every file written (logs included) was scanned", readme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readme_NamesHowManyKeysWereSearchedFor()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        var written = await Snapshot([]);
        Assert.Contains("scanned for the 1 pool key(s) found on this host", File.ReadAllText(Path.Combine(written.Folder, "README.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pack_WithTheRootUnavailable_SaysNothingWasScrubbed_InPackTxt()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        await Snapshot([]);
        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Contains(pack.Warnings, w => w.Contains("nothing was scrubbed for keys", StringComparison.Ordinal));
        var report = SupportOutputScan.ZipText(pack.File).Single(e => e.Name.EndsWith("!pack.txt", StringComparison.Ordinal)).Text;
        Assert.Contains("nothing was scrubbed for keys", report, StringComparison.Ordinal);
        Assert.Contains("Pool keys searched for while packing: 0", report, StringComparison.Ordinal);
    }

    // ---- S3: junctions at _hosts / _config ----

    [Fact]
    public async Task HostsJunctionedToKeys_IsNeverRead_NoHashNoCopy()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        Directory.CreateSymbolicLink(VolumeFiles.HostsFolderPath(_f.Root), VolumeFiles.KeysFolderPath(_f.Root));
        var keyFile = File.ReadAllBytes(PoolKeyFiles.PathFor(VolumeFiles.PoolPath(_f.Root, PoolNames.DefaultFolder)));
        var written = await Snapshot([new HyperVolumeConfigCollector()]);
        Assert.False(Directory.Exists(Path.Combine(written.Folder, "hypervolume", "hosts")));
        var all = SupportOutputScan.AllText(written.Folder);
        Assert.DoesNotContain(all, f => f.Text.Contains(ClusterSettingsHash(keyFile), StringComparison.OrdinalIgnoreCase));
        Assert.Contains("_hosts not read: it is a reparse point", File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)), StringComparison.Ordinal);
        SupportOutputScan.AssertNoKey(all, [Key]);
    }

    [Fact]
    public async Task AFileLinkedIntoKeys_IsNotRead_NorHashed()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        var keyFile = PoolKeyFiles.PathFor(VolumeFiles.PoolPath(_f.Root, PoolNames.DefaultFolder));
        Assert.Contains("never reads", SupportFiles.ReadShared(Path.Combine(VolumeFiles.KeysFolderPath(_f.Root), "_default.json"), null, [VolumeFiles.KeysFolderPath(_f.Root)]).Problem, StringComparison.Ordinal);

        // A hard-to-see redirection: the folder _config is a link to elsewhere.
        var elsewhere = _f.Combine("elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.Copy(keyFile, Path.Combine(elsewhere, "cluster.json"));
        Directory.Delete(VolumeFiles.ConfigFolderPath(_f.Root), recursive: true);
        Directory.CreateSymbolicLink(VolumeFiles.ConfigFolderPath(_f.Root), elsewhere);
        var written = await Snapshot([new HyperVolumeConfigCollector()]);
        Assert.False(File.Exists(Path.Combine(written.Folder, "hypervolume", "cluster.json")));
        Assert.DoesNotContain(ClusterSettingsHash(File.ReadAllBytes(keyFile)), File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUntrustedHostsFolder_IsNotRead()
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv02"), JsonSerializer.Serialize(new { hostName = "hv02", lastHeartbeatUtc = SupportFixture.Now }));
        _f.Acl.Untrust(VolumeFiles.HostsFolderPath(_f.Root));
        var written = await Snapshot([new HyperVolumeConfigCollector()]);
        Assert.False(File.Exists(Path.Combine(written.Folder, "hypervolume", "hosts", "hv02.json")));
        Assert.Contains("_hosts not read", File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)), StringComparison.Ordinal);
    }

    private static string ClusterSettingsHash(byte[] content) => Configuration.ClusterSettingsLoader.HashOf(content);

    // ---- S4: --out, and the staging folder held ----

    [Fact]
    public async Task Out_ThatOthersCanWrite_IsRefused()
    {
        var folder = _f.Combine("out");
        Directory.CreateDirectory(folder);
        _f.Acl.Untrust(folder);
        var refused = Assert.IsType<SnapshotRefused>((await new SupportSnapshot(_f.Environment([])).RunAsync(new SupportOptions(Out: folder))).Value);
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("only SYSTEM and Administrators can write and own", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    [Fact]
    public async Task TheStagingFolder_IsHeldWhileWritten_AndReleasedBeforeTheMove()
    {
        var events = new List<string>();
        var env = _f.Environment([new TestCollector("look", (_, _, _) =>
        {
            events.Add("collect");
            return Task.CompletedTask;
        })]) with
        {
            HoldFolder = folder =>
            {
                events.Add("hold " + Path.GetFileName(folder));
                return new Release(() => events.Add("release"));
            },
        };
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(env).RunAsync(new SupportOptions())).Value);
        Assert.Equal(["hold ." + Path.GetFileName(written.Folder) + ".partial", "collect", "release"], events.Distinct());
    }

    private sealed class Release(Action action) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (!_done)
            {
                _done = true;
                action();
            }
        }
    }

    [Fact]
    public async Task Readme_ForOut_SaysTheFolderWasChecked()
    {
        var folder = _f.Combine("out");
        Directory.CreateDirectory(folder);
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment([])).RunAsync(new SupportOptions(Out: folder))).Value);
        Assert.Contains("The folder given with --out was checked to be SYSTEM and Administrators only", File.ReadAllText(Path.Combine(written.Folder, "README.txt")), StringComparison.Ordinal);
    }

    // ---- S6, S7: names ----

    [Fact]
    public async Task ALogFileNamedLikeAKey_IsScrubbedInTheZip_AndAGuidHostFileIsRenamed()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        File.WriteAllText(Path.Combine(_f.Logs, Key + ".log"), "x\n");
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(Path.Combine(VolumeFiles.HostsFolderPath(_f.Root), "9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d.json"), "{}");
        var written = await Snapshot([new LogsCollector(), new HyperVolumeConfigCollector()]);
        var entries = SupportOutputScan.ZipText(Path.Combine(written.Folder, LogsCollector.ZipName)).Select(e => e.Name).ToList();
        Assert.Equal(["logs.zip!" + KeyScrubber.Replacement + ".log"], entries);
        Assert.True(File.Exists(Path.Combine(written.Folder, "hypervolume", "hosts", "host-1.json")));
        Assert.DoesNotContain(Directory.EnumerateFiles(written.Folder, "*", SearchOption.AllDirectories), f => f.Contains("9a8b7c6d", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_SkipsDriveRelativeAndColonEntries_InAnInnerZip()
    {
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), "fine\n");
        var written = await Snapshot([new LogsCollector()]);
        using (var zip = ZipFile.Open(Path.Combine(written.Folder, LogsCollector.ZipName), ZipArchiveMode.Update))
        {
            zip.CreateEntry("C:evil.log");
            zip.CreateEntry("x:stream");
        }

        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Equal(2, pack.Warnings.Count(w => w.Contains("skipped (not a plain file name)", StringComparison.Ordinal)));
        Assert.DoesNotContain(SupportOutputScan.ZipText(pack.File), e => e.Name.Contains("evil", StringComparison.Ordinal));
    }

    // ---- S8: --out through a link into the root ----

    [Fact]
    public async Task Out_ThroughALinkIntoTheRoot_IsRefused()
    {
        var link = _f.Combine("innocent");
        Directory.CreateSymbolicLink(link, Path.Combine(_f.Root, PoolNames.DefaultFolder));
        var refused = Assert.IsType<SnapshotRefused>((await new SupportSnapshot(_f.Environment([])).RunAsync(new SupportOptions(Out: link))).Value);
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("under the VHDX root", refused.Reason, StringComparison.Ordinal);

        await Snapshot([]);
        var packRefused = Assert.IsType<PackRefused>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions(Out: Path.Combine(link, "x.zip")))).Value);
        Assert.Equal(2, packRefused.ExitCode);
    }

    // ---- S9: event scope ----

    [Theory]
    [InlineData("'a' failed to start", "a", true)]
    [InlineData("Virtual machine a failed.", "a", true)]
    [InlineData("the database failed", "a", false)]
    [InlineData("'k8s-node-10' failed", "k8s-node-1", false)]
    [InlineData("'k8s-node-1' failed", "k8s-node-1", true)]
    [InlineData("vm 0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a stopped", "zzz", true)]
    public void EventsNameAVm_ByWholeNameOrId(string message, string name, bool expected) =>
        Assert.Equal(expected, EventLogCollector.NamesVm(message, name, Guid.Parse(Key)));

    // ---- C1: Ctrl+C ----

    [Fact]
    public async Task Cancel_PrintsCancelled_Exit1_NoPartial_NoStackTrace()
    {
        using var cancel = new CancellationTokenSource();
        var capture = new CliCapture(CliMode.Plain);
        var audit = new ListLogSink();
        using var log = new LoggerConfiguration().WriteTo.Sink(audit).CreateLogger();
        var context = new SupportCommandContext(_f.Environment([new TestCollector("ctrl-c", (_, _, _) =>
        {
            cancel.Cancel();
            return Task.Delay(Timeout.Infinite, cancel.Token);
        })]), () => true, log, capture.Output, capture.Error, TimeZoneInfo.Utc, "u");
        var code = await SupportCommand.RunAsync(["snapshot"], context, cancel.Token);
        var run = capture.Result(code, _f.TempPath);
        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith("Cancelled: no snapshot was written", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("   at ", run.Error, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFileSystemEntries(VolumeFiles.SupportFolderPath(_f.Root)));
        Assert.Contains(audit.Events, e => e.RenderMessage().Contains("cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_Cancelled_LeavesNoZip()
    {
        await Snapshot([Writes("a.txt", "x")]);
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SupportPack(_f.Environment()).RunAsync(new PackOptions(), cancel.Token));
        var packs = SupportPaths.PacksFolder(_f.DataDirectory);
        Assert.Empty(Directory.EnumerateFiles(packs));
    }

    // ---- C2, C12: cross-host ----

    private static ViewVolume Row(string name, string stat, Guid owner, long generation) =>
        new("_default", name, new ViewDiskFile(stat, 1, SupportFixture.Now.AddHours(-1)),
            new ViewLease(ViewStat.Yes, ViewLeaseState.Live, owner, "vm", "HV01", null, SupportFixture.Now, SupportFixture.Now.AddMinutes(2), generation, LastWriteUtc: SupportFixture.Now),
            [], new ViewChain([], false), "free", "free", []);

    [Fact]
    public void CrossHost_AHostThatCouldntListTheFolder_IsUnknown_NotADisagreement()
    {
        var owner = Guid.NewGuid();
        var text = SupportPackViews.CrossHost(
        [
            new HostSnapshotView("HV01", "a", new VolumesDocument(1, "HV01", SupportFixture.Now, SupportFixture.Now, null, true, [Row("pvc-a", ViewStat.Yes, owner, 1)], []), null),
            new HostSnapshotView("HV02", "b", new VolumesDocument(1, "HV02", SupportFixture.Now, SupportFixture.Now, null, true, [], [], UnlistedPools: ["_default"]), null),
            new HostSnapshotView("HV03", "c", new VolumesDocument(1, "HV03", SupportFixture.Now, SupportFixture.Now, null, true, [], [], RootUnlisted: true), null),
        ]);
        Assert.DoesNotContain("<- DISAGREE", text, StringComparison.Ordinal);
        Assert.Contains("? (folder not listed)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossHost_Leases_SameOwnerRenewedIsQuiet_ReacquiredIsAChange_OtherOwnerDisagrees()
    {
        var owner = Guid.NewGuid();
        HostSnapshotView View(string host, ViewVolume row) => new(host, host, new VolumesDocument(1, host, SupportFixture.Now, SupportFixture.Now, null, true, [row], []), null);
        Assert.Contains("none\n", SupportPackViews.CrossHost([View("HV01", Row("pvc-a", ViewStat.Yes, owner, 3)), View("HV02", Row("pvc-a", ViewStat.Yes, owner, 3))]), StringComparison.Ordinal);
        Assert.Contains("changed between snapshots", SupportPackViews.CrossHost([View("HV01", Row("pvc-a", ViewStat.Yes, owner, 3)), View("HV02", Row("pvc-a", ViewStat.Yes, owner, 4))]), StringComparison.Ordinal);
        Assert.Contains("<- DISAGREE: HV01 read lease vm@HV01 generation 3, HV02 read vm@HV01 generation 3 (different owner)",
            SupportPackViews.CrossHost([View("HV01", Row("pvc-a", ViewStat.Yes, owner, 3)), View("HV02", Row("pvc-a", ViewStat.Yes, Guid.NewGuid(), 3))]), StringComparison.Ordinal);
    }

    // ---- C3: a failed pack leaves nothing ----

    private sealed class FailingFileCreator : IRestrictedFileCreator
    {
        public string? Path { get; private set; }

        public Stream CreateNew(string path, FileShare share = FileShare.None)
        {
            Path = path;
            return new FailAfter(new FileStream(path, FileMode.CreateNew));
        }

        private sealed class FailAfter(FileStream inner) : Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => inner.CanSeek;

            public override bool CanWrite => true;

            public override long Length => inner.Length;

            public override long Position { get => inner.Position; set => inner.Position = value; }

            public override void Flush() => inner.Flush();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

            public override void SetLength(long value) => inner.SetLength(value);

            public override void Write(byte[] buffer, int offset, int count)
            {
                inner.Write(buffer, offset, count);
                if (inner.Length > 10)
                {
                    throw new IOException("disk full (test)");
                }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    [Fact]
    public async Task Pack_ThatFailsHalfway_LeavesNoFile()
    {
        await Snapshot([Writes("a.txt", new string('x', 10_000))]);
        var creator = new FailingFileCreator();
        var refused = Assert.IsType<PackRefused>((await new SupportPack(_f.Environment() with { FileCreator = creator }).RunAsync(new PackOptions())).Value);
        Assert.Contains("disk full", refused.Reason, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(SupportPaths.PacksFolder(_f.DataDirectory)));
    }

    // ---- C4: CIM ----

    [Fact]
    public async Task Network_UsesSelectStar_AndPicksRealProperties()
    {
        _f.Cim.Set("MSFT_NetAdapter", new Dictionary<string, object?> { ["Name"] = "Ethernet", ["InterfaceIndex"] = 3u, ["Speed"] = 10_000_000_000UL, ["DriverVersionString"] = "1.2", ["PermanentAddress"] = "00155D010203" });
        _f.Cim.Set("MSFT_NetIPAddress", new Dictionary<string, object?> { ["InterfaceIndex"] = 3u, ["IPAddress"] = "10.0.0.5", ["PrefixLength"] = (byte)24 });
        var written = await Snapshot([new HostNetworkCollector()]);
        Assert.All(_f.Cim.Queries.Where(q => q.Wql.Contains("MSFT_Net", StringComparison.Ordinal)), q => Assert.StartsWith("SELECT * FROM", q.Wql, StringComparison.Ordinal));
        var json = File.ReadAllText(Path.Combine(written.Folder, "host", "network.json"));
        Assert.Contains("\"Speed\": 10000000000", json, StringComparison.Ordinal);
        Assert.Contains("\"DriverVersionString\": \"1.2\"", json, StringComparison.Ordinal);
        Assert.Contains("10.0.0.5", json, StringComparison.Ordinal);
        Assert.DoesNotContain("00155D010203", json, StringComparison.Ordinal);
    }

    // ---- C5: one listing deadline ----

    private sealed class HangingListing(IHyperVHost inner) : IHyperVHost
    {
        public int Calls { get; private set; }

        public Task<VirtualMachineQueryResult> GetVirtualMachinesAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return new TaskCompletionSource<VirtualMachineQueryResult>().Task;
        }

        public Task<DiskRemovalResult> RemoveDiskAsync(Guid vmId, AttachedVirtualDisk disk, CancellationToken cancellationToken) => inner.RemoveDiskAsync(vmId, disk, cancellationToken);

        public Task<VirtualDiskSizeResult> GetVirtualDiskSizeAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskSizeAsync(path, cancellationToken);

        public Task<VirtualDiskInfoResult> GetVirtualDiskInfoAsync(string path, CancellationToken cancellationToken) => inner.GetVirtualDiskInfoAsync(path, cancellationToken);

        public Task<DiskCreateResult> CreateVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.CreateVirtualDiskAsync(path, sizeBytes, cancellationToken);

        public Task<DiskAttachResult> AttachDiskAsync(Guid vmId, string path, CancellationToken cancellationToken) => inner.AttachDiskAsync(vmId, path, cancellationToken);

        public Task<DiskResizeResult> ResizeVirtualDiskAsync(string path, long sizeBytes, CancellationToken cancellationToken) => inner.ResizeVirtualDiskAsync(path, sizeBytes, cancellationToken);
    }

    [Fact]
    public async Task AHungListing_IsWaitedForOnce_ThenEveryCollectorGetsDidntAnswer()
    {
        _f.Cim.Set("Msvm_VirtualSystemManagementService", new Dictionary<string, object?> { ["Name"] = "vmms" });
        var hanging = new HangingListing(_f.HyperV);
        var env = _f.Environment([new HyperVVmsCollector(), new HyperVolumeViewCollector(), new HyperVolumePoolsCollector()]) with { HyperV = hanging };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(env).RunAsync(new SupportOptions(Timeout: TimeSpan.FromSeconds(1)))).Value);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        Assert.Equal(1, hanging.Calls);
        Assert.Contains("didn't answer within 1 s", written.Collectors[0].Error, StringComparison.Ordinal);
        Assert.Equal(CollectorStatus.Ok, written.Collectors[1].Status);
    }

    // ---- C7: an abandoned stream never sits in the staging folder ----

    [Fact]
    public async Task AnAbandonedStream_IsNeverInTheSnapshot_AndTheMoveSucceeds()
    {
        using var f = new SupportFixture(controlTimers: true);
        var started = new TaskCompletionSource();
        var hang = new TestCollector("streams", async (_, o, _) =>
        {
            var stream = o.CreateFile("big.zip");
            stream.WriteByte(1);
            started.SetResult();
            await new TaskCompletionSource().Task;
        }, TimeSpan.FromSeconds(30));
        var run = new SupportSnapshot(f.Environment([hang])).RunAsync(new SupportOptions());
        await started.Task;
        Assert.Single(Directory.EnumerateFiles(VolumeFiles.SupportFolderPath(f.Root), "*.tmp"));
        Assert.Empty(Directory.EnumerateFiles(Directory.EnumerateDirectories(VolumeFiles.SupportFolderPath(f.Root)).Single(), "*", SearchOption.AllDirectories));
        f.Time.Advance(TimeSpan.FromSeconds(31));
        var written = Assert.IsType<SnapshotWritten>((await run).Value);
        Assert.False(File.Exists(Path.Combine(written.Folder, "big.zip")));
    }

    // ---- C9: events kept when the listing failed ----

    [Fact]
    public async Task WorkerEvents_AreKept_WhenTheVmListingFailed()
    {
        _f.HyperV.QueryError = "WMI down (test)";
        _f.EventLog.Channels["Microsoft-Windows-Hyper-V-Worker-Admin"] = new SupportEvents([new SupportEvent(SupportFixture.Now, 1, "Error", "w", "'any-vm' failed")], false);
        var written = await Snapshot([EventLogCollector.All.Single(c => c.Name == "eventlog.hyperv-worker")]);
        var text = File.ReadAllText(Path.Combine(written.Folder, "eventlog", "hyperv-worker.json"));
        Assert.Contains("any-vm", text, StringComparison.Ordinal);
        Assert.Contains("not filtered: this host's VMs couldn't be listed", text, StringComparison.Ordinal);
    }

    // ---- C10, C11 ----

    [Fact]
    public async Task Pack_Host_DoesntWarnAboutHostsLeftOutOnPurpose()
    {
        await Snapshot([]);
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv03"), JsonSerializer.Serialize(new { hostName = "hv03", lastHeartbeatUtc = SupportFixture.Now }));
        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions(Hosts: ["hv01"]))).Value);
        Assert.DoesNotContain(pack.Warnings, w => w.Contains("hv03", StringComparison.Ordinal));
        var all = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Contains(all.Warnings, w => w.Contains("host hv03 is live", StringComparison.Ordinal));
    }

    [Fact]
    public void Clean_NeverDeletesAPartialYoungerThanAnHour()
    {
        var share = VolumeFiles.SupportFolderPath(_f.Root);
        var young = Path.Combine(share, SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now.AddMinutes(-20))));
        var old = Path.Combine(share, SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now.AddHours(-2))));
        Directory.CreateDirectory(young);
        Directory.CreateDirectory(old);
        var result = SupportStore.Clean(share, SupportFixture.Now, SupportFixture.Now);
        Assert.Equal([old], result.Deleted);
        Assert.True(Directory.Exists(young));
        Assert.Contains(result.Warnings, w => w.Contains("less than 1 hour old", StringComparison.Ordinal));
    }

    // ---- C13 ----

    [Fact]
    public void Compare_ANullStatusFile_IsSkippedSilently_AsBefore()
    {
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv02"), "null");
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv03"), "{ broken");
        var skipped = new List<string>();
        HostStatusService.Compare(_f.Root, "hv01", "x", null, null, SupportFixture.Now, TimeSpan.FromSeconds(60), (file, _) => skipped.Add(Path.GetFileName(file)));
        Assert.Equal(["hv03.json"], skipped);
    }

    // ---- C14 ----

    [Fact]
    public async Task APackRefusal_IsAudited()
    {
        var capture = new CliCapture(CliMode.Plain);
        var audit = new ListLogSink();
        using var log = new LoggerConfiguration().WriteTo.Sink(audit).CreateLogger();
        var code = await SupportCommand.RunAsync(["pack"], new SupportCommandContext(_f.Environment(), () => true, log, capture.Output, capture.Error, TimeZoneInfo.Utc, "u"));
        Assert.Equal(1, code);
        Assert.Contains("Support pack refused", Assert.Single(audit.Events).RenderMessage(), StringComparison.Ordinal);
    }
}

/// <summary>The last review nits: leftovers, restricted stream temps, fail-closed final paths, legacy keys, hand-overs.</summary>
public sealed class SupportReviewNitTests : IDisposable
{
    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    // ---- 1: leftovers ----

    [Fact]
    public void LeftoverNames_AreRecognised_AndNothingElse()
    {
        var staging = SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now));
        Assert.Equal(SupportFixture.Now, SupportPaths.ParseLeftover(SupportPaths.StreamTempNameFor(staging)));
        Assert.Equal(SupportFixture.Now, SupportPaths.ParseLeftover(SupportPaths.PackTempNameFor(SupportPaths.PackNameFor(SupportFixture.Now))));
        Assert.Null(SupportPaths.ParseLeftover("..something.tmp"));
        Assert.Null(SupportPaths.ParseLeftover("." + staging + ".notaguid.tmp"));
        Assert.Null(SupportPaths.ParseLeftover("notes.partial"));
        Assert.Null(SupportPaths.ParseLeftover(SupportPaths.PackNameFor(SupportFixture.Now)));
    }

    [Fact]
    public async Task Leftovers_AreListedWithTheirSize_CountedInTotals_AndCleanedAfterTheGrace()
    {
        var share = VolumeFiles.SupportFolderPath(_f.Root);
        Directory.CreateDirectory(share);
        var staging = SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now.AddHours(-3)));
        var old = Path.Combine(share, SupportPaths.StreamTempNameFor(staging));
        var young = Path.Combine(share, SupportPaths.StreamTempNameFor(SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now.AddMinutes(-5)))));
        File.WriteAllBytes(old, new byte[1000]);
        File.WriteAllBytes(young, new byte[500]);
        var packs = SupportPaths.PacksFolder(_f.DataDirectory);
        Directory.CreateDirectory(packs);
        var packTemp = Path.Combine(packs, SupportPaths.PackTempNameFor(SupportPaths.PackNameFor(SupportFixture.Now.AddDays(-2))));
        File.WriteAllBytes(packTemp, new byte[10]);

        var listing = SupportStore.List(share, SupportTargetKind.Share);
        Assert.Equal(2, listing.Leftovers.Count);
        Assert.Equal(1500, listing.TotalBytes);

        var capture = new CliCapture(CliMode.Plain);
        using var log = new LoggerConfiguration().CreateLogger();
        await SupportCommand.RunAsync(["list"], new SupportCommandContext(_f.Environment([]), () => true, log, capture.Output, capture.Error, TimeZoneInfo.Utc, "u"));
        var output = capture.Result(0, _f.TempPath).Output;
        Assert.Contains("2 leftover file(s) from an interrupted snapshot or pack", output, StringComparison.Ordinal);
        Assert.Contains("1 leftover file(s) from an interrupted snapshot or pack", output, StringComparison.Ordinal);
        Assert.Contains("(share): 0 snapshot(s), 1.5 KiB", output, StringComparison.Ordinal);

        // clean removes them once past the grace, whatever --older-than says.
        var result = SupportStore.Clean(share, SupportFixture.Now.AddDays(-30), SupportFixture.Now);
        Assert.Equal([old], result.Deleted);
        Assert.True(File.Exists(young));
        Assert.Equal([packTemp], SupportStore.Clean(packs, SupportFixture.Now.AddDays(-30), SupportFixture.Now, packs: true).Deleted);
    }

    [Fact]
    public void ManyLeftovers_CountTowardsTheSizeWarning()
    {
        var share = VolumeFiles.SupportFolderPath(_f.Root);
        Directory.CreateDirectory(share);
        for (var i = 0; i < SupportSnapshot.WarnSnapshots + 1; i++)
        {
            File.WriteAllBytes(Path.Combine(share, SupportPaths.StreamTempNameFor(SupportPaths.PartialNameFor(SupportPaths.NameFor("HV01", SupportFixture.Now)))), new byte[1]);
        }

        var listing = SupportStore.List(share, SupportTargetKind.Share);
        Assert.Equal(SupportSnapshot.WarnSnapshots + 1, listing.Leftovers.Count);
    }

    // ---- 2: stream temps restricted at creation ----

    [Fact]
    public async Task StreamTemps_AreCreatedThroughTheRestrictedCreator()
    {
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), "x\n");
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment([new LogsCollector()])).RunAsync(new SupportOptions())).Value);
        var temp = Assert.Single(_f.Files.Created);
        Assert.NotNull(SupportPaths.ParseLeftover(Path.GetFileName(temp)));
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(Path.Combine(written.Folder, LogsCollector.ZipName)));
    }

    // ---- 3: final path fails closed ----

    [Fact]
    public void AnUncheckablePath_IsNotRead_WhenChecksWereAskedFor()
    {
        var file = Path.Combine(_f.Root, "_config", "cluster.json");
        var refused = SupportFiles.ReadShared(file, Path.GetDirectoryName(file), [VolumeFiles.KeysFolderPath(_f.Root)], _ => null);
        Assert.Null(refused.Content);
        Assert.Contains("couldn't be checked", refused.Problem, StringComparison.Ordinal);
        Assert.NotNull(SupportFiles.ReadShared(file, null, null, _ => null).Content);
        Assert.NotNull(SupportFiles.ReadShared(file, Path.GetDirectoryName(file), [VolumeFiles.KeysFolderPath(_f.Root)]).Content);
    }

    [Theory]
    [InlineData(@"\\?\Volume{0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a}\hv\_config", @"\\?\VOLUME{0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a}\hv\_config\", true)]
    [InlineData(@"\\?\Volume{0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a}\hv\_config", @"\\?\Volume{0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a}\hv\_keys", false)]
    public void VolumeGuidPaths_AreComparedLikeWithLike(string a, string b, bool same) => Assert.Equal(same, SupportFiles.SamePath(a, b));

    // ---- 4: legacy keys in pool folders ----

    [Fact]
    public async Task ALegacyKeyInAPoolFolderHyperVOpened_IsCountedApart_WithoutPlanted()
    {
        File.WriteAllText(Path.Combine(_f.Root, "_default", VolumeFiles.LegacyPoolKeyFileName),
            PoolKeyFiles.Serialise(new PoolKey("0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a", SupportFixture.Now, null, null)));
        _f.Acl.Untrust(Path.Combine(_f.Root, "_default"));
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment([])).RunAsync(new SupportOptions())).Value);
        var manifest = SupportJson.Deserialize<SupportManifest>(File.ReadAllText(Path.Combine(written.Folder, SupportManifest.FileName)))!;
        Assert.Equal(1, manifest.Scrubber.LegacyNotUsed);
        Assert.Equal(0, manifest.Scrubber.RejectedCandidates);
        var warning = Assert.Single(written.Warnings, w => w.Contains("legacy key", StringComparison.Ordinal));
        Assert.Contains("Hyper-V grants VMs access", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(written.Warnings, w => w.Contains("planted", StringComparison.Ordinal));
    }

    // ---- 5: a normal hand-over isn't a disagreement ----

    private static HostSnapshotView View(string host, DateTimeOffset observed, Guid owner, long generation) =>
        new(host, host, new VolumesDocument(1, host, observed, observed, null, true,
        [
            new ViewVolume("_default", "pvc-a", new ViewDiskFile(ViewStat.Yes, 1, observed.AddHours(-1)),
                new ViewLease(ViewStat.Yes, ViewLeaseState.Live, owner, owner.ToString()[..4], "HV01", null, observed, observed.AddMinutes(2), generation),
                [], new ViewChain([], false), "free", "free", []),
        ], []), null);

    [Fact]
    public void CrossHost_HandOver_ToAHigherGenerationLater_IsAChange()
    {
        var text = SupportPackViews.CrossHost([View("HV01", SupportFixture.Now, Guid.NewGuid(), 3), View("HV02", SupportFixture.Now.AddSeconds(30), Guid.NewGuid(), 4)]);
        Assert.Contains("changed between snapshots", text, StringComparison.Ordinal);
        Assert.Contains("(handed over to a new owner)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("<- DISAGREE", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossHost_ALowerGenerationSeenLater_OrTheSameGeneration_Disagrees()
    {
        var backwards = SupportPackViews.CrossHost([View("HV01", SupportFixture.Now, Guid.NewGuid(), 4), View("HV02", SupportFixture.Now.AddSeconds(30), Guid.NewGuid(), 3)]);
        Assert.Contains("<- DISAGREE", backwards, StringComparison.Ordinal);
        var same = SupportPackViews.CrossHost([View("HV01", SupportFixture.Now, Guid.NewGuid(), 3), View("HV02", SupportFixture.Now.AddSeconds(30), Guid.NewGuid(), 3)]);
        Assert.Contains("<- DISAGREE", same, StringComparison.Ordinal);
    }
}
