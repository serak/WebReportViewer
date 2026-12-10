using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace WebReportViewer;

/// <summary>Configures the report viewer endpoints.</summary>
public sealed class RptViewerOptions
{
    /// <summary>
    /// The folder that holds the .rpt files, relative to the content root or absolute. Only reports
    /// inside this folder (and its subfolders) can be requested.
    /// </summary>
    public string ReportsPath { get; set; } = "Reports";

    /// <summary>
    /// Export formats offered by the viewer, in menu order. See <see cref="RptExportFormat.All"/>
    /// for the available keys.
    /// </summary>
    public IList<string> ExportFormats { get; set; } = ["pdf", "xlsx", "xls", "doc", "rtf", "csv"];

    /// <summary>Database logon applied to every report unless <see cref="OnReportRequested"/> sets another.</summary>
    public RptConnection? Connection { get; set; }

    /// <summary>How long a rendered report stays available after it was last used.</summary>
    public TimeSpan DocumentLifetime { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Send engine error details (which may name servers, tables and paths) to the browser.
    /// Defaults to on in the Development environment only. Details are always logged.
    /// </summary>
    public bool? DetailedErrors { get; set; }

    /// <summary>
    /// Runs before a report's parameters are read or the report is rendered. Use it to authorize the
    /// request, to force parameter values the user must not choose (for example a tenant id), to set
    /// the database logon, or to supply data.
    /// </summary>
    public Func<RptRequestContext, ValueTask>? OnReportRequested { get; set; }
}

/// <summary>Why <see cref="RptViewerOptions.OnReportRequested"/> is being called.</summary>
public enum RptRequestKind
{
    /// <summary>The viewer is asking which parameters to prompt for. No data is needed yet.</summary>
    Info,

    /// <summary>The report is about to be rendered.</summary>
    Render,
}

/// <summary>A request to show a report, passed to <see cref="RptViewerOptions.OnReportRequested"/>.</summary>
public sealed class RptRequestContext
{
    internal RptRequestContext(HttpContext httpContext, RptRequestKind kind, string reportName, string reportPath, IDictionary<string, object?> parameters)
    {
        HttpContext = httpContext;
        Kind = kind;
        ReportName = reportName;
        ReportPath = reportPath;
        Parameters = parameters;
    }

    /// <summary>The current HTTP request.</summary>
    public HttpContext HttpContext { get; }

    /// <summary>Whether parameters are being read or the report is being rendered.</summary>
    public RptRequestKind Kind { get; }

    /// <summary>The report as requested, relative to the reports folder, for example "Sales/Monthly.rpt".</summary>
    public string ReportName { get; }

    /// <summary>The full path of the report file.</summary>
    public string ReportPath { get; }

    /// <summary>
    /// Parameter values by key. Holds what the browser sent; add or overwrite entries to force a
    /// value. Parameters set here during <see cref="RptRequestKind.Info"/> are not prompted for.
    /// A value is a scalar, a list of values, or an <see cref="RptRange"/>.
    /// </summary>
    public IDictionary<string, object?> Parameters { get; }

    /// <summary>Database logon for this report. Null keeps what the report file stores.</summary>
    public RptConnection? Connection { get; set; }

    /// <summary>Discard data saved in the report file and query the data source again.</summary>
    public bool Refresh { get; set; }

    internal List<(string? Subreport, DataSet Data)> DataSources { get; } = [];

    internal bool Denied { get; private set; }

    internal string? DeniedMessage { get; private set; }

    /// <summary>
    /// Reads a parameter value as <typeparamref name="T"/>, whether it came from the browser (as JSON)
    /// or was set by server code. Returns the default value when the parameter is absent or null.
    /// </summary>
    /// <exception cref="FormatException">The value cannot be read as <typeparamref name="T"/>.</exception>
    public T? GetParameter<T>(string key)
    {
        if (!Parameters.TryGetValue(key, out object? value) || value is null)
        {
            return default;
        }

        try
        {
            return value switch
            {
                T typed => typed,
                JsonElement json => json.Deserialize<T>(JsonSerializerOptions.Web),
                _ => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web).Deserialize<T>(JsonSerializerOptions.Web),
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            throw new FormatException($"Parameter '{key}' cannot be read as {typeof(T).Name}.", ex);
        }
    }

    /// <summary>
    /// Feeds the report from a DataSet instead of its own database connection. Table names must match
    /// the tables the report was designed against.
    /// </summary>
    /// <param name="data">The data.</param>
    /// <param name="subreport">The subreport to feed, or null for the main report.</param>
    public void SetDataSource(DataSet data, string? subreport = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        DataSources.RemoveAll(d => string.Equals(d.Subreport, subreport, StringComparison.OrdinalIgnoreCase));
        DataSources.Add((subreport, data));
    }

    /// <summary>Refuses the request. The browser receives HTTP 403.</summary>
    public void Deny(string? message = null)
    {
        Denied = true;
        DeniedMessage = message;
    }
}
