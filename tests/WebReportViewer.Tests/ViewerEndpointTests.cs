using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace WebReportViewer.Tests;

public class ViewerEndpointTests
{
    [Fact]
    public async Task Assets_ServeTheComponentAndPdfJs()
    {
        await using TestSite site = await TestSite.StartAsync();

        using HttpResponseMessage script = await site.GetAsync("/rpt-viewer/assets/rpt-viewer.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
        Assert.Contains("customElements.define('rpt-viewer'", await script.Content.ReadAsStringAsync());

        foreach (string file in new[] { "pdfjs/pdf.min.mjs", "pdfjs/pdf.worker.min.mjs" })
        {
            using HttpResponseMessage response = await site.GetAsync("/rpt-viewer/assets/" + file);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/javascript", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Content.Headers.ContentLength > 100_000);
        }

        using HttpResponseMessage missing = await site.GetAsync("/rpt-viewer/assets/../RptViewerOptions.cs");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Assets_AnswerNotModifiedForMatchingETag()
    {
        await using TestSite site = await TestSite.StartAsync();
        using HttpResponseMessage first = await site.GetAsync("/rpt-viewer/assets/rpt-viewer.js");

        var request = new HttpRequestMessage(HttpMethod.Get, "/rpt-viewer/assets/rpt-viewer.js");
        request.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using HttpResponseMessage second = await site.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotModified, second.StatusCode);
    }

    [Fact]
    public async Task Info_ListsOnlyParametersTheUserMustSupply()
    {
        await using TestSite site = await TestSite.StartAsync(options =>
            options.OnReportRequested = context =>
            {
                context.Parameters["TenantId"] = 7;
                return ValueTask.CompletedTask;
            });
        site.Engine.Info = new RptReportInfo
        {
            Title = "Sales by region",
            Parameters =
            [
                new RptParameterInfo { Key = "Year", Name = "Year", Type = "number" },
                new RptParameterInfo { Key = "TenantId", Name = "TenantId", Type = "number" },
                new RptParameterInfo { Key = "Unused", Name = "Unused", InUse = false },
                new RptParameterInfo { Key = "Pm-Id@Lines", Name = "Pm-Id", Subreport = "Lines", Linked = true },
                new RptParameterInfo { Key = "tenantid@Lines", Name = "tenantid", Subreport = "Lines" },
            ],
        };

        JsonElement info = await site.GetJsonAsync("/rpt-viewer/info?report=Sales");

        Assert.Equal("Sales.rpt", info.GetProperty("report").GetString());
        Assert.Equal("Sales by region", info.GetProperty("title").GetString());
        Assert.Equal(["Year"], info.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("key").GetString()));
        Assert.Equal(
            ["pdf", "xlsx", "xls", "doc", "rtf", "csv"],
            info.GetProperty("exportFormats").EnumerateArray().Select(f => f.GetProperty("key").GetString()));
    }

    [Theory]
    [InlineData("Sub/Detail")]
    [InlineData("Sub\\Detail.rpt")]
    [InlineData("Sub/Detail.RPT")]
    [InlineData("Audit ")]
    [InlineData("Audit .rpt")]
    public async Task Info_FindsReportsInSubfolders(string name)
    {
        await using TestSite site = await TestSite.StartAsync();

        using HttpResponseMessage response = await site.GetAsync("/rpt-viewer/info?report=" + Uri.EscapeDataString(name));

        // On a case-sensitive file system "Detail.RPT" is a different file, and correctly not found.
        bool caseVariant = name.EndsWith(".RPT", StringComparison.Ordinal);
        HttpStatusCode expected = caseVariant && !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS() ? HttpStatusCode.NotFound : HttpStatusCode.OK;
        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Missing")]
    [InlineData("notes.txt")]
    [InlineData("../secret")]
    [InlineData("..\\secret.rpt")]
    [InlineData("Sub/../../secret")]
    [InlineData("Sub//Detail")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("Sales.rpt::$DATA")]
    [InlineData("Sales.rpt.")]
    [InlineData("Sales.rpt ")]
    [InlineData("Sub/")]
    [InlineData("Sub /Detail")]
    [InlineData("Sub./Detail")]
    public async Task Info_RejectsNamesOutsideTheReportsFolder(string name)
    {
        await using TestSite site = await TestSite.StartAsync();

        using HttpResponseMessage response = await site.GetAsync("/rpt-viewer/info?report=" + Uri.EscapeDataString(name));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(site.Engine.InfoRequests);
    }

    [Fact]
    public async Task Info_IsCachedUntilTheReportFileChanges()
    {
        await using TestSite site = await TestSite.StartAsync();

        await site.GetJsonAsync("/rpt-viewer/info?report=Sales");
        await site.GetJsonAsync("/rpt-viewer/info?report=Sales");
        Assert.Single(site.Engine.InfoRequests);

        string path = Path.Combine(site.ReportsPath, "Sales.rpt");
        File.WriteAllText(path, "a newer version of the report");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        await site.GetJsonAsync("/rpt-viewer/info?report=Sales");
        Assert.Equal(2, site.Engine.InfoRequests.Count);
    }

    [Fact]
    public async Task Render_ProducesAPdfThatSupportsRangeRequests()
    {
        await using TestSite site = await TestSite.StartAsync();

        JsonElement result = await site.RenderAsync(new { report = "Sales" });
        string id = result.GetProperty("documentId").GetString()!;
        Assert.Equal("Sales.pdf", result.GetProperty("fileName").GetString());

        using HttpResponseMessage pdf = await site.GetAsync($"/rpt-viewer/documents/{id}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("inline", pdf.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Contains("no-store", pdf.Headers.CacheControl?.ToString());
        byte[] bytes = await pdf.Content.ReadAsByteArrayAsync();
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(bytes, 0, 8));

        var ranged = new HttpRequestMessage(HttpMethod.Get, $"/rpt-viewer/documents/{id}/pdf");
        ranged.Headers.Range = new RangeHeaderValue(0, 4);
        using HttpResponseMessage partial = await site.Client.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("%PDF-", await partial.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Render_SendsBrowserValuesAndLetsTheServerOverrideThem()
    {
        await using TestSite site = await TestSite.StartAsync(options =>
        {
            options.Connection = new RptConnection { Server = "default-server" };
            options.OnReportRequested = context =>
            {
                Assert.Equal("Sales.rpt", context.ReportName);
                Assert.Equal(RptRequestKind.Render, context.Kind);
                context.Parameters["TenantId"] = 7;
                context.Connection = new RptConnection { Server = "sql01", Database = "Sales", UserId = "report", Password = "pw" };
                return ValueTask.CompletedTask;
            };
        });

        await site.RenderAsync(new
        {
            report = "Sales",
            refresh = true,
            parameters = new Dictionary<string, object?>
            {
                ["Year"] = 2024,
                ["Regions"] = new[] { "East", "West" },
                ["Period"] = new { from = "2024-01-01", to = "2024-03-31" },
                ["Note"] = null,
                ["tenantid"] = 999,
            },
        });

        RptExportRequest request = Assert.Single(site.Engine.Exports);
        Assert.Equal("pdf", request.Format);
        Assert.True(request.Refresh);
        Assert.Equal("sql01", request.Connection?.Server);
        Assert.Equal("pw", request.Connection?.Password);
        Assert.Equal(7, request.Parameters["TenantId"]);
        Assert.Equal(2024, ((JsonElement)request.Parameters["Year"]!).GetInt32());
        Assert.Equal(2, ((JsonElement)request.Parameters["Regions"]!).GetArrayLength());
        Assert.Equal("2024-03-31", ((JsonElement)request.Parameters["Period"]!).GetProperty("to").GetString());
        Assert.Null(request.Parameters["Note"]);
        Assert.Equal(5, request.Parameters.Count);
    }

    [Fact]
    public async Task Render_UsesTheDefaultConnectionWhenTheCallbackSetsNone()
    {
        await using TestSite site = await TestSite.StartAsync(options => options.Connection = new RptConnection { Server = "default-server" });

        await site.RenderAsync(new { report = "Sales" });

        Assert.Equal("default-server", Assert.Single(site.Engine.Exports).Connection?.Server);
    }

    [Fact]
    public async Task Render_DeniedByTheCallback_AnswersForbiddenWithoutRunningTheReport()
    {
        await using TestSite site = await TestSite.StartAsync(options =>
            options.OnReportRequested = context =>
            {
                context.Deny("Finance only.");
                return ValueTask.CompletedTask;
            });

        using HttpResponseMessage render = await site.PostRenderAsync(new { report = "Sales" });
        using HttpResponseMessage info = await site.GetAsync("/rpt-viewer/info?report=Sales");

        Assert.Equal(HttpStatusCode.Forbidden, render.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, info.StatusCode);
        JsonElement body = JsonDocument.Parse(await render.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("forbidden", body.GetProperty("code").GetString());
        Assert.Equal("Finance only.", body.GetProperty("message").GetString());
        Assert.Empty(site.Engine.Exports);
        Assert.Empty(site.Engine.InfoRequests);
    }

    [Fact]
    public async Task Render_HandsDataSetsToTheEngineWithTheirSchema()
    {
        await using TestSite site = await TestSite.StartAsync(options =>
            options.OnReportRequested = context =>
            {
                if (context.Kind == RptRequestKind.Render)
                {
                    var orders = new DataTable("Orders");
                    orders.Columns.Add("Id", typeof(int));
                    orders.Columns.Add("Customer", typeof(string));
                    orders.Rows.Add(1, "Contoso");
                    var data = new DataSet("SalesData");
                    data.Tables.Add(orders);
                    context.SetDataSource(data);
                    context.SetDataSource(data.Copy(), subreport: "Lines");
                }

                return ValueTask.CompletedTask;
            });

        await site.RenderAsync(new { report = "Sales" });

        RptExportRequest request = Assert.Single(site.Engine.Exports);
        Assert.Equal([null, "Lines"], request.DataSources.Select(d => d.Subreport));
        Assert.Equal(2, site.Engine.DataSetXml.Count);
        Assert.All(site.Engine.DataSetXml, xml =>
        {
            Assert.Contains("xs:schema", xml);
            Assert.Contains("<Customer>Contoso</Customer>", xml);
        });
    }

    [Fact]
    public async Task Export_DownloadsOtherFormatsAndRunsEachOnlyOnce()
    {
        await using TestSite site = await TestSite.StartAsync();
        JsonElement result = await site.RenderAsync(new { report = "Sub/Detail", parameters = new { Year = 2024 } });
        string id = result.GetProperty("documentId").GetString()!;

        using HttpResponseMessage first = await site.GetAsync($"/rpt-viewer/documents/{id}/export/xlsx");
        using HttpResponseMessage second = await site.GetAsync($"/rpt-viewer/documents/{id}/export/xlsx");
        using HttpResponseMessage pdf = await site.GetAsync($"/rpt-viewer/documents/{id}/export/pdf");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", first.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", first.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Detail.xlsx", first.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.StartsWith("xlsx export of Detail.rpt", await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);

        // One PDF render, one xlsx export; the repeat and the PDF download reuse existing files.
        Assert.Equal(["pdf", "xlsx"], site.Engine.Exports.Select(e => e.Format));
        Assert.Equal(2024, ((JsonElement)site.Engine.Exports.Last().Parameters["Year"]!).GetInt32());
    }

    [Theory]
    [InlineData("xml")]
    [InlineData("exe")]
    public async Task Export_RejectsFormatsThatAreNotEnabled(string format)
    {
        await using TestSite site = await TestSite.StartAsync();
        string id = (await site.RenderAsync(new { report = "Sales" })).GetProperty("documentId").GetString()!;

        using HttpResponseMessage response = await site.GetAsync($"/rpt-viewer/documents/{id}/export/{format}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Single(site.Engine.Exports);
    }

    [Fact]
    public async Task Documents_AreVisibleOnlyToTheUserWhoRenderedThem()
    {
        await using TestSite site = await TestSite.StartAsync();
        string id = (await site.RenderAsync(new { report = "Sales" }, user: "alice")).GetProperty("documentId").GetString()!;

        using HttpResponseMessage owner = await site.GetAsync($"/rpt-viewer/documents/{id}/pdf", user: "alice");
        using HttpResponseMessage other = await site.GetAsync($"/rpt-viewer/documents/{id}/pdf", user: "bob");
        using HttpResponseMessage anonymous = await site.GetAsync($"/rpt-viewer/documents/{id}/export/xlsx");
        using HttpResponseMessage unknown = await site.GetAsync("/rpt-viewer/documents/0123456789abcdef0123456789abcdef/pdf", user: "alice");

        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Theory]
    [InlineData(RptErrorCodes.MissingParameters, HttpStatusCode.BadRequest)]
    [InlineData(RptErrorCodes.InvalidParameter, HttpStatusCode.BadRequest)]
    [InlineData(RptErrorCodes.RuntimeNotAvailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(RptErrorCodes.Timeout, HttpStatusCode.GatewayTimeout)]
    [InlineData(RptErrorCodes.LogonFailed, HttpStatusCode.InternalServerError)]
    public async Task EngineErrors_MapToStatusCodesAndHideDetailsInProduction(string code, HttpStatusCode expected)
    {
        await using TestSite site = await TestSite.StartAsync();
        site.Engine.Failure = new RptEngineException(code, "Safe message.", "Login failed for user 'sa' on SQL01.");

        using HttpResponseMessage response = await site.PostRenderAsync(new { report = "Sales" });

        Assert.Equal(expected, response.StatusCode);
        string text = await response.Content.ReadAsStringAsync();
        JsonElement body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("Safe message.", body.GetProperty("message").GetString());
        Assert.DoesNotContain("SQL01", text);
    }

    [Fact]
    public async Task EngineErrors_IncludeDetailsInDevelopment()
    {
        await using TestSite site = await TestSite.StartAsync(environment: "Development");
        site.Engine.Failure = new RptEngineException(RptErrorCodes.LogonFailed, "Safe message.", "Login failed for user 'sa' on SQL01.");

        using HttpResponseMessage response = await site.PostRenderAsync(new { report = "Sales" });

        JsonElement body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Contains("SQL01", body.GetProperty("detail").GetString());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{ \"report\": \"../secret\" }")]
    [InlineData("null")]
    public async Task Render_RejectsBadRequests(string json)
    {
        await using TestSite site = await TestSite.StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, "/rpt-viewer/render")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };

        using HttpResponseMessage response = await site.Client.SendAsync(request);

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound });
        Assert.Empty(site.Engine.Exports);
    }
}
