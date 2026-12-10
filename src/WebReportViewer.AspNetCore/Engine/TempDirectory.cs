namespace WebReportViewer.Engine;

/// <summary>A scratch folder under the system temp path that is deleted on dispose.</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory(string area)
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WebReportViewer", area, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose() => TryDelete(Path);

    public static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file is still in use. SweepStale removes the folder on a later start.
        }
    }

    /// <summary>Removes folders left behind by earlier runs, such as after a crash.</summary>
    public static void SweepStale(string area, TimeSpan olderThan)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WebReportViewer", area);
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - olderThan;
            foreach (string directory in Directory.GetDirectories(root))
            {
                if (Directory.GetLastWriteTimeUtc(directory) < cutoff)
                {
                    TryDelete(directory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
