using System.Collections;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Native;

/// <summary>
/// Runs a report's SQL commands against its database and joins the results into the one table
/// the renderer reads, as Crystal does with unlinked tables: every row of the first command
/// with every row of the others (in practice one-row lookups, such as a business date).
/// </summary>
internal static class NativeQuery
{
    /// <summary>The logon for a report: what it stores, overridden by the app's connection settings.</summary>
    public static RptDatabaseLogon Logon(string reportPath, RptDatabase database, RptConnection? connection) => new()
    {
        ReportPath = reportPath,
        Driver = database.Driver,
        DriverName = database.DriverName,
        Server = connection?.Server ?? database.Server,
        Database = connection?.Database ?? connection?.Server ?? database.Database,
        UserId = connection?.UserId ?? database.UserId,
        Password = connection?.Password,
        IntegratedSecurity = connection?.IntegratedSecurity,
    };

    /// <summary>
    /// The value each command parameter takes: the caller's when given, else the one the report
    /// saved, converted to the parameter's type.
    /// </summary>
    /// <exception cref="RptEngineException">A value is missing or cannot be read as its type.</exception>
    public static Dictionary<string, object?> CommandValues(RptDatabase database, RptDefinition definition, IReadOnlyDictionary<string, object?> supplied)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (RptCommandParameter parameter in database.Tables.SelectMany(t => t.Parameters))
        {
            if (values.ContainsKey(parameter.Name))
            {
                continue;
            }

            object? value = Find(supplied, parameter.Name)
                ?? definition.Parameters.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (value is null)
            {
                missing.Add(parameter.Name);
                continue;
            }

            values[parameter.Name] = Convert(value, parameter);
        }

        if (missing.Count > 0)
        {
            throw new RptEngineException(RptErrorCodes.MissingParameters, $"Missing values for: {string.Join(", ", missing)}.");
        }

        return values;
    }

    /// <summary>
    /// True when the caller asks for a command parameter value other than the one the report
    /// saved its data with: the saved rows would then be the wrong ones.
    /// </summary>
    public static bool ParametersChanged(RptDatabase database, RptDefinition definition, IReadOnlyDictionary<string, object?> supplied)
    {
        foreach (RptCommandParameter parameter in database.Tables.SelectMany(t => t.Parameters))
        {
            if (Find(supplied, parameter.Name) is not { } value)
            {
                continue;
            }

            object? saved = definition.Parameters.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (saved is null || !Same(Convert(value, parameter), Convert(saved, parameter)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Runs every command (and reads every table) and joins the results.</summary>
    /// <exception cref="RptEngineException">The report cannot be queried, the logon fails, or a query fails.</exception>
    public static async Task<DataTable> RunAsync(
        RptDatabase database,
        RptDatabaseLogon logon,
        IReadOnlyDictionary<string, object?> values,
        NativeRptEngineOptions options,
        CancellationToken cancellationToken)
    {
        if (database.HasUnreadLinks)
        {
            throw new RptEngineException(
                RptErrorCodes.DataSourceError,
                "The report links its tables or commands in a way the native renderer cannot read; supply the data with SetDataSource.");
        }

        DbConnection connection;
        try
        {
            connection = options.ConnectionFactory(logon);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or EntryPointNotFoundException)
        {
            throw new RptEngineException(
                RptErrorCodes.DataSourceError,
                "ODBC is not available on this machine. On Linux and macOS install unixODBC and the database's ODBC driver, or set NativeRptEngineOptions.ConnectionFactory to another provider.",
                ex.Message,
                ex);
        }

        try
        {
            await OpenAsync(connection, options.ConnectTimeout, cancellationToken);
        }
        catch (TimeoutException ex)
        {
            throw new RptEngineException(
                RptErrorCodes.LogonFailed,
                $"Could not connect to the report's database '{logon.Database ?? logon.Server}' through {Through(connection)}: no answer within {options.ConnectTimeout.TotalSeconds:0} seconds.",
                ex.Message,
                ex);
        }
        catch (Exception caught) when (Unwrap(caught) is DbException or InvalidOperationException or ArgumentException)
        {
            Exception ex = Unwrap(caught);
            await connection.DisposeAsync();
            throw new RptEngineException(
                RptErrorCodes.LogonFailed,
                $"Could not connect to the report's database '{logon.Database ?? logon.Server}' through {Through(connection)}.",
                ex.Message,
                ex);
        }

        await using (connection)
        {

            // "?" for ODBC, OLE DB and IBM Db2; ":p0" for Oracle; "@p0" for the others.
            string prefix = options.PositionalParameters switch
            {
                true => "?",
                false => "@",
                null => MarkerPrefix(connection),
            };
            var results = new List<(string Alias, DataTable Data)>();
            foreach (RptDatabaseTable table in database.Tables)
            {
                string sql = table.CommandText ?? TableQuery(database, table);
                results.Add((table.Alias, await QueryAsync(connection, table, sql, values, prefix, options.CommandTimeout, cancellationToken)));
            }

            return NativeJoin.Join(results, database.Links);
        }
    }

    /// <summary>
    /// The error a provider reports. IBM's Db2 provider runs its async calls synchronously and
    /// throws the database error wrapped in an <see cref="AggregateException"/>.
    /// </summary>
    private static Exception Unwrap(Exception ex) =>
        ex is AggregateException { InnerExceptions.Count: 1 } aggregate ? Unwrap(aggregate.InnerExceptions[0]) : ex;

    /// <summary>
    /// The provider a connection belongs to, for messages: "ODBC", or the connection's type
    /// ("DB2Connection", "NpgsqlConnection").
    /// </summary>
    private static string Through(DbConnection connection) =>
        connection is System.Data.Odbc.OdbcConnection ? "ODBC" : connection.GetType().Name;

    /// <summary>
    /// Opens a connection, giving up after <paramref name="timeout"/>. Some drivers (IBM Db2,
    /// ODBC) open synchronously and ignore the cancellation token, and wait for the network for
    /// minutes when the server does not answer, so the open runs on a pool thread. A connection
    /// that times out is disposed once its open returns.
    /// </summary>
    /// <exception cref="TimeoutException">The server did not answer in time.</exception>
    internal static async Task OpenAsync(DbConnection connection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Task open = Task.Run(() => connection.OpenAsync(cancellationToken), CancellationToken.None);
        try
        {
            await open.WaitAsync(timeout, cancellationToken);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !open.IsCompleted)
        {
            _ = open.ContinueWith(
                t =>
                {
                    _ = t.Exception; // observed: the caller has already been told
                    connection.Dispose();
                },
                TaskScheduler.Default);
            throw;
        }
    }

    /// <summary>
    /// The query for a report that reads a database table directly: its columns, from the table
    /// named as the report stores it, quoted the way the report's driver quotes names.
    /// </summary>
    /// <remarks>
    /// Crystal adds the record selection formula as a WHERE clause; that formula is not decoded
    /// yet, so every row of the table is read.
    /// </remarks>
    internal static string TableQuery(RptDatabase database, RptDatabaseTable table)
    {
        string Quote(string name) =>
            database.QuotePrefix + name.Replace(database.QuoteSuffix, database.QuoteSuffix + database.QuoteSuffix, StringComparison.Ordinal) + database.QuoteSuffix;

        string from = table.TableName is { Length: > 0 } tableName
            ? string.Join('.', table.Qualifiers.Where(q => q.Length > 0).Append(tableName).Select(Quote))
            : table.Name;
        string columns = table.Columns.Count > 0 ? string.Join(", ", table.Columns.Select(Quote)) : "*";
        return $"select {columns} from {from}";
    }

    private static async Task<DataTable> QueryAsync(
        DbConnection connection,
        RptDatabaseTable table,
        string sql,
        IReadOnlyDictionary<string, object?> values,
        string prefix,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        RptCommandText.Bound bound;
        try
        {
            bound = RptCommandText.Bind(sql, values, n => prefix == "?" ? "?" : prefix + "p" + n.ToString(CultureInfo.InvariantCulture));
        }
        catch (KeyNotFoundException ex)
        {
            throw new RptEngineException(RptErrorCodes.MissingParameters, ex.Message, null, ex);
        }

        await using DbCommand command = connection.CreateCommand();
        command.CommandText = bound.Sql;
        command.CommandTimeout = (int)Math.Clamp(timeout.TotalSeconds, 0, int.MaxValue);
        for (int i = 0; i < bound.Values.Count; i++)
        {
            DbParameter parameter = command.CreateParameter();
            // Oracle names its parameters without the colon; SQL Server and the others with the @.
            parameter.ParameterName = (prefix == "@" ? "@p" : "p") + i.ToString(CultureInfo.InvariantCulture);
            object? value = bound.Values[i];
            parameter.Value = value ?? DBNull.Value;
            if (value is DateTime date && date == date.Date)
            {
                parameter.DbType = DbType.Date;
            }

            command.Parameters.Add(parameter);
        }

        try
        {
            await using DbDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            var result = new DataTable(table.Alias);
            var columns = new DataColumn?[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string name = reader.GetName(i);
                columns[i] = result.Columns.Contains(name) ? null : result.Columns.Add(name, reader.GetFieldType(i));
            }

            object[] row = new object[reader.FieldCount];
            while (await reader.ReadAsync(cancellationToken))
            {
                reader.GetValues(row);
                DataRow added = result.NewRow();
                for (int i = 0; i < columns.Length; i++)
                {
                    if (columns[i] is { } column)
                    {
                        added[column] = row[i];
                    }
                }

                result.Rows.Add(added);
            }

            return result;
        }
        catch (Exception caught) when (Unwrap(caught) is DbException ex)
        {
            throw new RptEngineException(
                RptErrorCodes.DataSourceError,
                table.CommandText is null ? $"Reading the report's table '{table.Name}' failed." : $"The report's command '{table.Alias}' failed.",
                ex.Message,
                ex);
        }
    }

    /// <summary>Every row of <paramref name="left"/> with every row of <paramref name="right"/>; columns already present are kept from the left.</summary>
    internal static DataTable CrossJoin(DataTable left, DataTable right)
    {
        DataTable joined = left.Clone();
        var added = new List<(DataColumn From, DataColumn To)>();
        foreach (DataColumn column in right.Columns)
        {
            if (!joined.Columns.Contains(column.ColumnName))
            {
                added.Add((column, joined.Columns.Add(column.ColumnName, column.DataType)));
            }
        }

        foreach (DataRow leftRow in left.Rows)
        {
            foreach (DataRow rightRow in right.Rows)
            {
                DataRow row = joined.NewRow();
                row.ItemArray = leftRow.ItemArray.Concat(Enumerable.Repeat<object?>(null, added.Count)).ToArray();
                foreach ((DataColumn from, DataColumn to) in added)
                {
                    row[to] = rightRow[from];
                }

                joined.Rows.Add(row);
            }
        }

        return joined;
    }

    /// <summary>ODBC, OLE DB and IBM's Db2 provider take "?"; Oracle takes ":name"; the others "@name".</summary>
    internal static string MarkerPrefix(DbConnection connection)
    {
        string type = connection.GetType().Name;
        return type.Contains("Odbc", StringComparison.OrdinalIgnoreCase)
            || type.Contains("OleDb", StringComparison.OrdinalIgnoreCase)
            || type.Contains("DB2", StringComparison.OrdinalIgnoreCase)
            ? "?"
            : type.Contains("Oracle", StringComparison.OrdinalIgnoreCase) ? ":" : "@";
    }

    private static object? Find(IReadOnlyDictionary<string, object?> supplied, string name)
    {
        foreach ((string key, object? value) in supplied)
        {
            if (string.Equals(key.TrimStart('?'), name, StringComparison.OrdinalIgnoreCase))
            {
                return value is JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } ? null : value;
            }
        }

        return null;
    }

    /// <summary>Converts a value (from the browser as JSON, from server code, or saved) to the parameter's type.</summary>
    internal static object? Convert(object? value, RptCommandParameter parameter)
    {
        try
        {
            return value switch
            {
                null => null,
                RptRange => throw new RptEngineException(RptErrorCodes.InvalidParameter, $"Parameter '{parameter.Name}' is used in a SQL command and takes single values, not a range."),
                JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(item => Convert(item, parameter)).ToList(),
                JsonElement { ValueKind: JsonValueKind.True } => Scalar(true, parameter.ValueType),
                JsonElement { ValueKind: JsonValueKind.False } => Scalar(false, parameter.ValueType),
                JsonElement { ValueKind: JsonValueKind.Number } number => Scalar(number.GetRawText(), parameter.ValueType),
                JsonElement json => Scalar(json.ValueKind == JsonValueKind.String ? json.GetString() : json.GetRawText(), parameter.ValueType),
                string text => Scalar(text, parameter.ValueType),
                IEnumerable list => list.Cast<object?>().Select(item => Convert(item, parameter)).ToList(),
                _ => Scalar(value, parameter.ValueType),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            throw new RptEngineException(RptErrorCodes.InvalidParameter, $"Parameter '{parameter.Name}' has a value that is not a valid {TypeName(parameter.ValueType)}.", ex.Message, ex);
        }
    }

    /// <summary>
    /// One value as the type the command expects. Text stays text, so a code such as "0041"
    /// keeps its zeros; numbers become decimal, dates DateTime.
    /// </summary>
    private static object? Scalar(object? value, int valueType)
    {
        CultureInfo invariant = CultureInfo.InvariantCulture;
        return valueType switch
        {
            6 or 7 or (>= 0 and <= 5) => value switch
            {
                string text => decimal.Parse(text, NumberStyles.Float, invariant),
                bool flag => flag ? 1m : 0m,
                _ => System.Convert.ToDecimal(value, invariant),
            },
            8 => value switch
            {
                string text => bool.Parse(text),
                _ => System.Convert.ToBoolean(value, invariant),
            },
            9 => Moment(value).Date,
            15 => Moment(value),
            10 => value switch
            {
                string text => TimeSpan.Parse(text, invariant),
                TimeOnly time => time.ToTimeSpan(),
                DateTime moment => moment.TimeOfDay,
                _ => value,
            },
            _ => value switch
            {
                string text => text,
                DateTime moment => moment.ToString("yyyy-MM-dd HH:mm:ss", invariant),
                IFormattable formattable => formattable.ToString(null, invariant),
                _ => value?.ToString(),
            },
        };
    }

    private static DateTime Moment(object? value) => value switch
    {
        string text => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces),
        DateTimeOffset offset => offset.DateTime,
        DateOnly date => date.ToDateTime(TimeOnly.MinValue),
        _ => System.Convert.ToDateTime(value, CultureInfo.InvariantCulture),
    };

    private static bool Same(object? a, object? b) => (a, b) switch
    {
        (IList x, IList y) => x.Count == y.Count && x.Cast<object?>().Zip(y.Cast<object?>()).All(p => Same(p.First, p.Second)),
        (string x, string y) => string.Equals(x.Trim(), y.Trim(), StringComparison.Ordinal),
        _ => Equals(a, b),
    };

    private static string TypeName(int valueType) => valueType switch
    {
        6 or 7 or (>= 0 and <= 5) => "number",
        8 => "true/false value",
        9 => "date",
        10 => "time",
        15 => "date and time",
        _ => "value",
    };
}
