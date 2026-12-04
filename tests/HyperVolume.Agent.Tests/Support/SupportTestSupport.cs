using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HyperVolume.Agent.Auth;
using HyperVolume.Agent.Configuration;
using HyperVolume.Agent.Pools;
using HyperVolume.Agent.Storage;
using HyperVolume.Agent.Support;
using HyperVolume.Agent.Volumes;

namespace HyperVolume.Agent.Tests.Support;

/// <summary>CIM by class name (the word after <c>FROM</c>); anything not set is "not present" (no such role here).</summary>
public sealed partial class FakeCim : ICimQuery
{
    public Dictionary<string, CimQueryResult> Classes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Namespace, string Wql, bool Privacy)> Queries { get; } = [];

    public CimQueryResult Query(string cimNamespace, string wql, bool packetPrivacy = false)
    {
        lock (Queries)
        {
            Queries.Add((cimNamespace, wql, packetPrivacy));
        }

        var cls = From().Match(wql).Groups["class"].Value;
        return Classes.TryGetValue(cls, out var result) ? result : new CimNotPresent($"{cimNamespace}:{cls} (test)");
    }

    public void Set(string cls, params Dictionary<string, object?>[] rows) =>
        Classes[cls] = new CimRows([.. rows.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(r, StringComparer.OrdinalIgnoreCase))]);

    [GeneratedRegex(@"FROM\s+(?<class>\w+)", RegexOptions.IgnoreCase)]
    private static partial Regex From();
}

/// <summary>HKLM as a dictionary of keys (case-insensitive) to values; a key exists when it, or a key below it, is set.</summary>
public sealed class FakeRegistry : IRegistryReader
{
    private readonly Dictionary<string, Dictionary<string, object>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public void Set(string key, string name, object value)
    {
        if (!_keys.TryGetValue(key, out var values))
        {
            _keys[key] = values = new(StringComparer.OrdinalIgnoreCase);
        }

        values[name] = value;
    }

    public void AddKey(string key)
    {
        if (!_keys.ContainsKey(key))
        {
            _keys[key] = new(StringComparer.OrdinalIgnoreCase);
        }
    }

    public object? GetValue(string keyPath, string valueName) =>
        _keys.TryGetValue(keyPath, out var values) && values.TryGetValue(valueName, out var value) ? value : null;

    public IReadOnlyList<string>? GetSubKeyNames(string keyPath)
    {
        var prefix = keyPath.TrimEnd('\\') + "\\";
        var children = _keys.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(k => k[prefix.Length..].Split('\\')[0])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return _keys.ContainsKey(keyPath) || children.Count > 0 ? children : null;
    }

    public IReadOnlyList<string>? GetValueNames(string keyPath) =>
        _keys.TryGetValue(keyPath, out var values) ? [.. values.Keys] : GetSubKeyNames(keyPath) is null ? null : [];
}

/// <summary>Events per channel; a channel not set isn't registered.</summary>
public sealed class FakeEventLog : IEventLogSource
{
    public Dictionary<string, EventReadResult> Channels { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<EventQuery> Queries { get; } = [];

    public Func<EventQuery, CancellationToken, EventReadResult>? OnRead { get; set; }

    public EventReadResult Read(EventQuery query, CancellationToken cancellationToken)
    {
        lock (Queries)
        {
            Queries.Add(query);
        }

        if (OnRead is { } read)
        {
            return read(query, cancellationToken);
        }

        return Channels.TryGetValue(query.Channel, out var result) ? result : new EventChannelMissing(query.Channel);
    }
}

public sealed class FakeAclReader : IAclReader
{
    public SupportAclResult Read(string path) =>
        Directory.Exists(path) || File.Exists(path)
            ? new SupportAcl(@"BUILTIN\Administrators", "S-1-5-32-544", "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", true,
                [new SupportAce(@"NT AUTHORITY\SYSTEM", "S-1-5-18", "Allow", "FullControl", false, "ContainerInherit, ObjectInherit/None")])
            : new SupportAclMissing();
}

public sealed class FakeHostInfo : IHostInfo
{
    public bool IsElevated { get; set; } = true;

    public string? ProcessPath { get; set; }

    public InstanceMutexState Mutex { get; set; } = InstanceMutexState.Exists;

    public InstanceMutexState InstanceMutex() => Mutex;

    public ProcessDetails? Process(int processId) => new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 123_456_789);

    public FileDetails? File(string path) => new(path, 42, "0.1.0.0", "0.1.0", new string('a', 64));
}

/// <summary>A new file without the restricted DACL (it would lock the test runner out of its own temp folder).</summary>
public sealed class PlainFileCreator : IRestrictedFileCreator
{
    public List<string> Created { get; } = [];

    public Stream CreateNew(string path, FileShare share = FileShare.None)
    {
        Created.Add(path);
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, share);
    }
}

/// <summary>Folder and file verdicts per path (normalised); anything not set is restricted.</summary>
public sealed class PathAclVerifier : IPoolKeyAclVerifier
{
    public Dictionary<string, PoolKeyAclResult> Results { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Untrust(string path) => Results[Path.GetFullPath(path)] = new PoolKeyAclUnsafe(["CONTOSO\\mallory (owner)"]);

    public PoolKeyAclResult Verify(string path) => Get(path);

    public PoolKeyAclResult Verify(FileStream file) => Get(file.Name);

    public PoolKeyAclResult VerifyKeysFolder(string path) => Get(path);

    private PoolKeyAclResult Get(string path) => Results.TryGetValue(Path.GetFullPath(path), out var result) ? result : new PoolKeyAclRestricted();
}

/// <summary>
/// A host for support tests: a VHDX root with its marker, cluster.json and the default pool; agent.json pointing at it
/// and at a logs folder; a data directory for the local fallback; fakes for everything Windows.
/// </summary>
public sealed class SupportFixture : IDisposable
{
    public const string Host = "hv01";

    public static readonly DateTimeOffset Now = new(2026, 12, 4, 10, 41, 2, TimeSpan.Zero);

    public static readonly Guid StorageId = new("5f0c1e7a-2b3d-4c5e-9f60-718293a4b5c6");

    private readonly TempDirectory _temp = new();

    public SupportFixture(bool rootAvailable = true, bool controlTimers = false)
    {
        Time = new ManualTimeProvider(Now) { ControlsTimers = controlTimers };
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(DataDirectory);
        if (rootAvailable)
        {
            File.WriteAllText(VhdRootMarker.PathFor(Root), StorageIds.Serialise(new StorageMarker(StorageId, Now.AddDays(-30), "HV01")));
            Directory.CreateDirectory(VolumeFiles.ConfigFolderPath(Root));
            File.WriteAllText(Path.Combine(VolumeFiles.ConfigFolderPath(Root), "cluster.json"), ClusterSettingsLoader.DefaultDocument());
            Directory.CreateDirectory(VolumeFiles.PoolPath(Root, PoolNames.DefaultFolder));
        }

        WriteSettings();
    }

    public ManualTimeProvider Time { get; }

    public string Root => _temp.Combine("root");

    public string Logs => _temp.Combine("data", "logs");

    public string DataDirectory => _temp.Combine("data");

    public string SettingsPath => Path.Combine(DataDirectory, "agent.json");

    public string TempPath => _temp.Path;

    public FakeHyperVHost HyperV { get; } = new();

    public FakeCim Cim { get; } = new();

    public FakeRegistry Registry { get; } = new();

    public FakeEventLog EventLog { get; } = new();

    public FakeHostInfo HostInfo { get; } = new();

    public PathAclVerifier Acl { get; } = new();

    public PlainPoolFolderCreator Folders { get; } = new();

    public PlainFileCreator Files { get; } = new();

    public FakeDiskSpace DiskSpace { get; } = new();

    public Func<string, VolumeFileStat> Stat { get; set; } = VolumeFiles.Stat;

    public string Combine(params string[] parts) => _temp.Combine(parts);

    public void WriteSettings(string? root = "<root>") =>
        File.WriteAllText(SettingsPath, $$"""
            { "Agent": { "VhdRoot": {{JsonSerializer.Serialize(root == "<root>" ? Root : root ?? "")}} },
              "Logging": { "Directory": {{JsonSerializer.Serialize(Logs)}} } }
            """);

    public SupportEnvironment Environment(IReadOnlyList<HyperVolume.Agent.Support.Collectors.ISupportCollector>? collectors = null) =>
        new(SettingsPath, Host, DataDirectory, Time, new SupportSystem(Cim, Registry, EventLog, new FakeAclReader(), HostInfo), HyperV, Acl, Folders, Files, DiskSpace)
        {
            Stat = Stat,
            CooperativeGrace = TimeSpan.Zero,
            MoveRetry = TimeSpan.Zero,
            Collectors = collectors,
        };

    /// <summary>A pool key file in <c>_keys</c>, as the agent writes it.</summary>
    public void WriteKey(string pool, string key, string? previous = null)
    {
        Directory.CreateDirectory(VolumeFiles.KeysFolderPath(Root));
        File.WriteAllText(PoolKeyFiles.PathFor(VolumeFiles.PoolPath(Root, pool)),
            PoolKeyFiles.Serialise(new PoolKey(key, Now.AddDays(-10), previous, previous is null ? null : Now.AddHours(1))));
    }

    public void Dispose() => _temp.Dispose();
}

public static class SupportOutputScan
{
    /// <summary>Every file under <paramref name="folder"/> as text, zip entries (and zips in zips) decompressed.</summary>
    public static IReadOnlyList<(string Name, string Text)> AllText(string folder)
    {
        var result = new List<(string, string)>();
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            Read(Path.GetRelativePath(folder, file), stream, result);
        }

        return result;
    }

    public static IReadOnlyList<(string Name, string Text)> ZipText(string zip)
    {
        var result = new List<(string, string)>();
        using var stream = File.OpenRead(zip);
        Read(Path.GetFileName(zip), stream, result);
        return result;
    }

    private static void Read(string name, Stream stream, List<(string, string)> result)
    {
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            copy.Position = 0;
            using var zip = new ZipArchive(copy, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                using var entryStream = entry.Open();
                Read($"{name}!{entry.FullName}", entryStream, result);
            }

            return;
        }

        using var reader = new StreamReader(stream, Encoding.UTF8);
        result.Add((name, reader.ReadToEnd()));
    }

    /// <summary>Asserts no 8-character substring of any key appears anywhere (ignoring case), as <c>NoKey_EverAppearsInTheLogs</c>.</summary>
    public static void AssertNoKey(IReadOnlyList<(string Name, string Text)> files, IEnumerable<string> keys)
    {
        Assert.NotEmpty(files);
        foreach (var key in keys)
        {
            foreach (var form in new[] { key, key.Replace("-", "", StringComparison.Ordinal) })
            {
                for (var i = 0; i + 8 <= form.Length; i++)
                {
                    var part = form.Substring(i, 8);
                    var hit = files.FirstOrDefault(f => f.Text.Contains(part, StringComparison.OrdinalIgnoreCase));
                    Assert.True(hit.Name is null, $"'{part}' (part of a key) found in {hit.Name}");
                }
            }
        }
    }
}
