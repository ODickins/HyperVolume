using System.Diagnostics;

namespace HyperVolume.Csi.Tests.Devices;

/// <summary>
/// A sysfs tree in a temp dir. The synthetic one is built from <c>Fixtures/sysfs-synthetic/manifest.txt</c> (sysfs
/// names contain ':', which Windows checkouts can't hold, and the layout needs symlinks); the captured one is
/// extracted from the tarball <c>tools/capture-sysfs.sh</c> writes into <c>Fixtures/sysfs-captured/</c>.
/// </summary>
public sealed class SysfsFixture : IDisposable
{
    private readonly TempFolder _folder = new();

    private SysfsFixture(string root)
    {
        Root = Path.Combine(_folder.Path, root);
        Directory.CreateDirectory(Root);
    }

    /// <summary>The sysfs root (what <c>/sys</c> is in production).</summary>
    public string Root { get; }

    /// <summary>For the captured fixture: the directory with <c>lsblk.json</c> and <c>meta.txt</c>.</summary>
    public string Extracted => _folder.Path;

    public static string FixturesDir => Path.Combine(Repo.Root().FullName, "tests", "HyperVolume.Csi.Tests", "Fixtures");

    public static SysfsFixture Synthetic()
    {
        var fixture = new SysfsFixture("sys");
        foreach (var raw in File.ReadAllLines(Path.Combine(FixturesDir, "sysfs-synthetic", "manifest.txt")))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0])
            {
                case "dir":
                    fixture.CreateDirectory(parts[1]);
                    break;
                case "file":
                    fixture.WriteFile(parts[1], parts.Length > 2 ? parts[2] + "\n" : "");
                    break;
                case "link":
                    fixture.Link(parts[1], parts[2]);
                    break;
                case "hex":
                    Directory.CreateDirectory(Path.GetDirectoryName(fixture.PathOf(parts[1]))!);
                    File.WriteAllBytes(fixture.PathOf(parts[1]), Convert.FromHexString(parts[2]));
                    break;
                default:
                    throw new InvalidDataException($"manifest: unknown entry '{parts[0]}'");
            }
        }

        return fixture;
    }

    /// <summary>The tarball in <c>Fixtures/sysfs-captured/</c>, or null when there isn't one yet.</summary>
    public static string? CapturedTarball()
    {
        var dir = Path.Combine(FixturesDir, "sysfs-captured");
        return Directory.Exists(dir) ? Directory.GetFiles(dir, "*.tar.gz").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault() : null;
    }

    public static SysfsFixture Captured(string tarball)
    {
        var fixture = new SysfsFixture("sys");
        using var tar = Process.Start(new ProcessStartInfo("tar", ["-xzf", tarball, "-C", fixture.Extracted]) { UseShellExecute = false })!;
        tar.WaitForExit();
        Assert.Equal(0, tar.ExitCode);
        return fixture;
    }

    public string PathOf(string relative) => Path.Combine(Root, relative);

    public void CreateDirectory(string relative) => Directory.CreateDirectory(PathOf(relative));

    public void WriteFile(string relative, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(relative))!);
        File.WriteAllText(PathOf(relative), content);
    }

    public string ReadFile(string relative) => File.ReadAllText(PathOf(relative));

    public void Link(string relative, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(relative))!);
        File.CreateSymbolicLink(PathOf(relative), target);
    }

    public void Delete(string relative)
    {
        var path = PathOf(relative);
        if (Directory.Exists(path) && !new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            Directory.Delete(path, recursive: true);
        }
        else
        {
            File.Delete(path);
        }
    }

    public void Dispose() => _folder.Dispose();
}

/// <summary>Tests that need root (loop devices, mkfs, mount). Run them with <c>tools/run-root-tests.sh</c>.</summary>
public sealed class RequiresRootFactAttribute : FactAttribute
{
    public const string Category = "RequiresRoot";

    public RequiresRootFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
        else if (!Environment.IsPrivilegedProcess)
        {
            Skip = "Needs root (loop devices, mkfs, mount): run tools/run-root-tests.sh, which runs this category in a privileged container.";
        }
    }
}

/// <summary><see cref="RequiresRootFactAttribute"/> for theories.</summary>
public sealed class RequiresRootTheoryAttribute : TheoryAttribute
{
    public RequiresRootTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
        else if (!Environment.IsPrivilegedProcess)
        {
            Skip = "Needs root (loop devices, mkfs, mount): run tools/run-root-tests.sh, which runs this category in a privileged container.";
        }
    }
}

/// <summary>Runs once <c>tools/capture-sysfs.sh</c>'s tarball from a real Hyper-V guest is in <c>Fixtures/sysfs-captured/</c>.</summary>
public sealed class CapturedSysfsFactAttribute : FactAttribute
{
    public CapturedSysfsFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
        else if (FindTarball() is null)
        {
            Skip = "Real sysfs capture pending: run tools/capture-sysfs.sh in a Linux guest on Hyper-V and put the tarball in tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/.";
        }
    }

    // Attribute constructors can't fail a test, so this looks for the repo root without asserting.
    internal static string? FindTarball()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "HyperVolume.slnx")))
        {
            dir = dir.Parent;
        }

        var captured = dir is null ? null : Path.Combine(dir.FullName, "tests", "HyperVolume.Csi.Tests", "Fixtures", "sysfs-captured");
        return captured is not null && Directory.Exists(captured) ? Directory.GetFiles(captured, "*.tar.gz").FirstOrDefault() : null;
    }
}

/// <summary><see cref="CapturedSysfsFactAttribute"/> for theories.</summary>
public sealed class CapturedSysfsTheoryAttribute : TheoryAttribute
{
    public CapturedSysfsTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the CSI driver runs in a Linux node VM.";
        }
        else if (CapturedSysfsFactAttribute.FindTarball() is null)
        {
            Skip = "Real sysfs capture pending: run tools/capture-sysfs.sh in a Linux guest on Hyper-V and put the tarball in tests/HyperVolume.Csi.Tests/Fixtures/sysfs-captured/.";
        }
    }
}
