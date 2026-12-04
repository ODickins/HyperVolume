using System.Buffers.Binary;
using System.Text.Json.Nodes;
using HyperVolume.Agent.HyperV;
using HyperVolume.Agent.Logs;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Support.Collectors;
using HyperVolume.Agent.Volumes;
using HyperVolume.Transport;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>The collectors' JSON shapes over fake CIM, registry and event logs (testable on any OS).</summary>
public sealed class SupportCollectorTests : IDisposable
{
    private readonly SupportFixture _f = new();

    public void Dispose() => _f.Dispose();

    private async Task<(CollectorRecord Record, string Folder)> Run(ISupportCollector collector, SupportOptions? options = null)
    {
        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment([collector])).RunAsync(options ?? new SupportOptions())).Value);
        return (Assert.Single(written.Collectors), written.Folder);
    }

    private static JsonNode Json(string folder, string path) => JsonNode.Parse(File.ReadAllText(Path.Combine([folder, .. path.Split('/')])))!;

    [Fact]
    public async Task HostOs_OsRegistryUptimeAndRebootPending_PresenceOnly()
    {
        _f.Cim.Set("Win32_OperatingSystem", new Dictionary<string, object?>
        {
            ["Caption"] = "Microsoft Windows Server 2025 Datacenter", ["BuildNumber"] = "26100", ["LastBootUpTime"] = SupportFixture.Now.AddHours(-26).UtcDateTime,
        });
        _f.Registry.Set(HostOsCollector.CurrentVersionKey, "UBR", 2033);
        _f.Registry.Set(HostOsCollector.CurrentVersionKey, "DisplayVersion", "24H2");
        _f.Registry.Set(HostOsCollector.CurrentVersionKey, "InstallationType", "Server Core");
        _f.Registry.AddKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
        _f.Registry.Set(@"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations", new[] { @"\??\C:\secret\path.dll" });

        var (record, folder) = await Run(new HostOsCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var os = Json(folder, "host/os.json");
        Assert.Equal(2033, os["currentVersion"]!["UBR"]!.GetValue<long>());
        Assert.Equal("1.02:00:00", os["uptime"]!.GetValue<string>());
        Assert.True(os["rebootPending"]!["pending"]!.GetValue<bool>());
        Assert.Equal(2, os["rebootPending"]!["reasons"]!.AsArray().Count);
        Assert.DoesNotContain("secret", File.ReadAllText(Path.Combine(folder, "host", "os.json")), StringComparison.Ordinal);
        Assert.Contains("build 26100.2033 (24H2), Server Core", File.ReadAllText(Path.Combine(folder, "summary.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostHardware_NeverAsksForASerialNumber()
    {
        _f.Cim.Set("Win32_ComputerSystem", new Dictionary<string, object?> { ["Manufacturer"] = "Contoso", ["Model"] = "HV-9000", ["TotalPhysicalMemory"] = 64UL << 30 });
        var (record, _) = await Run(new HostHardwareCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        Assert.DoesNotContain(_f.Cim.Queries, q => q.Wql.Contains("Serial", StringComparison.OrdinalIgnoreCase) || q.Wql.Contains('*', StringComparison.Ordinal));
    }

    [Fact]
    public void FailureActions_AreParsed()
    {
        var blob = new byte[20 + (3 * 8)];
        BinaryPrimitives.WriteUInt32LittleEndian(blob, 86400);
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(12), 3);
        foreach (var (i, type, delay) in new[] { (0, 1u, 60000u), (1, 1u, 60000u), (2, 0u, 0u) })
        {
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(20 + (i * 8)), type);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24 + (i * 8)), delay);
        }

        var json = AgentServiceCollector.FailureActions(blob);
        Assert.Equal(86400, json["resetPeriodSeconds"]!.GetValue<long>());
        Assert.Equal(["restart", "restart", "none"], json["actions"]!.AsArray().Select(a => a!["type"]!.GetValue<string>()));
        Assert.Equal(60000, json["actions"]![0]!["delayMs"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\HyperVolume\\HyperVolume.Agent.exe\" run", @"C:\Program Files\HyperVolume\HyperVolume.Agent.exe")]
    [InlineData(@"C:\HV\HyperVolume.Agent.exe run", @"C:\HV\HyperVolume.Agent.exe")]
    [InlineData("", null)]
    public void ServiceExePath(string pathName, string? expected) => Assert.Equal(expected, AgentServiceCollector.ExePath(pathName));

    [Fact]
    public async Task AgentService_NotInstalled_IsSkipped_AndTheMutexIsOnlyOpened()
    {
        _f.Cim.Classes["Win32_Service"] = new CimRows([]);
        var (record, _) = await Run(new AgentServiceCollector());
        Assert.Equal(CollectorStatus.Skipped, record.Status);
        Assert.Contains("isn't installed", record.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentService_Running()
    {
        _f.Cim.Set("Win32_Service", new Dictionary<string, object?> { ["Name"] = "HyperVolumeAgent", ["State"] = "Running", ["ProcessId"] = 42u });
        var (record, folder) = await Run(new AgentServiceCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var json = Json(folder, "agent/service.json");
        Assert.Equal("Exists", json["instanceMutex"]!.GetValue<string>());
        Assert.Equal(123_456_789, json["process"]!["workingSetBytes"]!.GetValue<long>());
    }

    [Fact]
    public void MsiPackedGuids_RoundTrip_AsWindowsInstallerWritesThem()
    {
        // A well-known product code and its packed form in HKLM\SOFTWARE\Classes\Installer\Products.
        Assert.Equal("00002109110000000000000000F01FEC", AgentInstallCollector.Pack(Guid.Parse("90120000-0011-0000-0000-0000000FF1CE")));
        Assert.Equal(Guid.Parse("90120000-0011-0000-0000-0000000FF1CE"), AgentInstallCollector.Unpack("00002109110000000000000000F01FEC"));
        Assert.Null(AgentInstallCollector.Unpack("not-a-packed-guid"));
    }

    [Fact]
    public async Task AgentInstall_FindsTheMsiByUpgradeCode()
    {
        var upgrade = $@"SOFTWARE\Classes\Installer\UpgradeCodes\{AgentInstallCollector.Pack(Guid.Parse(AgentInstallCollector.UpgradeCode))}";
        var product = AgentInstallCollector.Pack(Guid.Parse("11111111-2222-3333-4444-555555555555"));
        _f.Registry.Set(upgrade, product, "");
        _f.Registry.Set($@"SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UserData\S-1-5-18\Products\{product}\InstallProperties", "DisplayVersion", "0.1.0");
        var (record, folder) = await Run(new AgentInstallCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var json = Json(folder, "agent/install.json");
        Assert.Equal("{11111111-2222-3333-4444-555555555555}", json["msiProducts"]![0]!["productCode"]!.GetValue<string>());
        Assert.Equal("0.1.0", json["msiProducts"]![0]!["version"]!.GetValue<string>());

        using var none = new SupportFixture();
        var skipped = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(none.Environment([new AgentInstallCollector()])).RunAsync(new SupportOptions())).Value);
        Assert.Equal(CollectorStatus.Skipped, skipped.Collectors[0].Status);
        Assert.True(File.Exists(Path.Combine(skipped.Folder, "agent", "install.json")));
    }

    [Fact]
    public async Task Cluster_NotClustered_IsSkipped_ClusteredFindsTheRootsCsv_WithPacketPrivacy()
    {
        Assert.Equal(CollectorStatus.Skipped, (await Run(new ClusterCollector())).Record.Status);

        _f.Cim.Set("MSCluster_Cluster", new Dictionary<string, object?> { ["Name"] = "HVCLUS", ["SomethingSecret"] = "x" });
        _f.Cim.Set("MSCluster_Node", new Dictionary<string, object?> { ["Name"] = "HV01", ["State"] = 0u }, new Dictionary<string, object?> { ["Name"] = "HV02", ["State"] = 0u });
        _f.Cim.Set("MSCluster_ClusterSharedVolume", new Dictionary<string, object?> { ["Name"] = "Cluster Disk 1", ["VolumeName"] = Path.GetDirectoryName(_f.Root), ["State"] = 2u, ["FaultState"] = 0u });
        var (record, folder) = await Run(new ClusterCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        Assert.StartsWith("Cluster Disk 1 (state 2", Json(folder, "cluster/cluster.json")["vhdRootCsv"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain("SomethingSecret", File.ReadAllText(Path.Combine(folder, "cluster", "cluster.json")), StringComparison.Ordinal);
        Assert.All(_f.Cim.Queries.Where(q => q.Namespace == ClusterCollector.Namespace), q => Assert.True(q.Privacy));
        Assert.Contains("HVCLUS: 2 node(s)", File.ReadAllText(Path.Combine(folder, "summary.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventLogs_MissingChannelSkipped_NoEventLogSkipped_SystemErrorsOnly()
    {
        var system = EventLogCollector.All.Single(c => c.Name == "eventlog.system");
        Assert.Equal(CollectorStatus.Skipped, (await Run(system)).Record.Status);
        Assert.Equal("--no-eventlog", (await Run(system, new SupportOptions(NoEventLog: true))).Record.Error);

        _f.EventLog.Channels["System"] = new SupportEvents([new SupportEvent(SupportFixture.Now, 7, "Error", "disk", "bad block")], Truncated: true);
        var (record, folder) = await Run(system, new SupportOptions(LogDays: 2));
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var query = _f.EventLog.Queries.Last();
        Assert.True(query.ErrorsAndWarningsOnly);
        Assert.Equal(SupportFixture.Now.AddDays(-2), query.SinceUtc);
        Assert.Equal(EventLogCollector.MaxEvents, query.MaxEvents);
        Assert.True(Json(folder, "eventlog/system.json")["truncated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task HyperVWorkerEvents_KeepOnlyVmsInScope_UnlessAllVms()
    {
        File.WriteAllText(Path.Combine(_f.Root, "_config", "cluster.json"), """{ "schemaVersion": 1, "Reconciler": { "AllowedVmNamePatterns": [ "k8s-*" ] }, "Pools": { "Default": { "Enabled": false } } }""");
        _f.HyperV.AddVm("k8s-node-1", VmState.Running);
        _f.HyperV.AddVm("finance-db", VmState.Running);
        _f.EventLog.Channels["Microsoft-Windows-Hyper-V-Worker-Admin"] = new SupportEvents(
        [
            new SupportEvent(SupportFixture.Now, 1, "Error", "w", "'k8s-node-1' failed to start"),
            new SupportEvent(SupportFixture.Now, 2, "Error", "w", "'finance-db' failed to start"),
        ], false);
        var worker = EventLogCollector.All.Single(c => c.Name == "eventlog.hyperv-worker");
        var (_, folder) = await Run(worker);
        var text = File.ReadAllText(Path.Combine(folder, "eventlog", "hyperv-worker.json"));
        Assert.Contains("k8s-node-1", text, StringComparison.Ordinal);
        Assert.DoesNotContain("finance-db", text, StringComparison.Ordinal);

        var (_, all) = await Run(worker, new SupportOptions(AllVms: true));
        Assert.Contains("finance-db", File.ReadAllText(Path.Combine(all, "eventlog", "hyperv-worker.json")), StringComparison.Ordinal);
    }

    [Fact]
    public void EventXPath_FiltersTimeLevelAndProvider() =>
        Assert.Equal(
            "*[System[TimeCreated[@SystemTime>='2026-12-04T10:41:02.000Z'] and (Level=1 or Level=2 or Level=3) and Provider[@Name='HyperVolume Agent']]]",
            SupportEventQueries.XPath(new EventQuery("Application", SupportFixture.Now, 10, "HyperVolume Agent", ErrorsAndWarningsOnly: true)));

    [Fact]
    public async Task GuestServices_ReportOurServiceIdOnly_ByName()
    {
        var ours = HyperVServiceId.FromPort(54810).ToString("D");
        _f.Registry.Set($@"{HyperVGuestServicesCollector.Key}\{ours}", "ElementName", "HyperVolume Agent");
        _f.Registry.Set($@"{HyperVGuestServicesCollector.Key}\{Guid.Empty:D}", "ElementName", "Someone else's service");
        var (record, folder) = await Run(new HyperVGuestServicesCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var json = Json(folder, "hyperv/guest-services.json");
        Assert.True(json["registered"]!.GetValue<bool>());
        Assert.Equal("HyperVolume Agent", json["elementName"]!.GetValue<string>());
        Assert.DoesNotContain("Someone else", File.ReadAllText(Path.Combine(folder, "hyperv", "guest-services.json")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentSettings_TheServicesOwnSettingsFile_IsCopiedWhenItDiffers()
    {
        var other = _f.Combine("service-agent.json");
        File.WriteAllText(other, """{ "Agent": { "VhdRoot": "D:\\other", "Password": "hunter2" } }""");
        _f.Registry.Set(AgentServiceCollector.ServiceKey, "Environment", new[] { "OTHER=1", $"HYPERVOLUME_AGENT_SETTINGS={other}", "SECRET_TOKEN=abc" });
        var (record, folder) = await Run(new AgentSettingsCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var copy = File.ReadAllText(Path.Combine(folder, "agent", "agent.service.json"));
        Assert.Contains("D:\\\\other", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", copy, StringComparison.Ordinal);
        var environment = File.ReadAllText(Path.Combine(folder, "agent", "environment.json"));
        Assert.Contains("\"serviceReadsAnotherFile\": true", environment, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TOKEN", environment, StringComparison.Ordinal);
        Assert.Contains("Valid local agent settings", File.ReadAllText(Path.Combine(folder, "agent", "settings-validation.txt")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logs_ByLogDays_AndANotJsonFileIsNotCopiedRaw()
    {
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), "new\n");
        var old = Path.Combine(_f.Logs, "agent-20261101.log");
        File.WriteAllText(old, "old\n");
        File.SetLastWriteTimeUtc(old, SupportFixture.Now.UtcDateTime.AddDays(-30));
        File.WriteAllText(Path.Combine(_f.Logs, "notes.txt"), "not a log");
        var (record, folder) = await Run(new LogsCollector(), new SupportOptions(LogDays: 7));
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var entries = SupportOutputScan.ZipText(Path.Combine(folder, LogsCollector.ZipName)).Select(e => e.Name).ToList();
        Assert.Equal(["logs.zip!agent-20261204.log"], entries);
    }

    [Fact]
    public async Task Logs_CutShort_ByItsTimeLimit_KeepsAClosedZip_AndSaysSo()
    {
        File.WriteAllText(Path.Combine(_f.Logs, "agent-20261204.log"), string.Concat(Enumerable.Repeat("line\n", 5000)));
        File.WriteAllText(Path.Combine(_f.Logs, "audit-20261204.log"), "audit\n");
        using var cancel = new CancellationTokenSource();
        var directory = new CancellingLogDirectory(new FileSystemLogDirectory(_f.Logs), cancel);
        var collector = new TestCollector("logs", (c, o, _) => new LogsCollector(_ => directory).CollectAsync(c, o, cancel.Token));
        var (record, folder) = await Run(collector);
        Assert.Equal(CollectorStatus.Failed, record.Status); // cancelled outside a timeout: reported, zip kept
        var text = SupportOutputScan.ZipText(Path.Combine(folder, LogsCollector.ZipName));
        Assert.Contains(text, e => e.Text.Contains(LogsCollector.CutShortMarker, StringComparison.Ordinal));
        Assert.DoesNotContain(text, e => e.Name.EndsWith("audit-20261204.log", StringComparison.Ordinal));
    }

    /// <summary>Time runs out as soon as the first file is opened.</summary>
    private sealed class CancellingLogDirectory(ILogDirectory inner, CancellationTokenSource cancel) : ILogDirectory
    {
        public string Path => inner.Path;

        public LogDirectoryListing List() => inner.List();

        public Stream OpenRead(string name)
        {
            cancel.Cancel();
            return inner.OpenRead(name);
        }
    }

    [Fact]
    public async Task HyperVolumeCollectors_AreSkipped_WhenTheRootIsUnavailable()
    {
        File.Delete(Path.Combine(_f.Root, ".hypervolume"));
        foreach (var collector in new ISupportCollector[] { new HyperVolumeConfigCollector(), new HyperVolumePoolsCollector(), new HyperVolumeViewCollector(), new HyperVolumeKeysCollector() })
        {
            var (record, _) = await Run(collector);
            Assert.Equal(CollectorStatus.Skipped, record.Status);
            Assert.Contains("the VHDX root isn't available", record.Error, StringComparison.Ordinal);
        }

        Assert.False(Directory.Exists(VolumeFiles.SupportFolderPath(_f.Root)));
    }

    [Fact]
    public async Task LinksPlantedWhereFilesShouldBe_AreNeverFollowed()
    {
        const string Key = "0f3c2a9e-1b4d-4c5e-8f6a-7b8c9d0e1f2a";
        _f.WriteKey("_default", Key);
        var keyFile = Path.Combine(VolumeFiles.KeysFolderPath(_f.Root), "_default.json");
        Directory.CreateDirectory(VolumeFiles.HostsFolderPath(_f.Root));
        File.CreateSymbolicLink(Path.Combine(VolumeFiles.HostsFolderPath(_f.Root), "evil.json"), keyFile);
        File.CreateSymbolicLink(Path.Combine(_f.Logs, "agent-20261204.log"), keyFile);

        var written = Assert.IsType<SnapshotWritten>((await new SupportSnapshot(_f.Environment([new HyperVolumeConfigCollector(), new LogsCollector()])).RunAsync(new SupportOptions())).Value);
        Assert.False(File.Exists(Path.Combine(written.Folder, "hypervolume", "hosts", "evil.json")));
        Assert.Equal(0, written.ScrubbedKeys); // nothing was even read
        var manifest = File.ReadAllText(Path.Combine(written.Folder, "manifest.json"));
        Assert.Contains("agent-20261204.log is a reparse point (link): not followed", manifest, StringComparison.Ordinal);
        SupportOutputScan.AssertNoKey(SupportOutputScan.AllText(written.Folder), [Key]);
    }

    [Fact]
    public async Task Pools_ReportUsageAndAssignments()
    {
        var disk = VolumeFiles.DiskPath(_f.Root, new VolumeKey("_default", "pvc-a"));
        File.WriteAllBytes(disk, new byte[100]);
        _f.HyperV.VirtualSizes[disk] = 5L << 30;
        _f.HyperV.AddVm("node-1", VmState.Running, FakeHyperVHost.Disk(disk));
        var (record, folder) = await Run(new HyperVolumePoolsCollector());
        Assert.Equal(CollectorStatus.Ok, record.Status);
        var pool = Json(folder, "hypervolume/pools.json")["pools"]![0]!;
        Assert.Equal("_default", pool["name"]!.GetValue<string>());
        Assert.Equal(1, pool["usage"]!["volumes"]!.GetValue<int>());
        Assert.Equal(5L << 30, pool["usage"]!["virtualBytes"]!.GetValue<long>());
        Assert.Equal("node-1", pool["vmsOnThisHost"]![0]!.GetValue<string>());
    }
}
