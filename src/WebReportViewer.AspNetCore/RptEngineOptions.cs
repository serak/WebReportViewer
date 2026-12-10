namespace WebReportViewer;

/// <summary>Which worker build to start. It must match the installed SAP Crystal Reports runtime.</summary>
public enum RptWorkerBitness
{
    /// <summary>Use the bitness of the installed runtime, preferring 64-bit.</summary>
    Auto,

    /// <summary>Use the 64-bit worker (needs the 64-bit runtime).</summary>
    X64,

    /// <summary>Use the 32-bit worker (needs the 32-bit runtime).</summary>
    X86,
}

/// <summary>
/// Configures how reports are rendered: by a worker process on this machine (Windows only), or by
/// a remote render node when <see cref="RemoteUrl"/> is set.
/// </summary>
public sealed class RptEngineOptions
{
    /// <summary>
    /// Base URL of a render node (an app that calls <c>MapRptEngineHost</c>), for example
    /// <c>https://reports-win01:5080/rpt-engine/</c>. Required when the site does not run on Windows.
    /// </summary>
    public Uri? RemoteUrl { get; set; }

    /// <summary>The API key the render node expects.</summary>
    public string? RemoteApiKey { get; set; }

    /// <summary>Folder that contains <c>x64\RptWorker.exe</c> and <c>x86\RptWorker.exe</c>. Defaults to "rptworker" next to the application.</summary>
    public string? WorkerDirectory { get; set; }

    /// <summary>Which worker build to start.</summary>
    public RptWorkerBitness WorkerBitness { get; set; } = RptWorkerBitness.Auto;

    /// <summary>How many reports may render at the same time. Each uses one worker process.</summary>
    public int MaxWorkers { get; set; } = 2;

    /// <summary>A worker process is replaced after this many reports, which keeps engine leaks in check.</summary>
    public int RecycleAfter { get; set; } = 50;

    /// <summary>Rendering one report may take this long before it is aborted.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>An unused worker process is shut down after this long.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);
}
