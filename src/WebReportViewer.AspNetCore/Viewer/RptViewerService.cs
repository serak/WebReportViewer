using System.Collections.Concurrent;
using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using WebReportViewer.Engine;

namespace WebReportViewer.Viewer;

internal sealed record RenderBody(string? Report, Dictionary<string, JsonElement>? Parameters, bool Refresh);

internal sealed record RenderResponse(string DocumentId, string FileName);

internal sealed record ExportFormatDto(string Key, string Label);

internal sealed record ViewerInfoResponse(
    string Report,
    string? Title,
    bool HasSavedData,
    IReadOnlyList<RptParameterInfo> Parameters,
    IReadOnlyList<ExportFormatDto> ExportFormats);

/// <summary>Implements the endpoints the browser component talks to.</summary>
internal sealed class RptViewerService
{
    private const string PdfFileName = "report.pdf";

    private readonly RptViewerOptions _options;
    private readonly ReportLocator _locator;
    private readonly DocumentStore _store;
    private readonly IRptEngine _engine;
    private readonly ILogger<RptViewerService> _logger;
    private readonly bool _detailedErrors;
    private readonly ConcurrentDictionary<string, (DateTime Stamp, long Length, RptReportInfo Info)> _infoCache = new();

    public RptViewerService(
        IOptions<RptViewerOptions> options,
        ReportLocator locator,
        DocumentStore store,
        IRptEngine engine,
        IHostEnvironment environment,
        ILogger<RptViewerService> logger)
    {
        _options = options.Value;
        _locator = locator;
        _store = store;
        _engine = engine;
        _logger = logger;
        _detailedErrors = _options.DetailedErrors ?? environment.IsDevelopment();
    }

    public async Task<IResult> InfoAsync(HttpContext http, string? report)
    {
        if (!_locator.TryResolve(report, out string name, out string path))
        {
            return ReportNotFound();
        }

        var context = new RptRequestContext(http, RptRequestKind.Info, name, path, NewParameters())
        {
            Connection = _options.Connection,
        };
        if (await RunCallbackAsync(context) is { } denied)
        {
            return denied;
        }

        RptReportInfo info;
        try
        {
            info = await GetInfoAsync(path, http.RequestAborted);
        }
        catch (RptEngineException ex)
        {
            return Failed(ex, name);
        }

        // Prompt only for values a user has to supply: not for parameters the report ignores, that
        // a main report feeds to a subreport, or that the server already decided.
        List<RptParameterInfo> prompts = info.Parameters
            .Where(p => p.InUse && !p.Linked && !IsSupplied(context.Parameters, p))
            .ToList();

        return RptResults.Json(new ViewerInfoResponse(name, info.Title, info.HasSavedData, prompts, EnabledFormats()));
    }

    public async Task<IResult> RenderAsync(HttpContext http)
    {
        RenderBody? body;
        try
        {
            body = await http.Request.ReadFromJsonAsync<RenderBody>(RptJson.Options, http.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException or InvalidOperationException)
        {
            return RptResults.Error(RptErrorCodes.BadRequest, "The request body is not valid JSON.");
        }

        if (body is null || !_locator.TryResolve(body.Report, out string name, out string path))
        {
            return ReportNotFound();
        }

        IDictionary<string, object?> parameters = NewParameters();
        foreach ((string key, JsonElement value) in body.Parameters ?? [])
        {
            parameters[key] = value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null : value;
        }

        var context = new RptRequestContext(http, RptRequestKind.Render, name, path, parameters)
        {
            Connection = _options.Connection,
            Refresh = body.Refresh,
        };
        if (await RunCallbackAsync(context) is { } denied)
        {
            return denied;
        }

        (string id, string directory) = _store.Allocate();
        try
        {
            var dataSources = new List<RptDataSourceFile>();
            foreach ((string? subreport, DataSet data) in context.DataSources)
            {
                string xmlPath = Path.Combine(directory, $"data{dataSources.Count}.xml");
                data.WriteXml(xmlPath, XmlWriteMode.WriteSchema);
                dataSources.Add(new RptDataSourceFile(subreport, xmlPath));
            }

            var request = new RptExportRequest
            {
                ReportPath = path,
                Format = RptExportFormat.Pdf,
                Refresh = context.Refresh,
                Connection = context.Connection,
                Parameters = new Dictionary<string, object?>(context.Parameters, StringComparer.OrdinalIgnoreCase),
                DataSources = dataSources,
            };

            string pdfPath = Path.Combine(directory, PdfFileName);
            await _engine.ExportAsync(request, pdfPath, http.RequestAborted);

            var document = new RptDocument
            {
                Id = id,
                Directory = directory,
                FileBaseName = Path.GetFileNameWithoutExtension(path),
                Request = request,
                Owner = UserOf(http),
            };
            document.Exports[RptExportFormat.Pdf] = new Lazy<Task<string>>(Task.FromResult(pdfPath));
            _store.Add(document);

            return RptResults.Json(new RenderResponse(id, document.FileBaseName + ".pdf"));
        }
        catch (RptEngineException ex)
        {
            _store.Discard(directory);
            return Failed(ex, name);
        }
        catch
        {
            _store.Discard(directory);
            throw;
        }
    }

    public IResult Pdf(HttpContext http, string id)
    {
        RptDocument? document = _store.Find(id, UserOf(http));
        if (document is null)
        {
            return DocumentNotFound();
        }

        return FileResult(http, Path.Combine(document.Directory, PdfFileName), "application/pdf", document.FileBaseName + ".pdf", inline: true);
    }

    public async Task<IResult> ExportAsync(HttpContext http, string id, string formatKey)
    {
        RptDocument? document = _store.Find(id, UserOf(http));
        if (document is null)
        {
            return DocumentNotFound();
        }

        if (!RptExportFormat.TryGet(formatKey, out RptExportFormat format) ||
            !_options.ExportFormats.Contains(format.Key, StringComparer.OrdinalIgnoreCase))
        {
            return RptResults.Error(RptErrorCodes.UnsupportedFormat, $"Export format '{formatKey}' is not available.");
        }

        // One export per format per document, however many requests ask for it.
        Lazy<Task<string>> export = document.Exports.GetOrAdd(
            format.Key,
            _ => new Lazy<Task<string>>(() => RunExportAsync(document, format)));

        string path;
        try
        {
            path = await export.Value;
        }
        catch (RptEngineException ex)
        {
            document.Exports.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(format.Key, export));
            return Failed(ex, document.FileBaseName);
        }

        return FileResult(http, path, format.ContentType, document.FileBaseName + format.Extension, inline: false);
    }

    private async Task<string> RunExportAsync(RptDocument document, RptExportFormat format)
    {
        RptExportRequest source = document.Request;
        var request = new RptExportRequest
        {
            ReportPath = source.ReportPath,
            Format = format.Key,
            Refresh = source.Refresh,
            Connection = source.Connection,
            Parameters = source.Parameters,
            DataSources = source.DataSources,
        };

        // Not tied to one request's lifetime: the result is shared by everyone who asks for it.
        string path = Path.Combine(document.Directory, $"export-{format.Key}{format.Extension}");
        await _engine.ExportAsync(request, path, CancellationToken.None);
        return path;
    }

    private async Task<RptReportInfo> GetInfoAsync(string path, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        if (_infoCache.TryGetValue(path, out var cached) && cached.Stamp == file.LastWriteTimeUtc && cached.Length == file.Length)
        {
            return cached.Info;
        }

        RptReportInfo info = await _engine.GetReportInfoAsync(path, cancellationToken);
        _infoCache[path] = (file.LastWriteTimeUtc, file.Length, info);
        return info;
    }

    private async Task<IResult?> RunCallbackAsync(RptRequestContext context)
    {
        if (_options.OnReportRequested is { } callback)
        {
            await callback(context);
        }

        return context.Denied
            ? RptResults.Error(RptErrorCodes.Forbidden, context.DeniedMessage ?? "You are not allowed to view this report.")
            : null;
    }

    private IResult Failed(RptEngineException ex, string report)
    {
        LogLevel level = RptResults.StatusFor(ex.Code) < 500 ? LogLevel.Information : LogLevel.Error;
        _logger.Log(level, "Report '{Report}' failed ({Code}): {Message} {Detail}", report, ex.Code, ex.Message, ex.Detail);
        return RptResults.Error(ex, _detailedErrors);
    }

    private IReadOnlyList<ExportFormatDto> EnabledFormats()
    {
        var formats = new List<ExportFormatDto>();
        foreach (string key in _options.ExportFormats)
        {
            if (RptExportFormat.TryGet(key, out RptExportFormat format))
            {
                formats.Add(new ExportFormatDto(format.Key, format.Label));
            }
        }

        return formats;
    }

    private static bool IsSupplied(IDictionary<string, object?> parameters, RptParameterInfo parameter) =>
        parameters.ContainsKey(parameter.Key) || (parameter.Subreport is not null && parameters.ContainsKey(parameter.Name));

    private static IDictionary<string, object?> NewParameters() => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    private static string? UserOf(HttpContext http) =>
        http.User.Identity is { IsAuthenticated: true } identity
            ? http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? identity.Name ?? ""
            : null;

    private static IResult ReportNotFound() => RptResults.Error(RptErrorCodes.ReportNotFound, "Report not found.");

    private static IResult DocumentNotFound() =>
        RptResults.Error(RptErrorCodes.ReportNotFound, "This report view has expired. Refresh the report.");

    private static IResult FileResult(HttpContext http, string path, string contentType, string fileName, bool inline)
    {
        if (!File.Exists(path))
        {
            return DocumentNotFound();
        }

        // Reports often hold business data: keep them out of shared caches and browser history.
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";

        var disposition = new ContentDispositionHeaderValue(inline ? "inline" : "attachment");
        disposition.SetHttpFileName(fileName);
        http.Response.Headers.ContentDisposition = disposition.ToString();

        return Results.File(path, contentType, enableRangeProcessing: true);
    }
}
