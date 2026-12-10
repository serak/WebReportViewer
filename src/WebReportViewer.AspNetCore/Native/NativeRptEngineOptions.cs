using System.Data.Common;
using System.Data.Odbc;

namespace WebReportViewer.Native;

/// <summary>Configures <see cref="NativeRptEngine"/> (<c>AddNativeRptEngine</c>).</summary>
public sealed class NativeRptEngineOptions
{
    /// <summary>
    /// Opens the connection a report queries. The default is ODBC with the data source name the
    /// report was saved with (<see cref="RptDatabaseLogon.Database"/>) and the logon from
    /// <c>RptViewerOptions.Connection</c>; see <see cref="DefaultConnection"/>. Set it to use
    /// another ADO.NET provider, or another way to find the server.
    /// </summary>
    public Func<RptDatabaseLogon, DbConnection> ConnectionFactory { get; set; } = DefaultConnection;

    /// <summary>
    /// Whether the connection takes positional "?" parameter markers (ODBC, OLE DB, IBM Db2)
    /// rather than named "@p0" ones. Null decides from the connection's type, which also gives
    /// Oracle its ":p0" markers.
    /// </summary>
    public bool? PositionalParameters { get; set; }

    /// <summary>
    /// Longest wait for the database to accept a connection. Drivers that ignore their own
    /// connect timeout are abandoned after this too.
    /// </summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Longest time one query may run.</summary>
    public TimeSpan CommandTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The default <see cref="ConnectionFactory"/>: an ODBC connection to the data source named
    /// <see cref="RptDatabaseLogon.Database"/>, with the user and password when given.
    /// </summary>
    public static DbConnection DefaultConnection(RptDatabaseLogon logon)
    {
        ArgumentNullException.ThrowIfNull(logon);
        var builder = new OdbcConnectionStringBuilder { Dsn = logon.Database ?? logon.Server ?? "" };
        if (logon.IntegratedSecurity != true)
        {
            if (logon.UserId is { Length: > 0 } user)
            {
                builder["UID"] = user;
            }

            if (logon.Password is { Length: > 0 } password)
            {
                builder["PWD"] = password;
            }
        }

        return new OdbcConnection(builder.ConnectionString);
    }
}

/// <summary>
/// Where a report's data lives: what the report stores, with the logon from
/// <c>RptViewerOptions.Connection</c> or <c>RptRequestContext.Connection</c> applied on top.
/// </summary>
public sealed class RptDatabaseLogon
{
    /// <summary>The full path of the report being rendered.</summary>
    public required string ReportPath { get; init; }

    /// <summary>The Crystal driver the report was designed with, for example "crdb_db2cli.dll" or "crdb_odbc.dll".</summary>
    public required string Driver { get; init; }

    /// <summary>The driver's display name, for example "DB2 Unicode" or "ODBC (RDO)".</summary>
    public string? DriverName { get; init; }

    /// <summary>The server or data source name.</summary>
    public string? Server { get; init; }

    /// <summary>The database, or for ODBC reports the data source name.</summary>
    public string? Database { get; init; }

    /// <summary>The user name.</summary>
    public string? UserId { get; init; }

    /// <summary>The password. Reports never store it, so it comes from the app's configuration.</summary>
    public string? Password { get; init; }

    /// <summary>Use the operating system account of the process instead of a user name and password.</summary>
    public bool? IntegratedSecurity { get; init; }
}
