using System.Collections.Generic;

namespace WebReportViewer.Worker
{
    // Wire contract with WebReportViewer.AspNetCore (Engine/WorkerProtocol.cs).
    // One JSON document per line on stdin (request) and stdout (response).

    internal sealed class WorkerRequest
    {
        public string Id { get; set; }
        public string Op { get; set; }
        public string ReportPath { get; set; }
        public string OutputPath { get; set; }
        public string Format { get; set; }
        public bool Refresh { get; set; }
        public ConnectionDto Connection { get; set; }
        public List<DataSourceDto> DataSources { get; set; }

        /// <summary>
        /// Parameter values keyed by parameter name ("name@subreport" targets a subreport parameter).
        /// A value is a scalar, an array of values, or a { from, to } range.
        /// </summary>
        public Dictionary<string, object> Parameters { get; set; }

        public int DelayMs { get; set; }
    }

    internal sealed class ConnectionDto
    {
        public string Server { get; set; }
        public string Database { get; set; }
        public string UserId { get; set; }
        public string Password { get; set; }
        public bool? IntegratedSecurity { get; set; }
    }

    internal sealed class DataSourceDto
    {
        public string Subreport { get; set; }
        public string Path { get; set; }
    }

    internal sealed class WorkerResponse
    {
        public string Id { get; set; }
        public bool Ok { get; set; }
        public WorkerError Error { get; set; }
        public RuntimeStatus Runtime { get; set; }
        public ReportInfoDto Info { get; set; }
    }

    internal sealed class WorkerError
    {
        public string Code { get; set; }
        public string Message { get; set; }
        public string Detail { get; set; }
    }

    internal sealed class RuntimeStatus
    {
        public bool Installed { get; set; }
        public string Version { get; set; }
        public bool Is64BitProcess { get; set; }
    }

    internal sealed class ReportInfoDto
    {
        public string Title { get; set; }
        public string Author { get; set; }
        public string Subject { get; set; }
        public string Comments { get; set; }
        public bool HasSavedData { get; set; }
        public List<ParameterInfoDto> Parameters { get; set; }
    }

    internal sealed class ParameterInfoDto
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public string Subreport { get; set; }
        public string Prompt { get; set; }
        public string Type { get; set; }
        public string Source { get; set; }
        public bool AllowDiscrete { get; set; }
        public bool AllowRange { get; set; }
        public bool Multiple { get; set; }
        public bool Optional { get; set; }
        public bool Nullable { get; set; }
        public bool AllowCustomValues { get; set; }
        public bool InUse { get; set; }
        public bool Linked { get; set; }
        public bool HasCurrentValue { get; set; }
        public string EditMask { get; set; }
        public object Minimum { get; set; }
        public object Maximum { get; set; }
        public List<ParameterValueDto> DefaultValues { get; set; }
        public List<ParameterValueDto> CurrentValues { get; set; }
    }

    internal sealed class ParameterValueDto
    {
        public object Value { get; set; }
        public string Description { get; set; }
        public bool IsRange { get; set; }
        public object From { get; set; }
        public object To { get; set; }
        public bool IncludeFrom { get; set; }
        public bool IncludeTo { get; set; }
    }

    internal static class ErrorCodes
    {
        public const string BadRequest = "bad_request";
        public const string RuntimeNotAvailable = "runtime_not_available";
        public const string ReportNotFound = "report_not_found";
        public const string LoadFailed = "load_failed";
        public const string MissingParameters = "missing_parameters";
        public const string InvalidParameter = "invalid_parameter";
        public const string LogonFailed = "logon_failed";
        public const string DataSourceError = "data_source_error";
        public const string LicenseLimit = "license_limit";
        public const string ExportFailed = "export_failed";
        public const string EngineError = "engine_error";
    }
}
