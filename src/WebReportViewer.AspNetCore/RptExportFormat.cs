namespace WebReportViewer;

/// <summary>An output format a report can be exported to.</summary>
public sealed class RptExportFormat
{
    /// <summary>PDF, the format the viewer displays.</summary>
    public const string Pdf = "pdf";

    private static readonly Dictionary<string, RptExportFormat> Known = new RptExportFormat[]
    {
        new(Pdf, "PDF", ".pdf", "application/pdf"),
        new("xlsx", "Excel (.xlsx)", ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        new("xlsx-paged", "Excel, page layout (.xlsx)", ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        new("xls", "Excel 97-2003 (.xls)", ".xls", "application/vnd.ms-excel"),
        new("xls-data", "Excel 97-2003, data only (.xls)", ".xls", "application/vnd.ms-excel"),
        new("doc", "Word (.doc)", ".doc", "application/msword"),
        new("rtf", "Rich Text (.rtf)", ".rtf", "application/rtf"),
        new("rtf-editable", "Rich Text, editable (.rtf)", ".rtf", "application/rtf"),
        new("csv", "CSV (.csv)", ".csv", "text/csv"),
        new("tsv", "Tab-separated text (.txt)", ".txt", "text/tab-separated-values"),
        new("txt", "Text (.txt)", ".txt", "text/plain"),
        new("xml", "XML (.xml)", ".xml", "application/xml"),
        new("rpt", "Crystal Reports (.rpt)", ".rpt", "application/octet-stream"),
    }.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

    private RptExportFormat(string key, string label, string extension, string contentType)
    {
        Key = key;
        Label = label;
        Extension = extension;
        ContentType = contentType;
    }

    /// <summary>The key used in URLs and in <see cref="RptViewerOptions.ExportFormats"/>.</summary>
    public string Key { get; }

    /// <summary>The name shown in the viewer's export menu.</summary>
    public string Label { get; }

    /// <summary>The file extension, including the dot.</summary>
    public string Extension { get; }

    /// <summary>The MIME type.</summary>
    public string ContentType { get; }

    /// <summary>Every format the engine understands.</summary>
    public static IReadOnlyCollection<RptExportFormat> All => Known.Values;

    /// <summary>Looks up a format by key.</summary>
    public static bool TryGet(string? key, out RptExportFormat format)
    {
        if (key is not null && Known.TryGetValue(key, out RptExportFormat? found))
        {
            format = found;
            return true;
        }

        format = null!;
        return false;
    }
}
