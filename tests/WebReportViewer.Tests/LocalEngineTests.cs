using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using WebReportViewer.Engine;

namespace WebReportViewer.Tests;

/// <summary>Runs only on Windows, where RptWorker.exe can start.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The report worker process only runs on Windows.";
        }
    }
}

/// <summary>
/// Drives the real RptWorker.exe. These tests pass with or without the SAP Crystal Reports runtime:
/// they cover the process plumbing, not Crystal's rendering.
/// </summary>
public sealed class LocalEngineTests
{
    static LocalEngineTests()
    {
        // Lets the worker accept the "sleep" and "crash" operations used below.
        Environment.SetEnvironmentVariable("RPTWORKER_ENABLE_TEST_OPS", "1");
    }

    [WindowsFact]
    public async Task Status_ReportsTheWorkerAndWhetherTheRuntimeIsInstalled()
    {
        using LocalRptEngine engine = Create();

        RptEngineStatus status = await engine.GetStatusAsync();

        Assert.Equal("local", status.Mode);
        Assert.NotNull(status.Is64BitWorker);
        Assert.Equal(status.Available, status.RuntimeVersion is not null);
        Assert.Equal(status.Available, status.Message is null);
    }

    [WindowsFact]
    public async Task Bitness_SelectsTheMatchingWorkerBuild()
    {
        using LocalRptEngine x86 = Create(o => o.WorkerBitness = RptWorkerBitness.X86);
        using LocalRptEngine x64 = Create(o => o.WorkerBitness = RptWorkerBitness.X64);

        Assert.False((await x86.GetStatusAsync()).Is64BitWorker);
        Assert.True((await x64.GetStatusAsync()).Is64BitWorker);
    }

    [WindowsFact]
    public async Task Info_ForAMissingFile_FailsWithReportNotFound()
    {
        using LocalRptEngine engine = Create();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
            engine.GetReportInfoAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".rpt")));

        Assert.Equal(RptErrorCodes.ReportNotFound, ex.Code);
    }

    [WindowsFact]
    public async Task Export_OfAFileThatIsNotAReport_FailsWithAClearCode()
    {
        string report = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".rpt");
        string output = Path.ChangeExtension(report, ".pdf");
        await File.WriteAllTextAsync(report, "this is not a Crystal report");
        try
        {
            using LocalRptEngine engine = Create();
            bool runtimeInstalled = (await engine.GetStatusAsync()).Available;

            RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
                engine.ExportAsync(new RptExportRequest { ReportPath = report }, output));

            Assert.Equal(runtimeInstalled ? RptErrorCodes.LoadFailed : RptErrorCodes.RuntimeNotAvailable, ex.Code);
            Assert.False(File.Exists(output));
        }
        finally
        {
            File.Delete(report);
        }
    }

    [WindowsFact]
    public async Task Export_RejectsUnknownFormatsBeforeStartingAWorker()
    {
        using LocalRptEngine engine = Create();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
            engine.ExportAsync(new RptExportRequest { ReportPath = "x.rpt", Format = "exe" }, "x.exe"));

        Assert.Equal(RptErrorCodes.UnsupportedFormat, ex.Code);
    }

    [WindowsFact]
    public async Task Timeout_KillsTheWorkerAndTheNextRequestStillWorks()
    {
        // The timeout also covers starting the worker process, so it cannot be much shorter than this.
        using LocalRptEngine engine = Create(o => o.Timeout = TimeSpan.FromSeconds(3));

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
            engine.ExecuteAsync(new WorkerRequest { Op = "sleep", DelayMs = 30_000 }, CancellationToken.None));

        Assert.Equal(RptErrorCodes.Timeout, ex.Code);
        Assert.True((await engine.ExecuteAsync(new WorkerRequest { Op = "ping" }, CancellationToken.None)).Ok);
    }

    [WindowsFact]
    public async Task Cancellation_StopsWaitingAndTheNextRequestStillWorks()
    {
        using LocalRptEngine engine = Create();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.ExecuteAsync(new WorkerRequest { Op = "sleep", DelayMs = 30_000 }, cancel.Token));

        Assert.True((await engine.ExecuteAsync(new WorkerRequest { Op = "ping" }, CancellationToken.None)).Ok);
    }

    [WindowsFact]
    public async Task Crash_IsReportedAndTheNextRequestStillWorks()
    {
        using LocalRptEngine engine = Create();

        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() =>
            engine.ExecuteAsync(new WorkerRequest { Op = "crash" }, CancellationToken.None));

        Assert.Equal(RptErrorCodes.WorkerCrashed, ex.Code);
        Assert.Contains("Exit code: 3", ex.Detail);
        Assert.True((await engine.ExecuteAsync(new WorkerRequest { Op = "ping" }, CancellationToken.None)).Ok);
    }

    [WindowsFact]
    public async Task ConcurrentRequests_ShareTheWorkerPool()
    {
        using LocalRptEngine engine = Create(o =>
        {
            o.MaxWorkers = 2;
            o.RecycleAfter = 3;
        });

        WorkerResponse[] responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ =>
            engine.ExecuteAsync(new WorkerRequest { Op = "sleep", DelayMs = 50 }, CancellationToken.None)));

        Assert.All(responses, r => Assert.True(r.Ok));
    }

    [WindowsFact]
    public async Task MissingWorkerFolder_IsReportedAsNotConfigured()
    {
        using LocalRptEngine engine = Create(o => o.WorkerDirectory = Path.Combine(Path.GetTempPath(), "no-such-folder"));

        RptEngineStatus status = await engine.GetStatusAsync();
        RptEngineException ex = await Assert.ThrowsAsync<RptEngineException>(() => engine.GetReportInfoAsync("x.rpt"));

        Assert.False(status.Available);
        Assert.Equal(RptErrorCodes.EngineNotConfigured, ex.Code);
    }

    [Fact]
    public async Task OffWindows_TheLocalEngineExplainsThatARenderNodeIsNeeded()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using LocalRptEngine engine = Create();

        RptEngineStatus status = await engine.GetStatusAsync();

        Assert.False(status.Available);
        Assert.Contains("RemoteUrl", status.Message);
    }

    private static LocalRptEngine Create(Action<RptEngineOptions>? configure = null)
    {
        var options = new RptEngineOptions();
        configure?.Invoke(options);
        return new LocalRptEngine(Options.Create(options), NullLogger<LocalRptEngine>.Instance);
    }
}
