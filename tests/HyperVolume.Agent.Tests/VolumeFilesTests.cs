using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Reconciliation;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests;

public class VolumeFilesTests
{
    private const string Root = @"C:\ClusterStorage\Volume1\hypervolume";
    private const string Name = "pvc-0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";

    [Fact]
    public void Stat_TellsFoundFromConfirmedNotFound()
    {
        using var dir = new TempDirectory();
        var file = dir.Combine("pvc-a.vhdx");
        File.WriteAllText(file, "");

        Assert.IsType<VolumeFileFound>(VolumeFiles.Stat(file).Value);
        Assert.IsType<VolumeFileNotFound>(VolumeFiles.Stat(dir.Combine("pvc-b.vhdx")).Value);
        Assert.IsType<VolumeFileNotFound>(VolumeFiles.Stat(dir.Combine("no-pool", "pvc-a.vhdx")).Value);
    }

    [Fact]
    public void Paths_ArePoolFolderPlusName()
    {
        var key = new VolumeKey("prod-k3s", Name);

        Assert.Equal($@"{Root}\prod-k3s\{Name}.vhdx", VolumeFiles.DiskPath(Root, key));
        Assert.Equal($@"{Root}\prod-k3s\{Name}.lease", VolumeFiles.LeasePath(Root, key));
        Assert.Equal($"prod-k3s/{Name}", key.ToString());
    }

    [Theory]
    [InlineData(Name + ".vhdx", VolumeFileKind.Disk, Name)]
    [InlineData(Name + ".VHDX", VolumeFileKind.Disk, Name)]
    [InlineData("data-1.lease", VolumeFileKind.Lease, "data-1")]
    [InlineData("PVC-1.vhdx", VolumeFileKind.Disk, null)]
    [InlineData("_x.lease", VolumeFileKind.Lease, null)]
    [InlineData("con.vhdx", VolumeFileKind.Disk, null)]
    [InlineData(".vhdx", VolumeFileKind.Disk, null)]
    [InlineData("data-1.vhd", VolumeFileKind.Other, null)]
    [InlineData("data-1.vhdx.bak", VolumeFileKind.Other, null)]
    [InlineData(".hypervolume", VolumeFileKind.Other, null)]
    public void FileName_Parsing(string fileName, VolumeFileKind kind, string? name)
    {
        var parsed = VolumeFiles.Parse(fileName);

        Assert.Equal(kind, parsed.Kind);
        Assert.Equal(name, parsed.Name);
        Assert.Equal(kind != VolumeFileKind.Other && name is null, parsed.InvalidReason is not null);
    }

    [Theory]
    [InlineData(Root + @"\_default\" + Name + ".vhdx", "_default", Name)]
    [InlineData(Root + @"\prod-k3s\data-1.vhdx", "prod-k3s", "data-1")]
    [InlineData(@"c:\clusterstorage\volume1\HYPERVOLUME\_DEFAULT\PVC-ABC.VHDX", "_default", "pvc-abc")]
    [InlineData(@"\\?\" + Root + @"\prod-k3s\data-1.vhdx", "prod-k3s", "data-1")]
    [InlineData(Root + @"\.\prod-k3s\data-1.vhdx", "prod-k3s", "data-1")]
    [InlineData(Root + @"\Prod-K3s\data-1.vhdx", "prod-k3s", "data-1")]
    public void ManagedVolume_IsPoolFolderPlusValidName(string path, string pool, string name)
    {
        Assert.True(VolumeFiles.TryGetManagedVolume(Root, path, out var key));
        Assert.Equal(new VolumeKey(pool, name), key);
        Assert.True(VolumeFiles.TryGetManagedVolume(Root + @"\", path, out _));
    }

    [Theory]
    [InlineData(Root + @"\" + Name + ".vhdx")] // directly in the root: not managed
    [InlineData(Root + @"\_default\sub\data-1.vhdx")]
    [InlineData(Root + @"\_future\data-1.vhdx")]
    [InlineData(Root + @"\a_b\data-1.vhdx")]
    [InlineData(Root + @"\con\data-1.vhdx")]
    [InlineData(@"C:\ClusterStorage\Volume1\_default\data-1.vhdx")]
    [InlineData(@"C:\ClusterStorage\Volume1\hypervolume2\_default\data-1.vhdx")]
    [InlineData(Root + @"\_default\a..b.vhdx")]
    [InlineData(Root + @"\_default\_x.vhdx")]
    [InlineData(Root + @"\_default\data-1.vhd")]
    [InlineData(Root + "\\_default\\caf\u00e9.vhdx")]
    [InlineData("relative.vhdx")]
    [InlineData("")]
    public void ManagedVolume_RejectsEverythingElse(string path)
    {
        Assert.False(VolumeFiles.TryGetManagedVolume(Root, path, out _));
    }

    [Fact]
    public void WorstCasePath_CountsRootPoolNameAndExtension()
    {
        Assert.Equal(10 + 1 + 63 + 1 + 128 + 6, VolumeFiles.WorstCaseLeasePathLength(@"C:\abcdefg\", 63));
    }

    [Theory]
    [InlineData(2, VmState.Running)]
    [InlineData(3, VmState.Off)]
    [InlineData(6, VmState.Saved)]
    [InlineData(32769, VmState.Saved)]
    [InlineData(9, VmState.Paused)]
    [InlineData(32768, VmState.Paused)]
    [InlineData(4, VmState.Transitioning)]
    [InlineData(10, VmState.Transitioning)]
    [InlineData(32770, VmState.Transitioning)]
    [InlineData(32773, VmState.Transitioning)]
    [InlineData(32774, VmState.Transitioning)]
    [InlineData(32779, VmState.Saved)]          // FastSaved: pinned like Saved
    [InlineData(32780, VmState.Transitioning)]  // FastSaving: held like Saving
    [InlineData(0, VmState.Unknown)]
    [InlineData(5, VmState.Unknown)]
    [InlineData(65535, VmState.Unknown)]
    public void EnabledState_Mapping_OnlyThreeIsOff(int enabledState, VmState expected)
    {
        Assert.Equal(expected, VmStateMapper.FromEnabledState((ushort)enabledState));
    }

    [Theory]
    [InlineData("*", "anything", true)]
    [InlineData("k8s-*", "K8S-Node-1", true)]
    [InlineData("k8s-*", "sql-k8s-1", false)]
    [InlineData("node-?", "node-1", true)]
    [InlineData("node-?", "node-12", false)]
    [InlineData("a.b", "aXb", false)]
    public void VmNamePatterns_Match(string pattern, string name, bool expected)
    {
        Assert.Equal(expected, new VmNamePatterns([pattern]).IsAllowed(name));
    }

    [Fact]
    public void VmNamePatterns_EmptyList_AllowsNothing()
    {
        Assert.False(new VmNamePatterns([]).IsAllowed("node-1"));
    }

    [Theory]
    [InlineData(@"\\HV01\root\virtualization\v2:Msvm_ResourceAllocationSettingData.InstanceID=""Microsoft:8F2B\\83F8638B\\0\\1\\D""", @"Microsoft:8F2B\83F8638B\0\1\D")]
    [InlineData(null, null)]
    [InlineData("no instance id here", null)]
    public void WmiObjectPath_InstanceIdIsExtracted(string? objectPath, string? expected)
    {
        Assert.Equal(expected, CimHyperVHost.InstanceIdFromObjectPath(objectPath));
    }

    [Fact]
    public void VirtualHardDiskSettingData_MaxInternalSizeIsParsed()
    {
        const string embedded = """
            <INSTANCE CLASSNAME="Msvm_VirtualHardDiskSettingData">
              <PROPERTY NAME="Path" TYPE="string"><VALUE>C:\x\pvc-1.vhdx</VALUE></PROPERTY>
              <PROPERTY NAME="MaxInternalSize" TYPE="uint64"><VALUE>10737418240</VALUE></PROPERTY>
            </INSTANCE>
            """;

        Assert.Equal(10737418240, CimHyperVHost.ParseMaxInternalSize(embedded));
        Assert.Null(CimHyperVHost.ParseMaxInternalSize("<INSTANCE/>"));
        Assert.Null(CimHyperVHost.ParseMaxInternalSize("not xml"));
    }

    [Fact]
    public void VirtualHardDiskSettingData_VirtualDiskIdIsParsed()
    {
        const string embedded = """
            <INSTANCE CLASSNAME="Msvm_VirtualHardDiskSettingData">
              <PROPERTY NAME="Type" TYPE="uint16"><VALUE>3</VALUE></PROPERTY>
              <PROPERTY NAME="MaxInternalSize" TYPE="uint64"><VALUE>1073741824</VALUE></PROPERTY>
              <PROPERTY NAME="VirtualDiskId" TYPE="string"><VALUE>{6B0C1F4E-2D7A-4C1B-9E3F-5A8D2C7B4E10}</VALUE></PROPERTY>
            </INSTANCE>
            """;

        var info = CimHyperVHost.ParseDiskInfo(@"C:\x\pvc-1.vhdx", embedded);

        Assert.NotNull(info);
        Assert.Equal("{6B0C1F4E-2D7A-4C1B-9E3F-5A8D2C7B4E10}", info.VirtualDiskId);
        Assert.Equal(VirtualDiskType.Dynamic, info.Type);
        Assert.Null(CimHyperVHost.ParseDiskInfo("p", """<INSTANCE><PROPERTY NAME="MaxInternalSize" TYPE="uint64"><VALUE>1</VALUE></PROPERTY></INSTANCE>""")!.VirtualDiskId);
    }

    [Fact]
    public void Wql_EscapesBackslashesAndQuotes()
    {
        Assert.Equal(@"Microsoft:A\\B\'C", CimHyperVHost.EscapeWql(@"Microsoft:A\B'C"));
    }
}
