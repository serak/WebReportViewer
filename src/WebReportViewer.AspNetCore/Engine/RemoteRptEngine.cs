using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace WebReportViewer.Engine;

/// <summary>Body of the "request" part sent to a render node's export endpoint.</summary>
internal sealed class RemoteExportRequest
{
    public string Format { get; init; } = RptExportFormat.Pdf;
    public bool Refresh { get; init; }
    public RptConnection? Connection { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Parameters { get; init; }
    public IReadOnlyList<RemoteDataSource> DataSources { get; init; } = [];
}

/// <summary>Points at the multipart file part that carries a DataSet.</summary>
internal sealed record RemoteDataSource(string? Subreport, string Part);

/// <summary>
/// Renders reports on a render node over HTTP, so the site itself can run on any platform.
/// The report file and its DataSets are uploaded with each request; the node keeps no state.
/// </summary>
internal sealed class RemoteRptEngine : IRptEngine
{
    public const string HttpClientName = "WebReportViewer.Engine";
    public const string ApiKeyHeader = "X-Rpt-Engine-Key";

    private static readonly TimeSpan TransferAllowance = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly RptEngineOptions _options;
    private readonly Uri _baseAddress;

    public RemoteRptEngine(IHttpClientFactory httpClientFactory, IOptions<RptEngineOptions> options)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;

        Uri url = _options.RemoteUrl ?? throw new InvalidOperationException("RptEngineOptions.RemoteUrl is not set.");
        _baseAddress = url.AbsoluteUri.EndsWith('/') ? url : new Uri(url.AbsoluteUri + "/");
    }

    public async Task<RptEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using HttpClient client = CreateClient();
            using HttpResponseMessage response = await SendAsync(client, new HttpRequestMessage(HttpMethod.Get, "status"), cancellationToken);
            RptEngineStatus? status = await response.Content.ReadFromJsonAsync<RptEngineStatus>(RptJson.Options, cancellationToken);
            return new RptEngineStatus
            {
                Mode = "remote",
                Available = status?.Available == true,
                RuntimeVersion = status?.RuntimeVersion,
                Is64BitWorker = status?.Is64BitWorker,
                Message = status?.Message,
            };
        }
        catch (RptEngineException ex)
        {
            return new RptEngineStatus { Mode = "remote", Available = false, Message = ex.Message };
        }
    }

    public async Task<RptReportInfo> GetReportInfoAsync(string reportPath, CancellationToken cancellationToken = default)
    {
        using var content = new MultipartFormDataContent();
        await using FileStream report = OpenReport(reportPath);
        content.Add(FileContent(report), "report", "report.rpt");

        using HttpClient client = CreateClient();
        using HttpResponseMessage response = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, "info") { Content = content }, cancellationToken);
        return await response.Content.ReadFromJsonAsync<RptReportInfo>(RptJson.Options, cancellationToken)
            ?? throw new RptEngineException(RptErrorCodes.EngineError, "The render node returned no report information.");
    }

    public async Task ExportAsync(RptExportRequest request, string outputPath, CancellationToken cancellationToken = default)
    {
        var streams = new List<FileStream>();
        try
        {
            using var content = new MultipartFormDataContent();

            var dataSources = new List<RemoteDataSource>();
            for (int i = 0; i < request.DataSources.Count; i++)
            {
                string part = $"data{i}";
                var stream = new FileStream(request.DataSources[i].XmlPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                streams.Add(stream);
                content.Add(FileContent(stream), part, part + ".xml");
                dataSources.Add(new RemoteDataSource(request.DataSources[i].Subreport, part));
            }

            var body = new RemoteExportRequest
            {
                Format = request.Format,
                Refresh = request.Refresh,
                Connection = request.Connection,
                Parameters = request.Parameters.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value, RptJson.Options)),
                DataSources = dataSources,
            };
            content.Add(new StringContent(JsonSerializer.Serialize(body, RptJson.Options)), "request");

            FileStream report = OpenReport(request.ReportPath);
            streams.Add(report);
            content.Add(FileContent(report), "report", "report.rpt");

            using HttpClient client = CreateClient();
            using HttpResponseMessage response = await SendAsync(client, new HttpRequestMessage(HttpMethod.Post, "export") { Content = content }, cancellationToken);

            try
            {
                await using FileStream output = File.Create(outputPath);
                await response.Content.CopyToAsync(output, cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw Unreachable(ex);
            }
        }
        finally
        {
            foreach (FileStream stream in streams)
            {
                await stream.DisposeAsync();
            }
        }
    }

    private HttpClient CreateClient()
    {
        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);
        client.BaseAddress = _baseAddress;
        client.Timeout = _options.Timeout + TransferAllowance;
        if (!string.IsNullOrEmpty(_options.RemoteApiKey))
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(ApiKeyHeader, _options.RemoteApiKey);
        }

        return client;
    }

    /// <summary>Sends the request and returns the response only when it succeeded.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using (request)
            {
                response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
        }
        catch (HttpRequestException ex)
        {
            throw Unreachable(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RptEngineException(RptErrorCodes.Timeout, "The report render node did not answer in time.", ex.Message, ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            throw await RptResults.ReadErrorAsync(response, cancellationToken);
        }
    }

    private RptEngineException Unreachable(Exception ex) =>
        new(RptErrorCodes.EngineUnreachable, "The report render node could not be reached.", $"{_baseAddress}: {ex.Message}", ex);

    private static FileStream OpenReport(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new RptEngineException(RptErrorCodes.ReportNotFound, "Report file not found.", path, ex);
        }
    }

    private static StreamContent FileContent(Stream stream)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }
}
