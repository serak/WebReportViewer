using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace WebReportViewer.Tests;

public sealed class AuthorizationTests
{
    private static async Task<(WebApplication App, HttpClient Client)> StartAsync(Action<RptViewerOptions> configure)
    {
        string root = Path.Combine(Path.GetTempPath(), "WebReportViewer.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Report.rpt"), "fake report");

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = root });
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Test").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestScheme>("Test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IRptEngine>(new WebReportViewer.Testing.FakeRptEngine());
        builder.Services.AddRptViewer(options =>
        {
            options.ReportsPath = root;
            configure(options);
        });

        WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapRptViewer().RequireAuthorization();
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    [Fact]
    public async Task RequiringAuthorization_BlocksAnonymousUsersFromReportsButNotFromTheScript()
    {
        (WebApplication app, HttpClient client) = await StartAsync(_ => { });
        await using WebApplication _ = app;
        using HttpClient anonymous = client;

        using HttpResponseMessage script = await anonymous.GetAsync("/rpt-viewer/assets/rpt-viewer.js");
        using HttpResponseMessage info = await anonymous.GetAsync("/rpt-viewer/info?report=Report");

        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, info.StatusCode);
        Assert.Empty(((WebReportViewer.Testing.FakeRptEngine)app.Services.GetRequiredService<IRptEngine>()).InfoRequests);
    }

    [Fact]
    public async Task RequiringAuthorization_LetsSignedInUsersThrough()
    {
        (WebApplication app, HttpClient client) = await StartAsync(_ => { });
        await using WebApplication _ = app;

        using HttpResponseMessage response = await client.GetAsync("/rpt-viewer/info?report=Report", user: "alice");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetParameter_ReadsBrowserAndServerValues()
    {
        string? seen = null;
        (WebApplication app, HttpClient client) = await StartAsync(options =>
            options.OnReportRequested = context =>
            {
                context.Parameters["FromServer"] = new DateOnly(2024, 2, 29);
                seen = string.Join("; ", new[]
                {
                    context.GetParameter<int>("Year").ToString(System.Globalization.CultureInfo.InvariantCulture),
                    context.GetParameter<string>("Region"),
                    context.GetParameter<bool>("Detail").ToString(),
                    context.GetParameter<int>("Missing").ToString(System.Globalization.CultureInfo.InvariantCulture),
                    context.GetParameter<DateOnly>("FromServer").ToString("yyyy-MM-dd"),
                    context.GetParameter<DateTime>("Stamp").ToString("yyyy-MM-ddTHH:mm"),
                });
                return ValueTask.CompletedTask;
            });
        await using WebApplication _ = app;

        using HttpResponseMessage response = await client.PostAsync("/rpt-viewer/render", JsonContent.Create(new
        {
            report = "Report",
            parameters = new { Year = 2024, Region = "East", Detail = true, Stamp = "2024-01-31T10:30:00" },
        }), user: "alice");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("2024; East; True; 0; 2024-02-29; 2024-01-31T10:30", seen);
    }

    private sealed class TestScheme(
        IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Test-User", out var user))
            {
                return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "Test");
            return Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(new Microsoft.AspNetCore.Authentication.AuthenticationTicket(new ClaimsPrincipal(identity), "Test")));
        }
    }
}

internal static class HttpClientTestExtensions
{
    public static Task<HttpResponseMessage> GetAsync(this HttpClient client, string url, string user) =>
        Send(client, new HttpRequestMessage(HttpMethod.Get, url), user);

    public static Task<HttpResponseMessage> PostAsync(this HttpClient client, string url, HttpContent content, string user) =>
        Send(client, new HttpRequestMessage(HttpMethod.Post, url) { Content = content }, user);

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request, string user)
    {
        request.Headers.Add("X-Test-User", user);
        return client.SendAsync(request);
    }
}
