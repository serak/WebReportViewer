namespace WebReportViewer;

/// <summary>Configures a render node: a Windows app that renders reports for sites on other machines.</summary>
public sealed class RptEngineHostOptions
{
    /// <summary>
    /// The secret that callers must send. Required: the node accepts report files and database
    /// credentials, so it must never be reachable without one.
    /// </summary>
    public string? ApiKey { get; set; }
}
