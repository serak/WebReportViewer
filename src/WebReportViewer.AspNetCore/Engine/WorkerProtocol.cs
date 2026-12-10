using System.Text.Json;
using System.Text.Json.Serialization;

namespace WebReportViewer.Engine;

// Wire contract with RptWorker.exe (WebReportViewer.Worker/Protocol.cs).

internal sealed class WorkerRequest
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public required string Op { get; init; }
    public string? ReportPath { get; init; }
    public string? OutputPath { get; init; }
    public string? Format { get; init; }
    public bool Refresh { get; init; }
    public RptConnection? Connection { get; init; }
    public IReadOnlyList<WorkerDataSource>? DataSources { get; init; }
    public IReadOnlyDictionary<string, object?>? Parameters { get; init; }
    public int DelayMs { get; init; }
}

internal sealed record WorkerDataSource(string? Subreport, string Path);

internal sealed class WorkerResponse
{
    public string? Id { get; set; }
    public bool Ok { get; set; }
    public WorkerError? Error { get; set; }
    public WorkerRuntime? Runtime { get; set; }
    public RptReportInfo? Info { get; set; }
}

internal sealed class WorkerError
{
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? Detail { get; set; }
}

internal sealed class WorkerRuntime
{
    public bool Installed { get; set; }
    public string? Version { get; set; }
    public bool Is64BitProcess { get; set; }
}

internal static class RptJson
{
    /// <summary>camelCase out, case-insensitive in; used for the worker, the render node and the browser.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
