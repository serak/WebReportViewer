namespace WebReportViewer;

/// <summary>A report could not be read or rendered.</summary>
public sealed class RptEngineException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">A stable, machine-readable code. See <see cref="RptErrorCodes"/>.</param>
    /// <param name="message">A message that is safe to show to end users.</param>
    /// <param name="detail">Diagnostic detail that may reveal server internals.</param>
    /// <param name="innerException">The underlying exception, if any.</param>
    public RptEngineException(string code, string message, string? detail = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
        Detail = detail;
    }

    /// <summary>A stable, machine-readable code. See <see cref="RptErrorCodes"/>.</summary>
    public string Code { get; }

    /// <summary>Diagnostic detail, such as the engine's own error text. Not for end users.</summary>
    public string? Detail { get; }
}

/// <summary>Error codes carried by <see cref="RptEngineException"/> and returned to the browser.</summary>
public static class RptErrorCodes
{
    /// <summary>The request was malformed.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>The caller is not allowed to run the report.</summary>
    public const string Forbidden = "forbidden";

    /// <summary>The SAP Crystal Reports runtime is missing or failed to start.</summary>
    public const string RuntimeNotAvailable = "runtime_not_available";

    /// <summary>No engine can run here: not Windows and no remote engine configured.</summary>
    public const string EngineNotConfigured = "engine_not_configured";

    /// <summary>The remote render node could not be reached or rejected the request.</summary>
    public const string EngineUnreachable = "engine_unreachable";

    /// <summary>The report file or the rendered document does not exist.</summary>
    public const string ReportNotFound = "report_not_found";

    /// <summary>The report file could not be opened.</summary>
    public const string LoadFailed = "load_failed";

    /// <summary>The report needs parameter values that were not supplied.</summary>
    public const string MissingParameters = "missing_parameters";

    /// <summary>A parameter value has the wrong type or was rejected.</summary>
    public const string InvalidParameter = "invalid_parameter";

    /// <summary>The report could not log on to its database.</summary>
    public const string LogonFailed = "logon_failed";

    /// <summary>The report could not read its data source.</summary>
    public const string DataSourceError = "data_source_error";

    /// <summary>The Crystal Reports license limit was reached.</summary>
    public const string LicenseLimit = "license_limit";

    /// <summary>The export itself failed.</summary>
    public const string ExportFailed = "export_failed";

    /// <summary>The requested export format is unknown or not enabled.</summary>
    public const string UnsupportedFormat = "unsupported_format";

    /// <summary>Rendering took longer than the configured timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>The worker process exited unexpectedly.</summary>
    public const string WorkerCrashed = "worker_crashed";

    /// <summary>Any other engine failure.</summary>
    public const string EngineError = "engine_error";
}
