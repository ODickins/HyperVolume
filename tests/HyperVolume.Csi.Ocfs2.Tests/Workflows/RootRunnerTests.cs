namespace HyperVolume.Csi.Ocfs2.Tests.Workflows;

/// <summary>The root-test runner says which ocfs2-tools it covers; the root tests take the hostname as the driver does.</summary>
public sealed class RootRunnerTests
{
    private static readonly string Root = RepoRoot();

    [LinuxFact]
    public void Runner_RunsOnTheDriverImagesBase_SoItCoversTheImagesOcfs2Tools()
    {
        var script = File.ReadAllText(Path.Combine(Root, "tools", "run-root-tests-ocfs2.sh"));
        Assert.DoesNotContain("ocfs2-tools 1.8.9, the version", script, StringComparison.Ordinal); // the image's is trixie's 1.8.8
        Assert.Contains("image=\"${HYPERVOLUME_OCFS2_SDK_IMAGE:-$base_image}\"", script, StringComparison.Ordinal);
        Assert.Contains("base_image=\"$(arg_of BASE_IMAGE)\"", script, StringComparison.Ordinal);       // read from the Dockerfile
        Assert.Contains("sha256sum -c -", script, StringComparison.Ordinal);                               // dotnet-install checked
        Assert.Contains("dpkg-query -W -f \"ocfs2-tools", script, StringComparison.Ordinal);               // printed every run

        // The Dockerfile still has the ARGs the runner reads.
        var dockerfile = File.ReadAllText(Path.Combine(Root, "src", "HyperVolume.Csi.Ocfs2", "Dockerfile"));
        Assert.Matches(@"(?m)^ARG BASE_IMAGE=debian:trixie-slim@sha256:[0-9a-f]{64}$", dockerfile);
        Assert.Matches(@"(?m)^ARG DOTNET_INSTALL_COMMIT=[0-9a-f]{40}$", dockerfile);
        Assert.Matches(@"(?m)^ARG DOTNET_INSTALL_SHA256=[0-9a-f]{64}$", dockerfile);

        // ocfs2-tools pinned to one Debian package version, installed and checked by the image, installed by the runner.
        Assert.Matches(@"(?m)^ARG OCFS2_TOOLS_VERSION=\d+\.\d+\.\d+-\S+$", dockerfile);
        Assert.Contains("\"ocfs2-tools=${OCFS2_TOOLS_VERSION}\"", dockerfile, StringComparison.Ordinal);
        Assert.Contains("[ \"$version\" = \"${OCFS2_TOOLS_VERSION}\" ]", dockerfile, StringComparison.Ordinal);
        Assert.Contains("tools_version=\"$(arg_of OCFS2_TOOLS_VERSION)\"", script, StringComparison.Ordinal);
        Assert.Contains("tools=\"ocfs2-tools=$TOOLS_VERSION\"", script, StringComparison.Ordinal);
        Assert.Contains("NOT the driver image", script, StringComparison.Ordinal);

        // Both install from snapshot.debian.org at the same timestamp, the base image's own.
        Assert.Matches(@"(?m)^ARG DEBIAN_SNAPSHOT=\d{8}T\d{6}Z$", dockerfile);
        Assert.Contains("http://snapshot.debian.org/archive/debian/${DEBIAN_SNAPSHOT}", dockerfile, StringComparison.Ordinal);
        Assert.Contains("snapshot=\"$(arg_of DEBIAN_SNAPSHOT)\"", script, StringComparison.Ordinal);
        Assert.Contains("http://snapshot.debian.org/archive/debian/$SNAPSHOT", script, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void RootTests_TakeTheHostnameFromTheKernel_NotMachineName()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "tests", "HyperVolume.Csi.Ocfs2.Tests", "Root"), "*.cs"))
        {
            Assert.DoesNotContain("Environment.MachineName", File.ReadAllText(file), StringComparison.Ordinal);
        }

        Assert.Contains("HostnameReader.Read()", File.ReadAllText(Path.Combine(Root, "tests", "HyperVolume.Csi.Ocfs2.Tests", "Root", "Ocfs2RootTests.cs")), StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "HyperVolume.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("HyperVolume.slnx not found above the test directory");
    }
}
