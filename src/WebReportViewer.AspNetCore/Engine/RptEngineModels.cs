namespace WebReportViewer;

/// <summary>The state of the report engine.</summary>
public sealed class RptEngineStatus
{
    /// <summary>True when reports can be rendered.</summary>
    public bool Available { get; init; }

    /// <summary>"local" for a worker process on this machine, "remote" for a render node.</summary>
    public string Mode { get; init; } = "local";

    /// <summary>File version of the installed SAP Crystal Reports runtime, when known.</summary>
    public string? RuntimeVersion { get; init; }

    /// <summary>Bitness of the worker process hosting the runtime, when known.</summary>
    public bool? Is64BitWorker { get; init; }

    /// <summary>Explains why the engine is unavailable.</summary>
    public string? Message { get; init; }
}

/// <summary>Summary information and parameters of a report.</summary>
public sealed class RptReportInfo
{
    /// <summary>The report title from its summary information.</summary>
    public string? Title { get; init; }

    /// <summary>The report author from its summary information.</summary>
    public string? Author { get; init; }

    /// <summary>The report subject from its summary information.</summary>
    public string? Subject { get; init; }

    /// <summary>The report comments from its summary information.</summary>
    public string? Comments { get; init; }

    /// <summary>True when the file was saved with data, so it can render without a database.</summary>
    public bool HasSavedData { get; init; }

    /// <summary>Every parameter field of the report and its subreports.</summary>
    public IReadOnlyList<RptParameterInfo> Parameters { get; init; } = [];
}

/// <summary>A report parameter field.</summary>
public sealed class RptParameterInfo
{
    /// <summary>
    /// The key to use when supplying a value: the parameter name, or "name@subreport" for a
    /// subreport parameter.
    /// </summary>
    public string Key { get; init; } = "";

    /// <summary>The parameter name.</summary>
    public string Name { get; init; } = "";

    /// <summary>The subreport that owns the parameter, or null for the main report.</summary>
    public string? Subreport { get; init; }

    /// <summary>The prompt text shown to users.</summary>
    public string? Prompt { get; init; }

    /// <summary>One of: string, number, currency, boolean, date, datetime, time.</summary>
    public string Type { get; init; } = "string";

    /// <summary>One of: report, storedProcedure, query, connection, metadata.</summary>
    public string Source { get; init; } = "report";

    /// <summary>True when single (discrete) values are accepted.</summary>
    public bool AllowDiscrete { get; init; } = true;

    /// <summary>True when from/to ranges are accepted.</summary>
    public bool AllowRange { get; init; }

    /// <summary>True when several values may be supplied.</summary>
    public bool Multiple { get; init; }

    /// <summary>True when the report runs without a value for this parameter.</summary>
    public bool Optional { get; init; }

    /// <summary>True when null is an accepted value.</summary>
    public bool Nullable { get; init; }

    /// <summary>True when values outside <see cref="DefaultValues"/> may be entered.</summary>
    public bool AllowCustomValues { get; init; } = true;

    /// <summary>False when the report does not use the parameter, so no value is needed.</summary>
    public bool InUse { get; init; } = true;

    /// <summary>True for a subreport parameter fed by the main report; it is never prompted.</summary>
    public bool Linked { get; init; }

    /// <summary>True when the report file already stores a value.</summary>
    public bool HasCurrentValue { get; init; }

    /// <summary>The edit mask for string parameters.</summary>
    public string? EditMask { get; init; }

    /// <summary>The smallest accepted value, if limited.</summary>
    public object? Minimum { get; init; }

    /// <summary>The largest accepted value, if limited.</summary>
    public object? Maximum { get; init; }

    /// <summary>The pick list defined in the report.</summary>
    public IReadOnlyList<RptParameterValue> DefaultValues { get; init; } = [];

    /// <summary>The values stored in the report file.</summary>
    public IReadOnlyList<RptParameterValue> CurrentValues { get; init; } = [];
}

/// <summary>A discrete value or a range, as stored in a report.</summary>
public sealed class RptParameterValue
{
    /// <summary>The discrete value. Dates and times are ISO 8601 strings.</summary>
    public object? Value { get; init; }

    /// <summary>The description shown next to the value in pick lists.</summary>
    public string? Description { get; init; }

    /// <summary>True when this is a range; then <see cref="From"/> and <see cref="To"/> apply.</summary>
    public bool IsRange { get; init; }

    /// <summary>The lower bound, or null when unbounded.</summary>
    public object? From { get; init; }

    /// <summary>The upper bound, or null when unbounded.</summary>
    public object? To { get; init; }

    /// <summary>True when the lower bound is part of the range.</summary>
    public bool IncludeFrom { get; init; } = true;

    /// <summary>True when the upper bound is part of the range.</summary>
    public bool IncludeTo { get; init; } = true;
}

/// <summary>A from/to range parameter value. A null bound means unbounded.</summary>
/// <param name="From">The lower bound.</param>
/// <param name="To">The upper bound.</param>
/// <param name="IncludeFrom">Whether the lower bound is part of the range.</param>
/// <param name="IncludeTo">Whether the upper bound is part of the range.</param>
public sealed record RptRange(object? From, object? To, bool IncludeFrom = true, bool IncludeTo = true);

/// <summary>Database logon applied to every table of a report and its subreports.</summary>
public sealed class RptConnection
{
    /// <summary>Server or data source name. Null keeps the value stored in the report.</summary>
    public string? Server { get; set; }

    /// <summary>Database name. Null keeps the value stored in the report.</summary>
    public string? Database { get; set; }

    /// <summary>User name. Null keeps the value stored in the report.</summary>
    public string? UserId { get; set; }

    /// <summary>Password.</summary>
    public string? Password { get; set; }

    /// <summary>Use Windows authentication of the account running the worker process.</summary>
    public bool? IntegratedSecurity { get; set; }
}

/// <summary>An ADO.NET DataSet, saved as XML with schema, that feeds a report or subreport.</summary>
/// <param name="Subreport">The subreport to feed, or null for the main report.</param>
/// <param name="XmlPath">Path of the DataSet XML file.</param>
public sealed record RptDataSourceFile(string? Subreport, string XmlPath);

/// <summary>Everything needed to run a report.</summary>
public sealed class RptExportRequest
{
    /// <summary>Full path of the .rpt file.</summary>
    public required string ReportPath { get; init; }

    /// <summary>Output format key, for example "pdf". See <see cref="RptExportFormat"/>.</summary>
    public string Format { get; init; } = RptExportFormat.Pdf;

    /// <summary>Discard data saved in the report file and query the data source again.</summary>
    public bool Refresh { get; init; }

    /// <summary>Database logon, or null to use what the report file stores.</summary>
    public RptConnection? Connection { get; init; }

    /// <summary>
    /// Parameter values by key. A value is a scalar, a list of values, or an <see cref="RptRange"/>.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>DataSets that replace the report's own data sources.</summary>
    public IReadOnlyList<RptDataSourceFile> DataSources { get; init; } = [];
}
