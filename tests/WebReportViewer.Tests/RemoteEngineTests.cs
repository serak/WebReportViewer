using System.Data;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using WebReportViewer.Engine;
using WebReportViewer.Testing;

namespace WebReportViewer.Tests;

/// <summary>
/// The cross-platform path: a site hands its reports to a render node over HTTP. Here the node runs
/// in memory with a fake engine, and the real <see cref="RemoteRptEngine"/> talks to it.
/// </summary>
public sealed class RemoteEngineTests : IAsyncLifetime
{
    private const string ApiKey = "test-key-1234";

    private readonly FakeRptEngine _nodeEngine = new();
    private readonly string _work = Path.Combine(Path.GetTempPath(), "WebReportViewer.Tests", Guid.NewGuid().ToString("N"));
    private WebApplication _node = null!;
    private string _reportPath = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_work);
        _reportPath = Path.Combine(_work, "Sales.rpt");
        await File.WriteAllTextAsync(_reportPath, "fake report");

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IRptEngine>(_nodeEngine);
        builder.Services.AddRptEngineHost(options => options.ApiKey = ApiKey);
        _node = builder.Build();
        _node.MapRptEngineHost();
        await _node.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _node.DisposeAsync();
        Directory.Delete(_work, recursive: true);
    }

    [Fact]
    public async Task Status_ComesFromTheNode()
    {
        await using ServiceProvider services = CreateClient();

        RptEngineStatus status = await services.GetRequiredService<IRptEngine>().GetStatusAsync();

        Assert.True(status.Available);
        Assert.Equal("remote", status.Mode);
        Assert.Equal("fake", status.RuntimeVersion);
    }

    [Fact]
    public async Task Info_UploadsTheReportAndReturnsItsParameters()
    {
        _nodeEngine.Info = new RptReportInfo
        {
            Title = "Sales",
            HasSavedData = true,
            Parameters =
            [
                new RptParameterInfo
                {
                    Key = "Year", Name = "Year", Type = "number", Minimum = 2000,
                    DefaultValues = [new RptParameterValue { Value = 2024, Description = "This year" }],
                },
            ],
        };
        await using ServiceProvider services = CreateClient();

        RptReportInfo info = await services.GetRequiredService<IRptEngine>().GetReportInfoAsync(_reportPath);

        Assert.Equal("Sales", info.Title);
        Assert.True(info.HasSavedData);
        RptParameterInfo year = Assert.Single(info.Parameters);
        Assert.Equal("number", year.Type);
        Assert.Equal("This year", Assert.Single(year.DefaultValues).Description);
        Assert.Equal(2024, ((JsonElement)year.DefaultValues[0].Value!).GetInt32());
    }

    [Fact]
    public async Task Export_SendsEverythingTheNodeNeedsAndStoresTheResult()
    {
        string dataPath = Path.Combine(_work, "data0.xml");
        var table = new DataTable("Orders");
        table.Columns.Add("Customer", typeof(string));
        table.Rows.Add("Contoso");
        var data = new DataSet("SalesData");
        data.Tables.Add(table);
        data.WriteXml(dataPath, XmlWriteMode.WriteSchema);

        string output = Path.Combine(_work, "out.pdf");
        await using ServiceProvider services = CreateClient();

        await services.GetRequiredService<IRptEngine>().ExportAsync(
            new RptExportRequest
            {
                ReportPath = _reportPath,
                Format = "pdf",
                Refresh = true,
                Connection = new RptConnection { Server = "sql01", Database = "Sales", UserId = "report", Password = "pw", IntegratedSecurity = false },
                Parameters = new Dictionary<string, object?>
                {
                    ["Year"] = 2024,
                    ["Name"] = "Zoë",
                    ["Since"] = new DateTime(2024, 1, 31, 10, 30, 0),
                    ["Day"] = new DateOnly(2024, 2, 29),
                    ["Period"] = new RptRange(new DateOnly(2024, 1, 1), null),
                    ["Regions"] = new[] { "East", "West" },
                    ["Nothing"] = null,
                },
                DataSources = [new RptDataSourceFile("Lines", dataPath)],
            },
            output);

        Assert.StartsWith("%PDF-", await File.ReadAllTextAsync(output));

        RptExportRequest received = Assert.Single(_nodeEngine.Exports);
        Assert.Equal("pdf", received.Format);
        Assert.True(received.Refresh);
        Assert.Equal("sql01", received.Connection?.Server);
        Assert.Equal("pw", received.Connection?.Password);
        Assert.False(received.Connection?.IntegratedSecurity);
        Assert.NotEqual(_reportPath, received.ReportPath);
        Assert.EndsWith(".rpt", received.ReportPath);

        Assert.Equal(2024, Json(received, "Year").GetInt32());
        Assert.Equal("Zoë", Json(received, "Name").GetString());
        Assert.Equal("2024-01-31T10:30:00", Json(received, "Since").GetString());
        Assert.Equal("2024-02-29", Json(received, "Day").GetString());
        Assert.Equal("2024-01-01", Json(received, "Period").GetProperty("from").GetString());
        Assert.False(Json(received, "Period").TryGetProperty("to", out _), "an open-ended bound is sent by leaving it out");
        Assert.True(Json(received, "Period").GetProperty("includeFrom").GetBoolean());
        Assert.Equal(2, Json(received, "Regions").GetArrayLength());
        Assert.Null(received.Parameters["Nothing"]);

        Assert.Equal("Lines", Assert.Single(received.DataSources).Subreport);
        Assert.Contains("<Customer>Contoso</Customer>", Assert.Single(_nodeEngine.DataSetXml));
        Assert.False(File.Exists(received.ReportPath), "the node should delete uploaded files once it has answered");
    }

    [Fact]
    public async Task Export_SurfacesEngineErrorsWithTheirCode()
    {
        _nodeEngine.Failure = new RptEngineException(RptErrorCodes.LogonFailed, "The report could not log on to its database.", "Login failed for user 'sa'.");
        await using ServiceProvider services = CreateClient();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
            services.GetRequiredService<IRptEngine>().ExportAsync(new RptExportRequest { ReportPath = _reportPath }, Path.Combine(_work, "out.pdf")));

        Assert.Equal(RptErrorCodes.LogonFailed, ex.Code);
        Assert.Equal("The report could not log on to its database.", ex.Message);
        Assert.Equal("Login failed for user 'sa'.", ex.Detail);
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Node_RejectsCallersWithoutTheKey(string? key)
    {
        await using ServiceProvider services = CreateClient(key);
        IRptEngine engine = services.GetRequiredService<IRptEngine>();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() => engine.GetReportInfoAsync(_reportPath));
        RptEngineStatus status = await engine.GetStatusAsync();

        Assert.Equal(RptErrorCodes.Forbidden, ex.Code);
        Assert.False(status.Available);
        Assert.Empty(_nodeEngine.InfoRequests);
    }

    [Fact]
    public async Task Node_RejectsRequestsThatAreNotMultipart()
    {
        using HttpClient client = _node.GetTestClient();
        client.DefaultRequestHeaders.Add(RemoteRptEngine.ApiKeyHeader, ApiKey);

        using HttpResponseMessage response = await client.PostAsync("/rpt-engine/export", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Export_ReportsAnUnreachableNode()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRptEngine(options =>
        {
            options.RemoteUrl = new Uri("http://127.0.0.1:1/rpt-engine");
            options.RemoteApiKey = ApiKey;
        });
        await using ServiceProvider provider = services.BuildServiceProvider();
        IRptEngine engine = provider.GetRequiredService<IRptEngine>();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() => engine.GetReportInfoAsync(_reportPath));
        RptEngineStatus status = await engine.GetStatusAsync();

        Assert.Equal(RptErrorCodes.EngineUnreachable, ex.Code);
        Assert.False(status.Available);
    }

    [Fact]
    public void MapRptEngineHost_RefusesToStartWithoutAnApiKey()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRptEngineHost(_ => { });
        using WebApplication app = builder.Build();

        Assert.Throws<InvalidOperationException>(() => app.MapRptEngineHost());
    }

    private static JsonElement Json(RptExportRequest request, string key) => (JsonElement)request.Parameters[key]!;

    /// <summary>Builds a container whose engine is the remote client, wired to the in-memory node.</summary>
    private ServiceProvider CreateClient(string? apiKey = ApiKey)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRptEngine(options =>
        {
            options.RemoteUrl = new Uri("http://render-node/rpt-engine");
            options.RemoteApiKey = apiKey;
        });
        services.AddHttpClient(RemoteRptEngine.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => _node.GetTestServer().CreateHandler());
        return services.BuildServiceProvider();
    }
}
