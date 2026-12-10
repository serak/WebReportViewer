using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace WebReportViewer.Engine;

/// <summary>One RptWorker.exe process. It handles a single request at a time.</summary>
internal sealed class WorkerProcess : IDisposable
{
    private const int StderrLinesKept = 20;

    private readonly Process _process;
    private readonly ILogger _logger;
    private readonly Queue<string> _stderr = new();

    private WorkerProcess(Process process, ILogger logger)
    {
        _process = process;
        _logger = logger;
    }

    public int JobCount { get; set; }

    public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;

    public bool HasExited => _process.HasExited;

    public static WorkerProcess Start(string executablePath, ILogger logger)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var startInfo = new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = Path.GetDirectoryName(executablePath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
        };

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("Process.Start returned null.");
        }
        catch (Exception ex)
        {
            throw new RptEngineException(RptErrorCodes.EngineError, "The report worker process could not be started.", ex.ToString(), ex);
        }

        var worker = new WorkerProcess(process, logger);
        process.ErrorDataReceived += worker.OnStderr;
        process.BeginErrorReadLine();
        logger.LogDebug("Started report worker {Path} (pid {Pid}).", executablePath, process.Id);
        return worker;
    }

    /// <summary>
    /// Sends a request and waits for the response. After any exception the process is in an
    /// unknown state and must be disposed.
    /// </summary>
    public async Task<WorkerResponse> SendAsync(WorkerRequest request, CancellationToken cancellationToken)
    {
        string json = JsonSerializer.Serialize(request, RptJson.Options);
        string? line;
        try
        {
            await _process.StandardInput.WriteLineAsync(json.AsMemory(), cancellationToken);
            await _process.StandardInput.FlushAsync(cancellationToken);
            line = await _process.StandardOutput.ReadLineAsync(cancellationToken);
        }
        catch (IOException ex)
        {
            throw Crashed(ex);
        }

        if (line is null)
        {
            throw Crashed(null);
        }

        WorkerResponse? response;
        try
        {
            response = JsonSerializer.Deserialize<WorkerResponse>(line, RptJson.Options);
        }
        catch (JsonException ex)
        {
            throw new RptEngineException(RptErrorCodes.EngineError, "The report worker sent an unreadable response.", line, ex);
        }

        if (response is null || response.Id != request.Id)
        {
            throw new RptEngineException(RptErrorCodes.EngineError, "The report worker sent an unexpected response.", line);
        }

        return response;
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            _logger.LogDebug(ex, "Could not kill report worker.");
        }

        _process.Dispose();
    }

    private RptEngineException Crashed(Exception? inner)
    {
        string exit = "unknown";
        try
        {
            if (_process.WaitForExit(2000))
            {
                exit = _process.ExitCode.ToString();
            }
        }
        catch (InvalidOperationException)
        {
        }

        string stderr;
        lock (_stderr)
        {
            stderr = string.Join(Environment.NewLine, _stderr);
        }

        return new RptEngineException(
            RptErrorCodes.WorkerCrashed,
            "The report worker process stopped unexpectedly.",
            $"Exit code: {exit}.{Environment.NewLine}{stderr}",
            inner);
    }

    private void OnStderr(object sender, DataReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Data))
        {
            return;
        }

        _logger.LogDebug("Report worker: {Line}", e.Data);
        lock (_stderr)
        {
            _stderr.Enqueue(e.Data);
            while (_stderr.Count > StderrLinesKept)
            {
                _stderr.Dequeue();
            }
        }
    }
}
