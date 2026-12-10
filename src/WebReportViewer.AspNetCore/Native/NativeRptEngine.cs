using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Native;

/// <summary>
/// Renders reports with the native .rpt parser instead of the SAP Crystal Reports engine:
/// no worker process, no Windows requirement. It reads the report definition with
/// <see cref="RptDefinition"/>, takes rows from the caller's DataSet, from the report's own SQL
/// commands run against its database, or from the data saved with the report, and lays out
/// every page with <see cref="RptPdfRenderer"/>.
/// </summary>
/// <remarks>
/// The report's commands run when the viewer asks for fresh data, when the report saved no
/// rows, or when a command parameter differs from the value the rows were saved with; the
/// connection comes from <see cref="NativeRptEngineOptions.ConnectionFactory"/>. Reports that
/// read database tables directly, rather than through commands, are not queried yet.
/// Exports PDF only. Not every Crystal feature is drawn yet: conditional (formula-driven)
/// formatting, charts, cross-tabs and subreports among them. docs/format/12-known-gaps.md
/// lists what is missing.
/// </remarks>
public sealed class NativeRptEngine : IRptEngine
{
    private readonly NativeRptEngineOptions _options;

    /// <summary>Creates the engine with the default options (ODBC connections).</summary>
    public NativeRptEngine()
        : this(new NativeRptEngineOptions())
    {
    }

    /// <summary>Creates the engine.</summary>
    public NativeRptEngine(NativeRptEngineOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public Task<RptEngineStatus> GetStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RptEngineStatus
        {
            Available = true,
            Mode = "native",
            Message = "The native .rpt renderer: PDF from the report definition, with data from its SQL commands, the caller, or the rows saved with it.",
        });

    /// <inheritdoc />
    public Task<RptReportInfo> GetReportInfoAsync(string reportPath, CancellationToken cancellationToken = default)
    {
        RptDefinition definition = Read(reportPath);
        RptDatabase? database = ReadDatabase(reportPath);
        return Task.FromResult(new RptReportInfo
        {
            Title = Path.GetFileNameWithoutExtension(reportPath),
            HasSavedData = HasSavedRows(reportPath),
            Parameters = definition.Parameters.Select(p => new RptParameterInfo
            {
                Key = p.Name,
                Name = p.Name,
                Prompt = p.Prompt,
                // A command parameter declares its type; the others are guessed from the saved value.
                Type = database?.Tables.SelectMany(t => t.Parameters)
                    .FirstOrDefault(c => string.Equals(c.Name, p.Name, StringComparison.OrdinalIgnoreCase))?.ValueType switch
                {
                    9 or 15 => "date",
                    >= 0 and <= 7 => "number",
                    8 => "boolean",
                    11 => "string",
                    _ => p.Value switch
                    {
                        DateTime => "date",
                        int or long or double or decimal => "number",
                        _ => "string",
                    },
                },
                // The saved value is current, as in Crystal: the viewer offers it instead of asking.
                HasCurrentValue = p.Value is not null,
                CurrentValues = p.Value is null ? [] : [new RptParameterValue { Value = p.Value }],
            }).ToList(),
        });
    }

    /// <inheritdoc />
    public async Task ExportAsync(RptExportRequest request, string outputPath, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(request.Format, RptExportFormat.Pdf, StringComparison.OrdinalIgnoreCase))
        {
            throw new RptEngineException(
                RptErrorCodes.UnsupportedFormat,
                $"The native renderer produces PDF only; '{request.Format}' is not supported yet.");
        }

        RptDefinition definition = Read(request.ReportPath);
        DataTable? supplied = ReadData(request.DataSources);
        (DataTable? data, bool saved) = supplied is not null ? (supplied, false) : await ReadOwnDataAsync(request, definition, cancellationToken);

        await File.WriteAllBytesAsync(outputPath, RptPdfRenderer.RenderPages(definition, new RptRenderOptions
        {
            Data = data,
            Parameters = request.Parameters,

            // Crystal selected the saved rows when it saved them; queried rows still need it.
            DataIsSelected = saved,
        }), cancellationToken);
    }

    /// <summary>
    /// The report's own data: the rows it saved, or a fresh query when the caller asks for one,
    /// there are no saved rows, or the saved rows were made with other command parameters.
    /// Saved is true for the saved rows.
    /// </summary>
    private async Task<(DataTable? Data, bool Saved)> ReadOwnDataAsync(RptExportRequest request, RptDefinition definition, CancellationToken cancellationToken)
    {
        DataTable? saved = request.Refresh ? null : SavedDataReader.ReadTable(request.ReportPath, definition);
        RptDatabase? database;
        try
        {
            database = RptDatabase.Read(request.ReportPath);
        }
        catch (InvalidDataException ex) when (saved is not { Rows.Count: > 0 })
        {
            // Fresh rows were asked for (or there are none saved) and there is no way to get them.
            throw new RptEngineException(
                RptErrorCodes.DataSourceError,
                "The report's database description (QESession) has a layout the native renderer cannot read yet, so it cannot query the database.",
                ex.Message,
                ex);
        }
        catch (InvalidDataException)
        {
            return (saved, true);
        }

        if (database is not { Tables.Count: > 0 })
        {
            if (request.Refresh)
            {
                throw new RptEngineException(
                    RptErrorCodes.DataSourceError,
                    "The report keeps its database description in an older format the native renderer cannot read yet, so it cannot query the database.");
            }

            return (saved, true);
        }

        if (saved is { Rows.Count: > 0 } && !NativeQuery.ParametersChanged(database, definition, request.Parameters))
        {
            return (saved, true);
        }

        Dictionary<string, object?> values = NativeQuery.CommandValues(database, definition, request.Parameters);
        RptDatabaseLogon logon = NativeQuery.Logon(request.ReportPath, database, request.Connection);
        return (await NativeQuery.RunAsync(database, logon, values, _options, cancellationToken), false);
    }

    /// <summary>Whether the report file holds saved rows.</summary>
    private static bool HasSavedRows(string reportPath)
    {
        try
        {
            using CompoundFile file = CompoundFile.Open(reportPath);
            return file.Find("SavedRecordsStream") is { Size: > 0 };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The report's database description for showing parameters, or null when it has none the engine can read.</summary>
    private static RptDatabase? ReadDatabase(string reportPath)
    {
        try
        {
            return RptDatabase.Read(reportPath);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Reads the definition, mapping file and format errors to engine error codes.</summary>
    private static RptDefinition Read(string reportPath)
    {
        try
        {
            return RptDefinition.Read(reportPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new RptEngineException(RptErrorCodes.ReportNotFound, "Report file not found.", reportPath, ex);
        }
        catch (IOException ex)
        {
            throw new RptEngineException(
                RptErrorCodes.LoadFailed,
                "The report file is in use by another program (for example the Crystal Reports designer) or could not be read. Close it and try again.",
                ex.Message,
                ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException)
        {
            throw new RptEngineException(RptErrorCodes.LoadFailed, "The report file could not be read.", ex.Message, ex);
        }
    }

    /// <summary>Uses the first table of the first DataSet the caller supplied, if any.</summary>
    private static DataTable? ReadData(IReadOnlyList<RptDataSourceFile> dataSources)
    {
        RptDataSourceFile? source = dataSources.FirstOrDefault(d => d.Subreport is null) ?? dataSources.FirstOrDefault();
        if (source is null)
        {
            return null;
        }

        var data = new DataSet();
        data.ReadXml(source.XmlPath, XmlReadMode.ReadSchema);
        DataTable? withRows = data.Tables.Cast<DataTable>().FirstOrDefault(t => t.Rows.Count > 0);
        return withRows ?? (data.Tables.Count > 0 ? data.Tables[0] : null);
    }
}
