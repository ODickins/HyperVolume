using System.IO.Compression;
using System.Text.Json;
using HyperVolume.Agent.Cluster;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Support.View;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests.Support;

/// <summary><c>support list</c>, <c>clean</c> and <c>pack</c> (owner decision 2026-12-04: pack built now).</summary>
public sealed class SupportPackTests : IDisposable
{
    private const string Key = "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";

    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    private string Share => VolumeFiles.SupportFolderPath(_f.Root);

    private string Local => SupportPaths.LocalFolder(_f.DataDirectory);

    /// <summary>A snapshot of <paramref name="host"/> taken now, with the view collector (and a marker file).</summary>
    private async Task<SnapshotWritten> Snapshot(string host, TimeSpan? at = null)
    {
        if (at is { } offset)
        {
            _f.Time.StepWallClock(offset);
        }

        var env = _f.Environment([new HyperVolumeViewCollector(), new TestCollector("marker", (_, o, _) =>
        {
            o.Text("marker.txt", $"snapshot of {host}");
            return Task.CompletedTask;
        })]) with { HostName = host };
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(env).RunAsync(new SupportOptions())).Value);
        if (at is { } back)
        {
            _f.Time.StepWallClock(-back);
        }

        return written;
    }

    private static string Folder(string parent, string host, DateTimeOffset time, bool partial = false)
    {
        var name = SupportPaths.NameFor(host, time);
        var path = Path.Combine(parent, partial ? SupportPaths.PartialNameFor(name) : name);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "summary.txt"), host);
        return path;
    }

    // ---- clean ----

    [Fact]
    public void Clean_DeletesOnlySnapshotNamesOlderThanTheCutoff_ByTheNamesTime()
    {
        Directory.CreateDirectory(Share);
        var old = Folder(Share, "HV01", SupportFixture.Now.AddDays(-10));
        var oldPartial = Folder(Share, "HV02", SupportFixture.Now.AddDays(-9), partial: true);
        var recent = Folder(Share, "HV01", SupportFixture.Now.AddDays(-1));
        Directory.SetLastWriteTimeUtc(recent, SupportFixture.Now.AddYears(-5).UtcDateTime); // never by last write
        var other = Path.Combine(Share, "keep-me");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(Share, "HV01_20200101T000000000Z.txt"), "a file with a snapshot-like name");

        var result = SupportStore.Clean(Share, SupportFixture.Now.AddDays(-7), SupportFixture.Now);
        Assert.Equal(new[] { old, oldPartial }.Order(StringComparer.Ordinal), result.Deleted.Order(StringComparer.Ordinal));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(other));
        Assert.True(File.Exists(Path.Combine(Share, "HV01_20200101T000000000Z.txt")));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Clean_NeverFollowsAReparsePoint()
    {
        Directory.CreateDirectory(Share);
        var precious = _f.Combine("precious");
        Directory.CreateDirectory(precious);
        File.WriteAllText(Path.Combine(precious, "keep.txt"), "x");

        // A link named like an old snapshot, and a link inside an old snapshot.
        Directory.CreateSymbolicLink(Path.Combine(Share, SupportPaths.NameFor("HV09", SupportFixture.Now.AddDays(-30))), precious);
        var old = Folder(Share, "HV01", SupportFixture.Now.AddDays(-30));
        Directory.CreateSymbolicLink(Path.Combine(old, "link"), precious);

        var result = SupportStore.Clean(Share, SupportFixture.Now.AddDays(-7), SupportFixture.Now);
        Assert.True(File.Exists(Path.Combine(precious, "keep.txt")));
        Assert.Equal(2, result.Warnings.Count);
        Assert.All(result.Warnings, w => Assert.Contains("reparse point", w, StringComparison.Ordinal));
        Assert.Empty(result.Deleted);
        Assert.False(File.Exists(Path.Combine(old, "summary.txt")));
    }

    [Fact]
    public void Clean_DeletesOldPackZips_InThePacksFolderOnly()
    {
        var packs = SupportPaths.PacksFolder(_f.DataDirectory);
        Directory.CreateDirectory(packs);
        var oldPack = Path.Combine(packs, SupportPaths.PackNameFor(SupportFixture.Now.AddDays(-20)));
        var newPack = Path.Combine(packs, SupportPaths.PackNameFor(SupportFixture.Now));
        File.WriteAllText(oldPack, "");
        File.WriteAllText(newPack, "");
        File.WriteAllText(Path.Combine(packs, "notes.zip"), "");
        Assert.Equal([oldPack], SupportStore.Clean(packs, SupportFixture.Now.AddDays(-7), SupportFixture.Now, packs: true).Deleted);
        Assert.True(File.Exists(newPack));
        Assert.True(File.Exists(Path.Combine(packs, "notes.zip")));
    }

    // ---- list ----

    [Fact]
    public async Task List_ShowsNewestFirst_PartialAsIncomplete_AndFailedCounts()
    {
        var first = await Snapshot("hv01");
        _f.Time.Advance(TimeSpan.FromMinutes(1));
        var second = await Snapshot("hv02");
        Folder(Share, "HV03", SupportFixture.Now.AddDays(-1), partial: true);
        var listing = SupportStore.List(Share, SupportTargetKind.Share);
        Assert.Equal([Path.GetFileName(second.Folder), Path.GetFileName(first.Folder), ".HV03_20261203T104102000Z.partial"], listing.Snapshots.Select(s => s.Name.FolderName));
        Assert.Null(listing.Snapshots[2].FailedCollectors);
        Assert.Equal(0, listing.Snapshots[0].FailedCollectors);
        Assert.True(listing.Snapshots[0].SizeBytes > 0);
    }

    // ---- pack: selection ----

    private static StoredSnapshot Stored(string host, int minutes, bool partial = false, string source = SupportTargetKind.Share)
    {
        var name = SupportPaths.NameFor(host, SupportFixture.Now.AddMinutes(minutes));
        return new StoredSnapshot(name, source, SupportPaths.Parse(partial ? SupportPaths.PartialNameFor(name) : name)!, 1, 0);
    }

    [Fact]
    public void Select_TakesTheNewestOfEachHost_PerSource_AndNeverAPartial()
    {
        var picked = SupportPack.Select(
            [Stored("HV01", -10), Stored("HV01", -5), Stored("HV01", -1, partial: true), Stored("HV02", -20), Stored("HV01", -30, source: SupportTargetKind.Local)],
            new PackOptions());
        Assert.Equal([("HV01", -30, SupportTargetKind.Local), ("HV01", -5, SupportTargetKind.Share), ("HV02", -20, SupportTargetKind.Share)],
            picked.Select(p => (p.Name.Host, (int)(p.Name.TimeUtc - SupportFixture.Now).TotalMinutes, p.Source)).ToList());
    }

    [Fact]
    public void Select_Since_And_Hosts()
    {
        var found = new[] { Stored("HV01", -10), Stored("HV01", -5), Stored("HV02", -20), Stored("HV02", -1) };
        Assert.Equal(3, SupportPack.Select(found, new PackOptions(Since: SupportFixture.Now.AddMinutes(-15))).Count);
        Assert.All(SupportPack.Select(found, new PackOptions(Hosts: ["hv02"])), s => Assert.Equal("HV02", s.Name.Host));
    }

    [Fact]
    public void MissingHosts_NamesLiveHostsWithoutAFreshSnapshot()
    {
        var warnings = SupportPack.MissingHosts(["hv01", "hv02", "hv03"], [Stored("HV01", -10), Stored("HV02", -60 * 25)], SupportFixture.Now).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Contains("host hv02 is live but has no snapshot from the last 24 h", warnings[0], StringComparison.Ordinal);
        Assert.Contains("run 'HyperVolume.Agent.exe support snapshot' on hv03", warnings[1], StringComparison.Ordinal);
    }

    // ---- pack: the zip ----

    [Fact]
    public async Task Pack_ZipsTheNewestOfEveryHost_WithCrossHostAndHeldByFiles_AndWarnsAboutMissingHosts()
    {
        await Snapshot("hv01", TimeSpan.FromMinutes(-30));
        await Snapshot("hv01");
        await Snapshot("hv02");
        Folder(Share, "HV02", SupportFixture.Now.AddMinutes(5), partial: true);
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.WriteAllText(HostStatusService.FileFor(_f.Root, "hv03"), JsonSerializer.Serialize(new { hostName = "hv03", agentVersion = "0.1.0", lastHeartbeatUtc = SupportFixture.Now.AddMinutes(-2) }));

        var written = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Equal(SupportPaths.PacksFolder(_f.DataDirectory), Path.GetDirectoryName(written.File));
        Assert.Contains(Path.Combine(Path.GetDirectoryName(written.File)!, "." + Path.GetFileName(written.File) + ".partial"), _f.Files.Created); // C3: temp, then renamed
        Assert.False(File.Exists(_f.Files.Created[0]));
        Assert.Contains(SupportPaths.PacksFolder(_f.DataDirectory), _f.Folders.Created);
        Assert.Equal(["HV01", "HV02"], written.Included.Select(s => s.Name.Host));
        Assert.Contains(written.Warnings, w => w.Contains("host hv03 is live", StringComparison.Ordinal));

        using var zip = ZipFile.OpenRead(written.File);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("cross-host.txt", names);
        Assert.Contains("held-by-host.txt", names);
        Assert.Contains("pack.txt", names);
        Assert.Contains(names, n => n.StartsWith("HV01_20261204T104102000Z/marker.txt", StringComparison.Ordinal));
        Assert.DoesNotContain(names, n => n.Contains("partial", StringComparison.Ordinal));
        Assert.DoesNotContain(names, n => n.StartsWith("HV01_20261204T101102000Z", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_ReScrubsEveryEntry_InnerZipsIncluded()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), "fine\n");
        var env = _f.Environment([new LogsCollector()]);
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(env).RunAsync(new SupportOptions())).Value);

        // Planted after the snapshot (the pack must not trust what snapshot wrote): in a text file and inside logs.zip.
        File.AppendAllText(Path.Combine(written.Folder, "summary.txt"), $"tampered {Key}\n");
        var logs = Path.Combine(written.Folder, LogsCollector.ZipName);
        using (var zip = ZipFile.Open(logs, ZipArchiveMode.Update))
        {
            using var writer = new StreamWriter(zip.CreateEntry("extra.log").Open());
            writer.Write($"line {Key.ToUpperInvariant()}\n");
        }

        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Equal(2, pack.ScrubbedKeys);
        SupportOutputScan.AssertNoKey(SupportOutputScan.ZipText(pack.File), [Key]);
        using var packed = ZipFile.OpenRead(pack.File);
        Assert.Equal(0, packed.Entries.Single(e => e.FullName.EndsWith(LogsCollector.ZipName, StringComparison.Ordinal)).CompressedLength
            - packed.Entries.Single(e => e.FullName.EndsWith(LogsCollector.ZipName, StringComparison.Ordinal)).Length);
    }

    [Fact]
    public async Task Pack_NeverFollowsAJunctionInASnapshot_ToTheKeys()
    {
        _f.WriteKey(PoolNames.DefaultFolder, Key);
        var written = await Snapshot("hv01");
        Directory.CreateSymbolicLink(Path.Combine(written.Folder, "keys-link"), VolumeFiles.KeysFolderPath(_f.Root));
        File.CreateSymbolicLink(Path.Combine(written.Folder, "key.json"), Path.Combine(VolumeFiles.KeysFolderPath(_f.Root), "_default.json"));

        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        using var zip = ZipFile.OpenRead(pack.File);
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("keys-link", StringComparison.Ordinal) || e.FullName.EndsWith("key.json", StringComparison.Ordinal));
        Assert.Equal(2, pack.Warnings.Count(w => w.Contains("reparse point", StringComparison.Ordinal)));
        SupportOutputScan.AssertNoKey(SupportOutputScan.ZipText(pack.File), [Key]);
    }

    [Fact]
    public async Task Pack_SkipsAnUntrustedSupportFolder_AndAReparsePointSnapshot()
    {
        await Snapshot("hv01");
        _f.Acl.Untrust(Share);
        var refused = Assert.IsType<PackRefused>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Contains(refused.Warnings, w => w.Contains("is not used", StringComparison.Ordinal));

        _f.Acl.Results.Clear();
        var elsewhere = _f.Combine("elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(Path.Combine(Share, SupportPaths.NameFor("HV07", SupportFixture.Now)), elsewhere);
        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.DoesNotContain(pack.Included, s => s.Name.Host == "HV07");
        Assert.Contains(pack.Warnings, w => w.Contains("reparse point", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_IncludesLocalSnapshots_Marked()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        await Snapshot("hv01");
        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        Assert.Equal(SupportTargetKind.Local, Assert.Single(pack.Included).Source);
        using var zip = ZipFile.OpenRead(pack.File);
        Assert.Contains(zip.Entries, e => e.FullName.StartsWith("local/HV01_", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Pack_Out_UnderTheRoot_OrExisting_IsRefused()
    {
        await Snapshot("hv01");
        Assert.Equal(2, Assert.IsType<PackRefused>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions(Out: Path.Combine(_f.Root, "x.zip")))).Value).ExitCode);
        var existing = _f.Combine("exists.zip");
        File.WriteAllText(existing, "");
        Assert.Equal(2, Assert.IsType<PackRefused>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions(Out: existing))).Value).ExitCode);
        var ok = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions(Out: _f.Combine("out.zip")))).Value);
        Assert.Equal(_f.Combine("out.zip"), ok.File);
    }

    [Fact]
    public async Task Pack_NotEnoughSpace_IsRefused()
    {
        await Snapshot("hv01");
        _f.DiskSpace.FreeBytes = 10;
        Assert.Contains("not enough free space", Assert.IsType<PackRefused>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value).Reason, StringComparison.Ordinal);
    }

    // ---- cross-host and held-by-host ----

    private static readonly DateTimeOffset Seen = SupportFixture.Now;

    private static ViewVolume Row(string name, string stat, DateTimeOffset? written = null, long? generation = null, string? owner = null, ViewAttachment? attached = null) =>
        new("_default", name, new ViewDiskFile(stat, stat == ViewStat.Yes ? 1 : null, written),
            generation is null ? new ViewLease(ViewStat.No, ViewLeaseState.None)
                : new ViewLease(ViewStat.Yes, ViewLeaseState.Live, Guid.Parse(owner == "b" ? "22222222-2222-2222-2222-222222222222" : "11111111-1111-1111-1111-111111111111"),
                    owner ?? "a", "HV01", Seen.AddMinutes(-10), Seen.AddSeconds(-5), Seen.AddMinutes(2), generation, LastWriteUtc: Seen.AddMinutes(-30)),
            attached is null ? [] : [attached], new ViewChain([], false), "free", "free", []);

    private static HostSnapshotView View(string host, DateTimeOffset observed, params ViewVolume[] rows) =>
        new(host, $"{host}_x", new VolumesDocument(1, host, observed, observed, null, true, rows, []), null);

    [Fact]
    public void CrossHost_FlagsDisagreements_WhenTheSnapshotsAreClose_AndTheFilesUnchanged()
    {
        var text = SupportPackViews.CrossHost(
        [
            View("HV01", Seen, Row("pvc-a", ViewStat.Yes, Seen.AddHours(-1)), Row("pvc-b", ViewStat.Yes, Seen.AddHours(-1), generation: 3)),
            View("HV02", Seen.AddSeconds(40), Row("pvc-a", ViewStat.No), Row("pvc-b", ViewStat.Yes, Seen.AddHours(-1), generation: 4, owner: "b")),
        ]);
        Assert.Contains("_default/pvc-a: <- DISAGREE: HV01 sees the .vhdx, HV02 doesn't", text, StringComparison.Ordinal);
        // The later snapshot (HV02) sees a new owner at a higher generation: a normal hand-over, not a disagreement.
        Assert.Contains("_default/pvc-b: changed between snapshots: HV01 read lease a@HV01 generation 3, HV02 read b@HV01 generation 4 (handed over to a new owner)", text, StringComparison.Ordinal);
        Assert.Contains("DISAGREEMENTS (1)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossHost_SaysChangedBetweenSnapshots_WhenTheyAreFarApart_OrTheFileChanged()
    {
        var far = SupportPackViews.CrossHost(
        [
            View("HV01", Seen, Row("pvc-a", ViewStat.Yes, Seen.AddHours(-1))),
            View("HV02", Seen.AddMinutes(10), Row("pvc-a", ViewStat.No)),
        ]);
        Assert.Contains("_default/pvc-a: changed between snapshots: HV01 sees the .vhdx, HV02 doesn't", far, StringComparison.Ordinal);
        Assert.DoesNotContain("<- DISAGREE", far, StringComparison.Ordinal);

        var changed = SupportPackViews.CrossHost(
        [
            View("HV01", Seen, Row("pvc-a", ViewStat.Yes, Seen.AddSeconds(5))),
            View("HV02", Seen.AddSeconds(30), Row("pvc-a", ViewStat.No)),
        ]);
        Assert.Contains("changed between snapshots", changed, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossHost_FlagsAVolumeAttachedOnTwoHosts_AndAVolumeOneHostDidntSee()
    {
        var att = new ViewAttachment(Guid.NewGuid(), "node-1", "Running", 0, 1, null, "pvc-a.vhdx", false, []);
        var text = SupportPackViews.CrossHost(
        [
            View("HV01", Seen, Row("pvc-a", ViewStat.Yes, Seen.AddHours(-1), attached: att), Row("pvc-only", ViewStat.Yes, Seen.AddHours(-1))),
            View("HV02", Seen.AddSeconds(10), Row("pvc-a", ViewStat.Yes, Seen.AddHours(-1), attached: att with { VmName = "node-2" })),
        ]);
        Assert.Contains("_default/pvc-a: <- DISAGREE: attached on both HV01 (node-1) and HV02 (node-2)", text, StringComparison.Ordinal);
        Assert.Contains("_default/pvc-only: <- DISAGREE: HV01 sees the .vhdx, HV02 doesn't", text, StringComparison.Ordinal);
        Assert.Contains("(not seen)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void HeldByHost_MergesEveryHostsLeaseTable()
    {
        HeldLease Lease(string name, string status) => new("_default", name, Guid.NewGuid(), "node-1", "Running", "HV01", Seen.AddSeconds(-10), Seen.AddSeconds(110), 10, 1, status, "0:1", false, null);
        var text = SupportPackViews.HeldByHost(
        [
            new HostSnapshotView("HV01", "HV01_x", null, new HeldByDocument(1, "HV01", Seen, "Running", 0, 0, [Lease("pvc-b", "ok"), Lease("pvc-a", "ok")], [], null)),
            new HostSnapshotView("HV02", "HV02_x", null, new HeldByDocument(1, "HV02", Seen, "Stopped", 1, 0, [Lease("pvc-a", "EXPIRED")], [], null)),
            new HostSnapshotView("HV03", "HV03_x", null, null),
        ]);
        var rows = text.Split('\n').Where(l => l.StartsWith("_default", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, rows.Count);
        Assert.StartsWith("_default  pvc-a  HV01", rows[0], StringComparison.Ordinal);
        Assert.StartsWith("_default  pvc-a  HV02", rows[1], StringComparison.Ordinal);
        Assert.Contains("EXPIRED", rows[1], StringComparison.Ordinal);
        Assert.Contains("# HV02: 1 lease(s) maintained (1 problem(s)), 0 disk(s) held (0 problem(s)); observed 2026-12-04T10:41:02Z; service Stopped", text, StringComparison.Ordinal);
        Assert.Contains("# HV03: no held-by-this-host view", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pack_CrossHost_FromRealSnapshots_SeesBothHosts()
    {
        var disk = VolumeFiles.DiskPath(_f.Root, new VolumeKey(PoolNames.DefaultFolder, "pvc-shared"));
        File.WriteAllBytes(disk, new byte[1]);
        File.SetLastWriteTimeUtc(disk, SupportFixture.Now.UtcDateTime.AddHours(-1));
        _f.HyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(disk));
        await Snapshot("hv01");
        await Snapshot("hv02");
        var pack = Assert.IsType<PackWritten>((await new SupportPack(_f.Environment()).RunAsync(new PackOptions())).Value);
        var cross = SupportOutputScan.ZipText(pack.File).Single(f => f.Name.EndsWith("!cross-host.txt", StringComparison.Ordinal)).Text;
        Assert.Contains("_default/pvc-shared  HV01", cross, StringComparison.Ordinal);
        Assert.Contains("_default/pvc-shared  HV02", cross, StringComparison.Ordinal);
        Assert.Contains("attached on both HV01 (node-1) and HV02 (node-1)", cross, StringComparison.Ordinal);
    }
}
