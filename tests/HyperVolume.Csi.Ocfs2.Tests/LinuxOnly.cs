namespace HyperVolume.Csi.Ocfs2.Tests;

/// <summary>
/// The OCFS2 driver and these tests are Linux-only (Unix sockets, /proc, configfs, POSIX shell, Linux paths). build.ps1
/// on the Windows build machine runs the whole solution, so on other hosts the tests are skipped, not failed (as
/// HyperVolume.Csi.Tests' LinuxFact/LinuxTheory).
/// </summary>
public sealed class LinuxFactAttribute : FactAttribute
{
    public LinuxFactAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the OCFS2 driver runs in a Linux node VM.";
        }
    }
}

/// <inheritdoc cref="LinuxFactAttribute"/>
public sealed class LinuxTheoryAttribute : TheoryAttribute
{
    public LinuxTheoryAttribute()
    {
        if (!OperatingSystem.IsLinux())
        {
            Skip = "Linux-only: the OCFS2 driver runs in a Linux node VM.";
        }
    }
}
