using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace WebReportViewer.Engine;

/// <summary>Renders reports with a pool of RptWorker.exe processes on this machine.</summary>
internal sealed class LocalRptEngine : IRptEngine, IDisposable
{
    private readonly RptEngineOptions _options;
    private readonly ILogger<LocalRptEngine> _logger;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentStack<WorkerProcess> _idle = new();
    private readonly Timer _reaper;
    private volatile bool _disposed;

    public LocalRptEngine(IOptions<RptEngineOptions> options, ILogger<LocalRptEngine> logger)
    {
        _options = options.Value;
        _logger = logger;
        _slots = new SemaphoreSlim(Math.Max(1, _options.MaxWorkers));
        _reaper = new Timer(_ => ReapIdleWorkers(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public async Task<RptEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            WorkerResponse response = await ExecuteAsync(new WorkerRequest { Op = "ping" }, cancellationToken);
            bool installed = response.Runtime?.Installed == true;
            return new RptEngineStatus
            {
                Available = installed,
                RuntimeVersion = response.Runtime?.Version,
                Is64BitWorker = response.Runtime?.Is64BitProcess,
                Message = installed
                    ? null
                    : $"The SAP Crystal Reports runtime engine for .NET Framework ({(response.Runtime?.Is64BitProcess == true ? "64-bit" : "32-bit")}) is not installed on this server.",
            };
        }
        catch (RptEngineException ex)
        {
            return new RptEngineStatus { Available = false, Message = ex.Message };
        }
    }

    public async Task<RptReportInfo> GetReportInfoAsync(string reportPath, CancellationToken cancellationToken = default)
    {
        WorkerResponse response = await ExecuteAsync(new WorkerRequest { Op = "info", ReportPath = reportPath }, cancellationToken);
        return response.Info ?? throw new RptEngineException(RptErrorCodes.EngineError, "The report worker returned no report information.");
    }

    public async Task ExportAsync(RptExportRequest request, string outputPath, CancellationToken cancellationToken = default)
    {
        if (!RptExportFormat.TryGet(request.Format, out _))
        {
            throw new RptEngineException(RptErrorCodes.UnsupportedFormat, $"Unsupported export format '{request.Format}'.");
        }

        await ExecuteAsync(
            new WorkerRequest
            {
                Op = "export",
                ReportPath = request.ReportPath,
                OutputPath = outputPath,
                Format = request.Format,
                Refresh = request.Refresh,
                Connection = request.Connection,
                Parameters = request.Parameters,
                DataSources = request.DataSources.Select(d => new WorkerDataSource(d.Subreport, d.XmlPath)).ToList(),
            },
            cancellationToken);

        if (!File.Exists(outputPath))
        {
            throw new RptEngineException(RptErrorCodes.ExportFailed, "The report engine produced no output.");
        }
    }

    /// <summary>Runs one request on a pooled worker and throws when the worker reports a failure.</summary>
    internal async Task<WorkerResponse> ExecuteAsync(WorkerRequest request, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string executable = WorkerLocator.Resolve(_options);

        await _slots.WaitAsync(cancellationToken);
        WorkerProcess? worker = null;
        try
        {
            worker = Rent(executable);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_options.Timeout);

            WorkerResponse response;
            try
            {
                response = await worker.SendAsync(request, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Report worker timed out after {Timeout} running '{Op}' on {Report}.", _options.Timeout, request.Op, request.ReportPath);
                throw new RptEngineException(RptErrorCodes.Timeout, $"The report took longer than {_options.Timeout.TotalSeconds:0.#} seconds and was cancelled.");
            }

            Return(worker);
            worker = null;

            if (!response.Ok)
            {
                throw new RptEngineException(
                    response.Error?.Code ?? RptErrorCodes.EngineError,
                    response.Error?.Message ?? "The report engine failed.",
                    response.Error?.Detail);
            }

            return response;
        }
        finally
        {
            // Still set means the request did not complete cleanly; the process cannot be reused.
            worker?.Dispose();
            _slots.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reaper.Dispose();
        while (_idle.TryPop(out WorkerProcess? worker))
        {
            worker.Dispose();
        }
    }

    private WorkerProcess Rent(string executable)
    {
        while (_idle.TryPop(out WorkerProcess? idle))
        {
            if (!idle.HasExited)
            {
                return idle;
            }

            idle.Dispose();
        }

        return WorkerProcess.Start(executable, _logger);
    }

    private void Return(WorkerProcess worker)
    {
        worker.JobCount++;
        worker.LastUsedUtc = DateTime.UtcNow;

        if (_disposed || worker.JobCount >= _options.RecycleAfter)
        {
            worker.Dispose();
            return;
        }

        _idle.Push(worker);
    }

    private void ReapIdleWorkers()
    {
        var keep = new List<WorkerProcess>();
        DateTime cutoff = DateTime.UtcNow - _options.IdleTimeout;

        while (_idle.TryPop(out WorkerProcess? worker))
        {
            if (worker.LastUsedUtc < cutoff || worker.HasExited)
            {
                worker.Dispose();
            }
            else
            {
                keep.Add(worker);
            }
        }

        foreach (WorkerProcess worker in keep)
        {
            _idle.Push(worker);
        }

        if (_disposed)
        {
            while (_idle.TryPop(out WorkerProcess? worker))
            {
                worker.Dispose();
            }
        }
    }
}
