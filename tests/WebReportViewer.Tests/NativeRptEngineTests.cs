using Microsoft.Extensions.DependencyInjection;
using WebReportViewer.Native;
using WebReportViewer.Testing;

namespace WebReportViewer.Tests;

public class NativeRptEngineTests
{
    private readonly NativeRptEngine _engine = new();

    [Fact]
    public async Task ExportAsync_RejectsFormatsOtherThanPdf()
    {
        var request = new RptExportRequest { ReportPath = "missing.rpt", Format = "html" };

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(
            () => _engine.ExportAsync(request, Path.GetTempFileName()));

        Assert.Equal(RptErrorCodes.UnsupportedFormat, ex.Code);
    }

    [Fact]
    public async Task ExportAsync_MapsAMissingReportToReportNotFound()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.rpt");
        var request = new RptExportRequest { ReportPath = missing };

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(
            () => _engine.ExportAsync(request, Path.GetTempFileName()));

        Assert.Equal(RptErrorCodes.ReportNotFound, ex.Code);
    }

    [Fact]
    public async Task ExportAsync_MapsAnUnreadableFileToLoadFailed()
    {
        string path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "not a compound file");
            var request = new RptExportRequest { ReportPath = path };

            RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(
                () => _engine.ExportAsync(request, Path.GetTempFileName()));

            Assert.Equal(RptErrorCodes.LoadFailed, ex.Code);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task GetReportInfoAsync_MapsAMissingReportToReportNotFound()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.rpt");

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(
            () => _engine.GetReportInfoAsync(missing));

        Assert.Equal(RptErrorCodes.ReportNotFound, ex.Code);
    }

    [Fact]
    public void AddNativeRptEngine_ReplacesAnEngineRegisteredBefore()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IRptEngine>(new FakeRptEngine());

        services.AddNativeRptEngine();

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.IsType<NativeRptEngine>(provider.GetRequiredService<IRptEngine>());
    }

    [Fact]
    public async Task GetStatusAsync_ReportsTheNativeMode()
    {
        RptEngineStatus status = await _engine.GetStatusAsync();

        Assert.True(status.Available);
        Assert.Equal("native", status.Mode);
        Assert.NotNull(status.Message);
    }
}
