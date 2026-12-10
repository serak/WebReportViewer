using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace WebReportViewer.Viewer;

/// <summary>Serves the viewer script and PDF.js, which are embedded in this assembly.</summary>
internal static class EmbeddedAssets
{
    private static readonly Assembly Assembly = typeof(EmbeddedAssets).Assembly;
    private static readonly string Version = Assembly.ManifestModule.ModuleVersionId.ToString("N");

    public static async Task<IResult> ServeAsync(HttpContext http, string path)
    {
        // Resources are looked up by exact name, so the path cannot reach anything else.
        await using Stream? resource = Assembly.GetManifestResourceStream("assets/" + path);
        if (resource is null)
        {
            return Results.NotFound();
        }

        // "no-cache" makes browsers revalidate; the ETag changes with every build of the library.
        string etag = $"\"{Version}\"";
        http.Response.Headers.ETag = etag;
        http.Response.Headers.CacheControl = "no-cache";
        if (http.Request.Headers.IfNoneMatch.ToString() == etag)
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        http.Response.ContentType = ContentTypeFor(path);
        http.Response.ContentLength = resource.Length;
        http.Response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        await resource.CopyToAsync(http.Response.Body, http.RequestAborted);
        return Results.Empty;
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".map" or ".json" => "application/json",
        _ => "text/plain; charset=utf-8",
    };
}
