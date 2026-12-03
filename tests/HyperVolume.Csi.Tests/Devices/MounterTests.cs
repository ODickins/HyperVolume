extern alias driver;

using System.Text.Json;
using driver::HyperVolume.Csi.Devices;
using driver::HyperVolume.Csi.Rules;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary><see cref="Mounter"/> over a fake exec: findmnt parsing, realpath comparison, pinned options, bind + ro.</summary>
public sealed class MounterTests : IDisposable
{
    private const string Dev = "/dev/sdb";

    // Real `findmnt --task 1 --json --list --output TARGET,SOURCE,MAJ:MIN,FSTYPE,OPTIONS,PROPAGATION` shape (util-linux 2.41).
    private const string RealShape = """
        {
           "filesystems": [
              {
                 "target": "/",
                 "source": "/dev/sda1",
                 "maj:min": "8:1",
                 "fstype": "ext4",
                 "options": "rw,relatime",
                 "propagation": "shared"
              },{
                 "target": "/dev",
                 "source": "devtmpfs",
                 "maj:min": "0:5",
                 "fstype": "devtmpfs",
                 "options": "rw,nosuid,size=4027004k,nr_inodes=1006751,mode=755,inode64",
                 "propagation": "shared"
              },{
                 "target": "/var/lib/kubelet/plugins/kubernetes.io/csi/csi.hypervolume.io/abc/globalmount",
                 "source": "/dev/sdb",
                 "maj:min": "8:16",
                 "fstype": "xfs",
                 "options": "rw,relatime,attr2,inode64,logbufs=8,logbsize=32k,noquota",
                 "propagation": "shared"
              },{
                 "target": "/var/lib/kubelet/pods/p1/volumes/kubernetes.io~csi/pvc-1/mount",
                 "source": "/dev/sdb",
                 "maj:min": "8:16",
                 "fstype": "xfs",
                 "options": "ro,relatime,attr2,inode64,logbufs=8,logbsize=32k,noquota",
                 "propagation": "shared"
              }
           ]
        }
        """;

    private readonly FakeExec _exec = new();
    private readonly Mounter _mounter;
    private readonly TempFolder _temp = new();

    public MounterTests()
    {
        _mounter = new Mounter(_exec);
        _exec.Answer(KnownTools.Findmnt, 0, RealShape);
    }

    public void Dispose() => _temp.Dispose();

    [LinuxFact]
    public void FindmntJson_ParsesTheRealShape()
    {
        var table = Assert.IsType<MountTable>(FindmntJson.Parse(RealShape).Value);
        Assert.Equal(4, table.Entries.Count);
        Assert.Equal(
            new MountEntry("/dev", "devtmpfs", new DeviceNumber(0, 5), "devtmpfs", "rw,nosuid,size=4027004k,nr_inodes=1006751,mode=755,inode64", "shared"),
            table.Entries[1]);
        Assert.Equal(2, table.Of(new DeviceNumber(8, 16)).Count);
        Assert.Empty(table.Of(new DeviceNumber(8, 32)));
    }

    [LinuxTheory]
    [InlineData("", "printed nothing")]
    [InlineData("   \n", "printed nothing")]
    [InlineData("{", "isn't valid JSON")]
    [InlineData("[]", "no \"filesystems\" array")]
    [InlineData("{\"filesystems\": {}}", "no \"filesystems\" array")]
    [InlineData("{\"filesystems\": [{\"source\": \"/dev/sdb\"}]}", "no target")]
    [InlineData("{\"filesystems\": [1]}", "no target")]
    public void FindmntJson_RefusesWhatIsntAMountTable(string stdout, string reason)
    {
        Assert.Contains(reason, Assert.IsType<MountTableUnavailable>(FindmntJson.Parse(stdout).Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void FindmntJson_ToleratesMissingOptionalColumns()
    {
        var table = Assert.IsType<MountTable>(FindmntJson.Parse("{\"filesystems\": [{\"target\": \"/x\", \"maj:min\": null}]}").Value);
        Assert.Equal(new MountEntry("/x", "", null, "", "", ""), Assert.Single(table.Entries));
    }

    [LinuxFact]
    public async Task HostTable_IsPid1s_FromFindmnt()
    {
        Assert.IsType<MountTable>((await _mounter.ReadHostMountsAsync(CancellationToken.None)).Value);
        var (tool, arguments) = Assert.Single(_exec.Calls);
        Assert.Equal(KnownTools.Findmnt, tool);
        Assert.Equal(["--task", "1", "--json", "--list", "--output", "TARGET,SOURCE,MAJ:MIN,FSTYPE,OPTIONS,PROPAGATION"], arguments);

        _exec.Answer(KnownTools.Findmnt, 1, stderr: "findmnt: can't read /proc/1/mountinfo");
        Assert.Contains("can't read", Assert.IsType<MountTableUnavailable>((await _mounter.ReadHostMountsAsync(CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public async Task IsMountPoint_ComparesAfterRealpath()
    {
        var real = Directory.CreateDirectory(_temp.File("real")).FullName;
        var link = _temp.File("link");
        File.CreateSymbolicLink(link, real);
        var resolved = HostPaths.Resolve(real);
        AnswerTable(Entry(resolved, "8:16"));

        Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(link, CancellationToken.None)).Value);
        Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(real + "/", CancellationToken.None)).Value);
        Assert.IsType<MountPoint>((await _mounter.IsMountPointAsync(_temp.File("real/../real"), CancellationToken.None)).Value);
        Assert.IsType<NotAMountPoint>((await _mounter.IsMountPointAsync(_temp.Path, CancellationToken.None)).Value);
    }

    [LinuxFact]
    public void Resolve_NormalisesAPathThatDoesntExist()
    {
        Assert.Equal("/nonexistent/hypervolume/x", HostPaths.Resolve("/nonexistent/hypervolume/./y/../x/"));
        Assert.Equal("/", HostPaths.Resolve("/"));
    }

    [LinuxFact]
    public async Task StagingObservation_IsTheTopMountsDevice()
    {
        var staging = "/nonexistent/staging";
        AnswerTable(Entry(staging, "8:16"), Entry("/other", "8:48"), Entry(staging, "8:32"));
        Assert.Equal(new StagingObservation(true, new DeviceNumber(8, 32)), (await _mounter.ObserveStagingAsync(staging, CancellationToken.None)).Value);

        AnswerTable(Entry("/other", "8:48"));
        Assert.Equal(StagingObservation.NotMounted, (await _mounter.ObserveStagingAsync(staging, CancellationToken.None)).Value);

        _exec.Answer(KnownTools.Findmnt, 1);
        Assert.IsType<MountTableUnavailable>((await _mounter.ObserveStagingAsync(staging, CancellationToken.None)).Value);
    }

    [LinuxFact]
    public async Task MountsOf_ListsEveryMountOfTheDevice()
    {
        var mounts = Assert.IsType<DeviceMounts>((await _mounter.MountsOfAsync(new DeviceNumber(8, 16), CancellationToken.None)).Value);
        Assert.Equal(2, mounts.Entries.Count);
    }

    [LinuxFact]
    public async Task Mount_Xfs_UsesTheKernelDefaults_AndNeverNouuid()
    {
        Assert.IsType<MountDone>((await _mounter.MountAsync(Dev, "/staging", "xfs", [], CancellationToken.None)).Value);
        Assert.Equal(["-t", "xfs", Dev, "/staging"], Single(KnownTools.Mount));

        var refused = await _mounter.MountAsync(Dev, "/staging", "xfs", ["nouuid"], CancellationToken.None);
        Assert.Contains("nouuid", Assert.IsType<MountFailed>(refused.Value).Reason, StringComparison.Ordinal);
        Assert.Single(_exec.Calls);
    }

    [LinuxFact]
    public async Task Mount_Ext4_PinsErrorsRemountRo_AndAppendsExtraOptions()
    {
        Assert.IsType<MountDone>((await _mounter.MountAsync(Dev, "/staging", "ext4", ["noatime"], CancellationToken.None)).Value);
        Assert.Equal(["-t", "ext4", "-o", "errors=remount-ro,noatime", Dev, "/staging"], Single(KnownTools.Mount));
    }

    [LinuxFact]
    public async Task Mount_Ext4_AnAllowedErrorsOption_ReplacesThePinnedOne()
    {
        Assert.IsType<MountDone>((await _mounter.MountAsync(Dev, "/staging", "ext4", ["errors=panic"], CancellationToken.None)).Value);
        Assert.Equal(["-t", "ext4", "-o", "errors=panic", Dev, "/staging"], Single(KnownTools.Mount));
    }

    [LinuxTheory]
    [InlineData("ro,nouuid")]
    [InlineData("")]
    [InlineData("a b")]
    public async Task Mount_RefusesOptionsThatCouldSmuggleOthers(string option)
    {
        Assert.IsType<MountFailed>((await _mounter.MountAsync(Dev, "/staging", "xfs", [option], CancellationToken.None)).Value);
        Assert.Empty(_exec.Calls);
    }

    [LinuxFact]
    public async Task Mount_FailureCarriesStderr_AndUnknownFsIsRefused()
    {
        _exec.Answer(KnownTools.Mount, 32, stderr: "mount: /staging: wrong fs type, bad option, bad superblock on /dev/sdb.");
        Assert.Contains("wrong fs type", Assert.IsType<MountFailed>((await _mounter.MountAsync(Dev, "/staging", "xfs", [], CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
        Assert.IsType<MountFailed>((await _mounter.MountAsync(Dev, "/staging", "btrfs", [], CancellationToken.None)).Value);
    }

    [LinuxFact]
    public async Task BindMount_ReadOnly_BindsThenRemountsRo()
    {
        Assert.IsType<MountDone>((await _mounter.BindMountAsync("/staging", "/target", readOnly: true, CancellationToken.None)).Value);
        Assert.Equal(
            [["--bind", "/staging", "/target"], ["-o", "remount,bind,ro", "/target"]],
            _exec.Calls.Select(c => c.Arguments).ToArray());
    }

    [LinuxFact]
    public async Task BindMount_ReadWrite_IsOneBind()
    {
        Assert.IsType<MountDone>((await _mounter.BindMountAsync("/staging", "/target", readOnly: false, CancellationToken.None)).Value);
        Assert.Equal(["--bind", "/staging", "/target"], Single(KnownTools.Mount));
    }

    [LinuxFact]
    public async Task BindMount_ReadOnly_UndoesTheBindWhenTheRemountFails()
    {
        _exec.Answer(KnownTools.Mount, (arguments, _) => Task.FromResult<ExecResult>(
            arguments[0] == "--bind" ? new ExecCompleted(0, "", "") : new ExecCompleted(32, "", "mount: remount failed")));
        Assert.Contains("remount failed", Assert.IsType<MountFailed>((await _mounter.BindMountAsync("/staging", "/target", true, CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
        Assert.Equal(["/target"], Single(KnownTools.Umount));
    }

    [LinuxFact]
    public async Task Unmount_NotMounted_IsDone_WithoutUmount()
    {
        Assert.IsType<MountDone>((await _mounter.UnmountAsync("/nonexistent/staging", CancellationToken.None)).Value);
        Assert.DoesNotContain(_exec.Calls, c => c.Tool == KnownTools.Umount);
    }

    [LinuxFact]
    public async Task Unmount_Mounted_UnmountsAndChecksAgain()
    {
        var staging = "/nonexistent/staging";
        var unmounted = false;
        _exec.Answer(KnownTools.Findmnt, (_, _) => Task.FromResult<ExecResult>(new ExecCompleted(0, unmounted ? Table() : Table(Entry(staging, "8:16")), "")));
        _exec.Answer(KnownTools.Umount, (_, _) =>
        {
            unmounted = true;
            return Task.FromResult<ExecResult>(new ExecCompleted(0, "", ""));
        });

        Assert.IsType<MountDone>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value);
        Assert.Equal([staging], Single(KnownTools.Umount));
    }

    [LinuxFact]
    public async Task Unmount_StillMounted_Fails()
    {
        var staging = "/nonexistent/staging";
        AnswerTable(Entry(staging, "8:16"), Entry(staging, "8:16"));
        Assert.Contains("still a mount point", Assert.IsType<MountFailed>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value).Reason, StringComparison.Ordinal);

        _exec.Answer(KnownTools.Umount, 32, stderr: "umount: /nonexistent/staging: target is busy.");
        Assert.Contains("target is busy", Assert.IsType<MountFailed>((await _mounter.UnmountAsync(staging, CancellationToken.None)).Value).Reason, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void MountOptions_ArePinned()
    {
        Assert.Empty(MountOptions.Xfs);
        Assert.Equal(["errors=remount-ro"], MountOptions.Ext4);
        Assert.Contains("nouuid", MountOptions.Forbidden);
        Assert.Null(MountOptions.For("btrfs"));
    }

    private string[] Single(string tool) => Assert.Single(_exec.Calls, c => c.Tool == tool).Arguments;

    private void AnswerTable(params object[] entries) => _exec.Answer(KnownTools.Findmnt, 0, Table(entries));

    private static object Entry(string target, string majMin) =>
        new Dictionary<string, string> { ["target"] = target, ["source"] = "/dev/x", ["maj:min"] = majMin, ["fstype"] = "xfs", ["options"] = "rw", ["propagation"] = "shared" };

    private static string Table(params object[] entries) => JsonSerializer.Serialize(new Dictionary<string, object[]> { ["filesystems"] = entries });
}

/// <summary>mountinfo parsing and the §3 startup self-check against fake trees.</summary>
public sealed class StartupSelfCheckTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly string _kubelet;

    public StartupSelfCheckTests()
    {
        _kubelet = HostPaths.Resolve(Directory.CreateDirectory(_temp.File("kubelet")).FullName);
        Directory.CreateDirectory(Path.Combine(_kubelet, "pods"));
        Directory.CreateDirectory(Path.Combine(_kubelet, "plugins"));
    }

    public void Dispose() => _temp.Dispose();

    private string Root(string optional = "shared:1") => $"21 1 8:1 / / rw,relatime {optional} - ext4 /dev/sda1 rw";

    private string Kubelet(string optional = "shared:7", string? mountPoint = null) =>
        $"30 21 8:1 {_kubelet} {mountPoint ?? _kubelet} rw,relatime {optional} - ext4 /dev/sda1 rw";

    private static string Dev(string fs = "devtmpfs") => $"25 21 0:5 / /dev rw,nosuid shared:2 - {fs} {fs} rw,mode=755";

    private SelfCheckResult Check(params string[] lines) => StartupSelfCheck.Check(_kubelet, string.Join('\n', lines) + "\n");

    [LinuxFact]
    public void SharedKubeletMount_WithPodsAndPlugins_AndHostDev_Passes()
    {
        Assert.IsType<SelfCheckPassed>(Check(Root("master:1"), Dev(), Kubelet()).Value);
    }

    [LinuxFact]
    public void KubeletDirOnASharedParentMount_Passes()
    {
        // Not a mount point itself: the mount it lives on decides.
        Assert.IsType<SelfCheckPassed>(Check(Root(), Dev()).Value);
    }

    [LinuxTheory]
    [InlineData("", "private")]
    [InlineData("master:3", "slave")]
    [InlineData("unbindable", "unbindable")]
    public void KubeletMountNotShared_Fails(string optional, string propagation)
    {
        var problem = Assert.Single(Assert.IsType<SelfCheckFailed>(Check(Root(), Dev(), Kubelet(optional)).Value).Problems);
        Assert.Contains($"{propagation} propagation", problem, StringComparison.Ordinal);
        Assert.Contains("Bidirectional", problem, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void SharedAndSlave_CountsAsShared()
    {
        Assert.IsType<SelfCheckPassed>(Check(Root(), Dev(), Kubelet("shared:7 master:3")).Value);
    }

    [LinuxFact]
    public void TheTopmostOfStackedMounts_Decides()
    {
        Assert.IsType<SelfCheckFailed>(Check(Root(), Dev(), Kubelet(), Kubelet("")).Value);
        Assert.IsType<SelfCheckPassed>(Check(Root(), Dev(), Kubelet(""), Kubelet()).Value);
    }

    [LinuxFact]
    public void KubeletDirWithoutPluginsOrPods_Fails()
    {
        Directory.Delete(Path.Combine(_kubelet, "plugins"));
        Directory.Delete(Path.Combine(_kubelet, "pods"));
        var problem = Assert.Single(Assert.IsType<SelfCheckFailed>(Check(Root(), Dev(), Kubelet()).Value).Problems);
        Assert.Contains("no pods/ or plugins/", problem, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void MissingKubeletDir_Fails()
    {
        var result = StartupSelfCheck.Check(_temp.File("nope"), string.Join('\n', Root(), Dev()));
        Assert.Contains("doesn't exist", Assert.Single(Assert.IsType<SelfCheckFailed>(result.Value).Problems), StringComparison.Ordinal);
    }

    [LinuxTheory]
    [InlineData("tmpfs", "/dev is tmpfs, not the host's devtmpfs")]
    [InlineData(null, "/dev isn't a mount")]
    public void ContainerDev_Fails(string? fs, string message)
    {
        var lines = fs is null ? new[] { Root(), Kubelet() } : [Root(), Dev(fs), Kubelet()];
        Assert.Contains(message, Assert.Single(Assert.IsType<SelfCheckFailed>(Check(lines).Value).Problems), StringComparison.Ordinal);
    }

    [LinuxFact]
    public void EveryProblem_IsReported()
    {
        Directory.Delete(Path.Combine(_kubelet, "pods"));
        Assert.Equal(3, Assert.IsType<SelfCheckFailed>(Check(Root(), Dev("tmpfs"), Kubelet("")).Value).Problems.Count);
    }

    [LinuxFact]
    public void UnparseableMountinfo_Fails()
    {
        Assert.Contains("line 2", Assert.Single(Assert.IsType<SelfCheckFailed>(Check(Root(), "garbage").Value).Problems), StringComparison.Ordinal);
    }

    [LinuxFact]
    public void MountInfo_ParsesFieldsAndUnescapesPaths()
    {
        var parsed = Assert.IsType<MountInfoEntries>(MountInfo.Parse(
            "36 35 98:0 /mnt1 /mnt/with\\040space rw,noatime master:1 shared:4 - ext3 /dev/root\\011x rw,errors=continue\n").Value);
        var entry = Assert.Single(parsed.Entries);
        Assert.Equal(
            (36, 35, new DeviceNumber(98, 0), "/mnt1", "/mnt/with space", "rw,noatime", "ext3", "/dev/root\tx"),
            (entry.MountId, entry.ParentId, entry.Device, entry.Root, entry.MountPoint, entry.Options, entry.FsType, entry.Source));
        Assert.Equal(["master:1", "shared:4"], entry.OptionalFields);
        Assert.Equal("shared,slave", entry.Propagation);
    }

    [LinuxFact]
    public void MountInfo_ParsesThisMachinesTable()
    {
        var parsed = Assert.IsType<MountInfoEntries>(MountInfo.Parse(File.ReadAllText("/proc/self/mountinfo")).Value);
        Assert.Contains(parsed.Entries, e => e.MountPoint == "/");
        Assert.NotNull(MountInfo.Containing(parsed.Entries, "/proc/self"));
    }

    [LinuxFact]
    public void Run_ReadsTheGivenMountinfoFile()
    {
        var file = _temp.File("mountinfo");
        File.WriteAllText(file, string.Join('\n', Root(), Dev(), Kubelet()) + "\n");
        Assert.IsType<SelfCheckPassed>(new StartupSelfCheck(file).Run(_kubelet).Value);
        Assert.IsType<SelfCheckFailed>(new StartupSelfCheck(_temp.File("missing")).Run(_kubelet).Value);
    }
}
