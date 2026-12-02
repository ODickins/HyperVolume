namespace HyperVolume.Agent.Storage;

public sealed record MarkerWritten(string MarkerPath, bool CreatedFolder);

public sealed record MarkerAlreadyPresent(string MarkerPath);

public sealed record MarkerNotWritten(string Reason);

public union MarkerResult(MarkerWritten, MarkerAlreadyPresent, MarkerNotWritten);

/// <summary>
/// The <c>.hypervolume</c> marker proves a VHDX root is the real, online folder: when a CSV is offline
/// its mount-point folder can still exist but be empty or inaccessible.
/// </summary>
public static class VhdRootMarker
{
    public const string FileName = ".hypervolume";

    private const string Content =
        "This folder is a HyperVolume VHDX root. Do not delete this file: without it the agent treats the folder as unavailable.\r\n";

    public static string PathFor(string root) => Path.Combine(root, FileName);

    /// <summary>
    /// Writes the marker into the root folder. With <paramref name="createFolder"/>, a missing root folder is
    /// created, but only its last segment: the parent (normally the CSV mount point) must already exist, so a
    /// missing or offline cluster volume never gets a stand-in folder tree created on the system drive.
    /// </summary>
    public static MarkerResult Ensure(string root, bool createFolder)
    {
        var markerPath = PathFor(root);
        var createdFolder = false;
        try
        {
            if (!Directory.Exists(root))
            {
                if (!createFolder)
                {
                    return new MarkerNotWritten($"The folder '{root}' does not exist or is not accessible. Create it on the cluster volume, then run configure again.");
                }

                var parent = Path.GetDirectoryName(root);
                if (parent is null || !Directory.Exists(parent))
                {
                    return new MarkerNotWritten($"The parent folder '{parent}' does not exist or is not accessible, so '{root}' was not created. Bring the cluster volume online (or create the folder), then run configure again.");
                }

                Directory.CreateDirectory(root);
                createdFolder = true;
            }

            if (File.Exists(markerPath))
            {
                return new MarkerAlreadyPresent(markerPath);
            }

            using (var stream = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(Content);
            }

            return new MarkerWritten(markerPath, createdFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return File.Exists(markerPath)
                ? new MarkerAlreadyPresent(markerPath)
                : new MarkerNotWritten($"Cannot write '{markerPath}': {ex.Message}");
        }
    }
}
