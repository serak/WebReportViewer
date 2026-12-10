using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace WebReportViewer.Engine;

/// <summary>The HTTP surface of a render node. <see cref="RemoteRptEngine"/> is its client.</summary>
internal static class EngineHostEndpoints
{
    public static RouteGroupBuilder Map(IEndpointRouteBuilder endpoints, string pattern)
    {
        string? apiKey = endpoints.ServiceProvider.GetRequiredService<IOptions<RptEngineHostOptions>>().Value.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "RptEngineHostOptions.ApiKey must be set before calling MapRptEngineHost. " +
                "The render node accepts report files and database credentials and must not be open to anyone.");
        }

        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(apiKey));
        TempDirectory.SweepStale("engine-host", TimeSpan.FromHours(6));

        RouteGroupBuilder group = endpoints.MapGroup(pattern);
        group.AddEndpointFilter(async (context, next) =>
        {
            string supplied = context.HttpContext.Request.Headers[RemoteRptEngine.ApiKeyHeader].ToString();
            byte[] actual = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                return Results.Json(new RptErrorBody(RptErrorCodes.Forbidden, "Invalid or missing API key."), RptJson.Options, statusCode: StatusCodes.Status401Unauthorized);
            }

            return await next(context);
        });

        // Cast to Delegate: these are route handlers whose IResult must be written to the response.
        // Without the cast they bind as RequestDelegate, which discards the returned result.
        group.MapGet("/status", (Delegate)StatusAsync);
        group.MapPost("/info", (Delegate)InfoAsync);
        group.MapPost("/export", (Delegate)ExportAsync);
        return group;
    }

    private static async Task<IResult> StatusAsync(HttpContext http) =>
        RptResults.Json(await Engine(http).GetStatusAsync(http.RequestAborted));

    private static async Task<IResult> InfoAsync(HttpContext http)
    {
        using var work = new TempDirectory("engine-host");
        try
        {
            IFormCollection form = await ReadFormAsync(http);
            string reportPath = await SaveAsync(form, "report", work, "report.rpt", http.RequestAborted);
            return RptResults.Json(await Engine(http).GetReportInfoAsync(reportPath, http.RequestAborted));
        }
        catch (RptEngineException ex)
        {
            return Failed(http, ex);
        }
    }

    private static async Task<IResult> ExportAsync(HttpContext http)
    {
        // Deleted when the response has been sent, because the result is streamed from this folder.
        var work = new TempDirectory("engine-host");
        http.Response.RegisterForDispose(work);
        try
        {
            IFormCollection form = await ReadFormAsync(http);

            RemoteExportRequest? body;
            try
            {
                body = JsonSerializer.Deserialize<RemoteExportRequest>(form["request"].ToString(), RptJson.Options);
            }
            catch (JsonException ex)
            {
                throw new RptEngineException(RptErrorCodes.BadRequest, "The 'request' part is not valid JSON.", ex.Message, ex);
            }

            if (body is null || !RptExportFormat.TryGet(body.Format, out RptExportFormat format))
            {
                throw new RptEngineException(RptErrorCodes.UnsupportedFormat, $"Unsupported export format '{body?.Format}'.");
            }

            string reportPath = await SaveAsync(form, "report", work, "report.rpt", http.RequestAborted);

            var dataSources = new List<RptDataSourceFile>();
            for (int i = 0; i < body.DataSources.Count; i++)
            {
                string path = await SaveAsync(form, body.DataSources[i].Part, work, $"data{i}.xml", http.RequestAborted);
                dataSources.Add(new RptDataSourceFile(body.DataSources[i].Subreport, path));
            }

            var request = new RptExportRequest
            {
                ReportPath = reportPath,
                Format = format.Key,
                Refresh = body.Refresh,
                Connection = body.Connection,
                Parameters = (body.Parameters ?? new Dictionary<string, JsonElement>())
                    .ToDictionary(p => p.Key, p => p.Value.ValueKind == JsonValueKind.Null ? null : (object?)p.Value),
                DataSources = dataSources,
            };

            string outputPath = Path.Combine(work.Path, "output" + format.Extension);
            await Engine(http).ExportAsync(request, outputPath, http.RequestAborted);
            return Results.File(outputPath, format.ContentType);
        }
        catch (RptEngineException ex)
        {
            return Failed(http, ex);
        }
    }

    private static IRptEngine Engine(HttpContext http) => http.RequestServices.GetRequiredService<IRptEngine>();

    private static IResult Failed(HttpContext http, RptEngineException ex)
    {
        http.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("WebReportViewer.EngineHost")
            .LogWarning("Report request failed ({Code}): {Message} {Detail}", ex.Code, ex.Message, ex.Detail);

        // Callers are trusted sites holding the API key; they decide what to show to end users.
        return RptResults.Error(ex, includeDetail: true);
    }

    private static async Task<IFormCollection> ReadFormAsync(HttpContext http)
    {
        if (!http.Request.HasFormContentType)
        {
            throw new RptEngineException(RptErrorCodes.BadRequest, "Expected a multipart/form-data request.");
        }

        try
        {
            return await http.Request.ReadFormAsync(http.RequestAborted);
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            throw new RptEngineException(RptErrorCodes.BadRequest, "The request body could not be read.", ex.Message, ex);
        }
    }

    private static async Task<string> SaveAsync(IFormCollection form, string part, TempDirectory work, string fileName, CancellationToken cancellationToken)
    {
        IFormFile file = form.Files.GetFile(part)
            ?? throw new RptEngineException(RptErrorCodes.BadRequest, $"The '{part}' file part is missing.");

        // The file name is ours; nothing from the upload is used to build a path.
        string path = Path.Combine(work.Path, fileName);
        await using FileStream target = File.Create(path);
        await file.CopyToAsync(target, cancellationToken);
        return path;
    }
}
