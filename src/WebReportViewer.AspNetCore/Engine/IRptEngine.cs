namespace WebReportViewer;

/// <summary>
/// Renders Crystal Reports files. The built-in implementations drive a local worker process
/// (Windows) or call a remote render node; register your own to replace them.
/// </summary>
public interface IRptEngine
{
    /// <summary>Reports whether the engine can currently render reports.</summary>
    Task<RptEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads a report's summary information and parameter definitions.</summary>
    /// <exception cref="RptEngineException">The report could not be read.</exception>
    Task<RptReportInfo> GetReportInfoAsync(string reportPath, CancellationToken cancellationToken = default);

    /// <summary>Runs a report and writes the result to <paramref name="outputPath"/>.</summary>
    /// <exception cref="RptEngineException">The report could not be rendered.</exception>
    Task ExportAsync(RptExportRequest request, string outputPath, CancellationToken cancellationToken = default);
}
