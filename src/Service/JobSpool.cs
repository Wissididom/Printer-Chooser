namespace PrinterChooser.Service;

/// <summary>
/// Keeps jobs on disk so that they survive a restart. CUPS and Windows consider them printed,
/// so nobody else has a copy.
/// </summary>
internal sealed class JobSpool
{
    private const string DetailsFile = "details";
    private readonly DirectoryInfo _root;

    public JobSpool(string path)
    {
        _root = OperatingSystem.IsWindows()
            ? Directory.CreateDirectory(path)
            : Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public DirectoryInfo NewDirectory() => _root.CreateSubdirectory(Guid.NewGuid().ToString("N"));

    /// <summary>The details are written last: a directory without them is an incomplete job.</summary>
    public static void Save(PrintJob job)
    {
        var path = Path.Combine(Path.GetDirectoryName(job.FilePath)!, DetailsFile);
        File.WriteAllBytes(path + ".new", job.WriteDetails());
        File.Move(path + ".new", path);
    }

    /// <summary>Jobs left over from an earlier run, oldest first. Incomplete ones are deleted.</summary>
    public List<PrintJob> Load()
    {
        var jobs = new List<PrintJob>();
        foreach (var directory in _root.GetDirectories())
        {
            try
            {
                jobs.Add(PrintJob.ReadDetails(File.ReadAllBytes(Path.Combine(directory.FullName, DetailsFile)), directory));
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
                Log.Write($"discarding an incomplete job: {e.Message}");
                try { directory.Delete(recursive: true); }
                catch (Exception f) when (f is IOException or UnauthorizedAccessException) { }
            }
        }
        return [.. jobs.OrderBy(j => j.Received)];
    }
}
