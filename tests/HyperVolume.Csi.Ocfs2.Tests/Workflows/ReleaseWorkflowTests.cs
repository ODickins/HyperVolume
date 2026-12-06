using System.Text.RegularExpressions;

namespace HyperVolume.Csi.Ocfs2.Tests.Workflows;

/// <summary>The OCFS2 image takes part in a release: published before the GitHub release, its assets in SHA256SUMS.</summary>
public sealed partial class ReleaseWorkflowTests
{
    private static readonly string Workflows = Path.Combine(RepoRoot(), ".github", "workflows");

    [LinuxFact]
    public void TheGitHubRelease_WaitsForTheOcfs2ImagePush()
    {
        var release = Job(File.ReadAllText(Path.Combine(Workflows, "release.yml")), "release");
        Assert.Contains("publish-ocfs2-image", Needs(release));
        Assert.Contains("publish-image", Needs(release));
    }

    [LinuxFact]
    public void Assemble_CollectsTheOcfs2ImageAssets_IntoTheReleaseAndSha256Sums()
    {
        var assemble = Job(File.ReadAllText(Path.Combine(Workflows, "release-build.yml")), "assemble");
        Assert.Contains("ocfs2-image", Needs(assemble));
        Assert.Matches(@"name: release-ocfs2-image-assets\s+path: out/assets", assemble);

        // Every OCFS2 asset is required before SHA256SUMS is computed over out/assets.
        var sums = assemble[assemble.IndexOf("- name: SHA256SUMS", StringComparison.Ordinal)..];
        sums = sums[..sums.IndexOf("sha256sum -- * > SHA256SUMS", StringComparison.Ordinal)];
        foreach (var asset in new[] { "hypervolume-ocfs2-$VERSION-linux-amd64.dbg", "hypervolume-ocfs2-$VERSION.spdx.json", "hypervolume-ocfs2-$VERSION.provenance.json" })
        {
            Assert.Contains($"\"{asset}\"", sums, StringComparison.Ordinal);
        }
    }

    [LinuxFact]
    public void TheOcfs2ImageJob_UploadsTheAssetsAssembleDownloads()
    {
        var job = Job(File.ReadAllText(Path.Combine(Workflows, "release-build.yml")), "ocfs2-image");
        Assert.Matches(@"name: release-ocfs2-image-assets\s+path: dist", job);
        Assert.Contains("\"hypervolume-ocfs2-$VERSION\"", job, StringComparison.Ordinal);                // the attestation files' prefix
        Assert.Contains("dist/hypervolume-ocfs2-$VERSION-linux-amd64.dbg", job, StringComparison.Ordinal);
    }

    [LinuxFact]
    public void TheOcfs2TopologyJob_ChecksTheKindDownload()
    {
        var job = Job(File.ReadAllText(Path.Combine(Workflows, "ci.yml")), "ocfs2-topology");
        Assert.Matches(@"KIND_SHA256: [0-9a-f]{64}", job);
        Assert.Contains("echo \"$KIND_SHA256  $RUNNER_TEMP/kind\" | sha256sum -c -", job, StringComparison.Ordinal);
        var check = job.IndexOf("sha256sum -c -", StringComparison.Ordinal);
        Assert.True(check > 0 && check < job.IndexOf("chmod +x", StringComparison.Ordinal), "checked before it is made executable");
    }

    /// <summary>A top-level job's text: from <c>  name:</c> to the next two-space-indented key.</summary>
    private static string Job(string workflow, string name)
    {
        var start = JobHeader().Matches(workflow).First(m => m.Groups[1].Value == name);
        var next = JobHeader().Match(workflow, start.Index + start.Length);
        return workflow[start.Index..(next.Success ? next.Index : workflow.Length)];
    }

    private static IReadOnlyList<string> Needs(string job)
    {
        var line = NeedsLine().Match(job);
        Assert.True(line.Success, "the job has a needs: line");
        return line.Groups[1].Value.Trim().Trim('[', ']').Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    [GeneratedRegex(@"^  ([a-z0-9-]+):\s*$", RegexOptions.Multiline)]
    private static partial Regex JobHeader();

    [GeneratedRegex(@"^    needs: (.+)$", RegexOptions.Multiline)]
    private static partial Regex NeedsLine();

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
