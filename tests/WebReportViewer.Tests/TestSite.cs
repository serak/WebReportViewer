using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WebReportViewer.Testing;

namespace WebReportViewer.Tests;

/// <summary>An in-memory site with the viewer mapped and a fake engine behind it.</summary>
internal sealed class TestSite : IAsyncDisposable
{
    public const string UserHeader = "X-Test-User";

    private readonly WebApplication _app;
    private readonly string _root;

    private TestSite(WebApplication app, string root, FakeRptEngine engine)
    {
        _app = app;
        _root = root;
        Engine = engine;
        Client = app.GetTestClient();
    }

    public FakeRptEngine Engine { get; }

    public HttpClient Client { get; }

    public string ReportsPath => Path.Combine(_root, "Reports");

    public static async Task<TestSite> StartAsync(Action<RptViewerOptions>? configure = null, string environment = "Production")
    {
        // Layout:  <root>/secret.rpt  (outside the reports folder)
        //          <root>/Reports/Sales.rpt
        //          <root>/Reports/Audit .rpt  (a space before the extension)
        //          <root>/Reports/Sub/Detail.rpt
        string root = Path.Combine(Path.GetTempPath(), "WebReportViewer.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Reports", "Sub"));
        File.WriteAllText(Path.Combine(root, "secret.rpt"), "secret");
        File.WriteAllText(Path.Combine(root, "Reports", "Sales.rpt"), "fake report");
        File.WriteAllText(Path.Combine(root, "Reports", "Audit .rpt"), "fake report");
        File.WriteAllText(Path.Combine(root, "Reports", "Sub", "Detail.rpt"), "fake report");
        File.WriteAllText(Path.Combine(root, "Reports", "notes.txt"), "not a report");

        var engine = new FakeRptEngine();
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment,
            ContentRootPath = root,
        });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IRptEngine>(engine);
        builder.Services.AddRptViewer(configure);

        WebApplication app = builder.Build();
        app.Use((context, next) =>
        {
            // Stands in for real authentication: the header names the signed-in user.
            if (context.Request.Headers.TryGetValue(UserHeader, out var user))
            {
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "Test"));
            }

            return next(context);
        });
        app.MapRptViewer();
        await app.StartAsync();
        return new TestSite(app, root, engine);
    }

    public async Task<JsonElement> RenderAsync(object body, string? user = null)
    {
        using HttpResponseMessage response = await PostRenderAsync(body, user);
        string text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"render failed: {(int)response.StatusCode} {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    public Task<HttpResponseMessage> PostRenderAsync(object body, string? user = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/rpt-viewer/render")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
        };
        return SendAsync(request, user);
    }

    public Task<HttpResponseMessage> GetAsync(string url, string? user = null) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Get, url), user);

    public async Task<JsonElement> GetJsonAsync(string url)
    {
        using HttpResponseMessage response = await GetAsync(url);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string? user)
    {
        if (user is not null)
        {
            request.Headers.Add(UserHeader, user);
        }

        return Client.SendAsync(request);
    }
}
