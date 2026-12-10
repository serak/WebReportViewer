using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace WebReportViewer.Engine;

/// <summary>The error body shared by the viewer endpoints and the render node.</summary>
internal sealed record RptErrorBody(string Code, string Message, string? Detail = null);

internal static class RptResults
{
    public static IResult Json<T>(T value, int statusCode = StatusCodes.Status200OK) =>
        Results.Json(value, RptJson.Options, statusCode: statusCode);

    public static IResult Error(string code, string message, string? detail = null) =>
        Json(new RptErrorBody(code, message, detail), StatusFor(code));

    public static IResult Error(RptEngineException exception, bool includeDetail) =>
        Error(exception.Code, exception.Message, includeDetail ? exception.Detail : null);

    public static int StatusFor(string code) => code switch
    {
        RptErrorCodes.BadRequest or RptErrorCodes.MissingParameters or RptErrorCodes.InvalidParameter or RptErrorCodes.UnsupportedFormat
            => StatusCodes.Status400BadRequest,
        RptErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
        RptErrorCodes.ReportNotFound => StatusCodes.Status404NotFound,
        RptErrorCodes.Timeout => StatusCodes.Status504GatewayTimeout,
        RptErrorCodes.RuntimeNotAvailable or RptErrorCodes.EngineNotConfigured or RptErrorCodes.EngineUnreachable
            or RptErrorCodes.WorkerCrashed or RptErrorCodes.LicenseLimit
            => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    /// <summary>Reads an error body written by <see cref="Error(string, string, string?)"/>.</summary>
    public static async Task<RptEngineException> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            RptErrorBody? body = JsonSerializer.Deserialize<RptErrorBody>(text, RptJson.Options);
            if (body is { Code.Length: > 0 })
            {
                return new RptEngineException(body.Code, body.Message, body.Detail);
            }
        }
        catch (JsonException)
        {
        }

        return new RptEngineException(
            RptErrorCodes.EngineUnreachable,
            "The report render node rejected the request.",
            $"HTTP {(int)response.StatusCode} from {response.RequestMessage?.RequestUri}: {Truncate(text, 500)}");
    }

    private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length];
}
