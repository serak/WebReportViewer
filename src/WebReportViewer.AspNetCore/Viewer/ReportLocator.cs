using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace WebReportViewer.Viewer;

/// <summary>Maps a report name from the browser to a file inside the reports folder, and nowhere else.</summary>
internal sealed class ReportLocator
{
    private const string Extension = ".rpt";
    private static readonly char[] ForbiddenChars = ['<', '>', ':', '"', '|', '?', '*'];

    private readonly string _root;

    public ReportLocator(IOptions<RptViewerOptions> options, IHostEnvironment environment)
    {
        string root = Path.GetFullPath(options.Value.ReportsPath, environment.ContentRootPath);
        _root = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
    }

    public string Root => _root;

    /// <param name="name">A path relative to the reports folder, with "/" or "\" separators. The ".rpt" extension is optional.</param>
    /// <param name="normalizedName">The name with "/" separators and the extension.</param>
    /// <param name="fullPath">The full path of the existing report file.</param>
    public bool TryResolve(string? name, out string normalizedName, out string fullPath)
    {
        normalizedName = fullPath = "";
        if (string.IsNullOrWhiteSpace(name) || name.Length > 400)
        {
            return false;
        }

        string[] segments = name.Replace('\\', '/').Split('/');

        // The extension goes on before the checks: a file may be named "Audit .rpt", and a
        // browser that leaves the extension out then asks for "Audit ".
        if (segments[^1].Length > 0 && !segments[^1].EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            segments[^1] += Extension;
        }

        // Windows ignores trailing dots and spaces, so "Sales.rpt." would reach Sales.rpt under
        // another name: no segment may end in one.
        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment is "." or ".." ||
                segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.IndexOfAny(ForbiddenChars) >= 0 || segment.Any(char.IsControl))
            {
                return false;
            }
        }

        string candidate = Path.GetFullPath(Path.Combine(_root, Path.Combine(segments)));
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.StartsWith(_root, comparison) || !File.Exists(candidate))
        {
            return false;
        }

        normalizedName = string.Join('/', segments);
        fullPath = candidate;
        return true;
    }
}
