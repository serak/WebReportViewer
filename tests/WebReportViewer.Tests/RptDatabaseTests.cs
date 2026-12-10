using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using WebReportViewer.Native;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptDatabaseTests
{
    // ---- Reading the QE session ----

    [Fact]
    public void Parse_ReadsDriverLogonCommandsAndParameters()
    {
        RptDatabase database = RptDatabase.Parse(Session(
            properties: [("Database", "SALESDB"), ("User ID", "report")],
            tables: [("Command", ["ACCOUNTID", "BALANCE"], [("branchCode", "Enter branch code:", 11)], "select * from t where b = {?branchCode}"),
                     ("Command_1", ["BUSINESSDATE"], [], "select BUSINESSDATE from today")]));

        Assert.Equal("crdb_db2cli.dll", database.Driver);
        Assert.Equal("DB2 Unicode", database.DriverName);
        Assert.Equal("SALESDB", database.Server);
        Assert.Equal("SALESDB", database.Database);
        Assert.Equal("report", database.UserId);
        Assert.False(database.HasLinks);
        Assert.False(database.IsOdbc);

        Assert.Equal(2, database.Tables.Count);
        RptDatabaseTable command = database.Tables[0];
        Assert.Equal("Command", command.Alias);
        Assert.Equal(["ACCOUNTID", "BALANCE"], command.Columns);
        Assert.Equal("select * from t where b = {?branchCode}", command.CommandText);
        RptCommandParameter parameter = Assert.Single(command.Parameters);
        Assert.Equal("branchCode", parameter.Name);
        Assert.Equal("Enter branch code:", parameter.Prompt);
        Assert.Equal(11, parameter.ValueType);
        Assert.Equal("Command_1", database.Tables[1].Alias);
    }

    [Fact]
    public void Parse_ReadsADatabaseTable()
    {
        RptDatabase database = RptDatabase.Parse(Session([("User ID", "report")], [("PARTY.PTTB_COUNTRY", ["CODE", "NAME"], [], "")]));

        RptDatabaseTable table = Assert.Single(database.Tables);
        Assert.Equal("PTTB_COUNTRY", table.Alias);
        Assert.Equal("PARTY.PTTB_COUNTRY", table.Name);
        Assert.Equal(["PARTY"], table.Qualifiers);
        Assert.Equal("PTTB_COUNTRY", table.TableName);
        Assert.Null(table.CommandText);
        Assert.Equal(["CODE", "NAME"], table.Columns);
    }

    [Fact]
    public void Parse_NoticesLinksItCannotRead()
    {
        RptDatabase database = RptDatabase.Parse(Session([], [("Command", ["A"], [], "select 1 as A")], tail: [0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0]));

        Assert.True(database.HasLinks);
        Assert.True(database.HasUnreadLinks);
        Assert.Empty(database.Links);
    }

    [Fact]
    public void Parse_ReadsLinksAndFoldsACompoundKey()
    {
        // Columns are numbered from 100 in order: Command.BRANCH 100, Command.KIND 101,
        // Command_1.CODE 102, Command_1.KIND 103. Link records: id, source, target, comparison
        // (4 equal), join (2 left outer), enforced.
        RptDatabase database = RptDatabase.Parse(Session(
            [],
            [("Command", ["BRANCH", "KIND"], [], "select 1"), ("Command_1", ["CODE", "KIND"], [], "select 2")],
            links: [(7, 100, 102, 4, 2), (8, 101, 103, 4, 2)]));

        RptTableLink link = Assert.Single(database.Links);
        Assert.Equal("Command", link.SourceAlias);
        Assert.Equal("Command_1", link.TargetAlias);
        Assert.Equal(["BRANCH", "KIND"], link.SourceFields);
        Assert.Equal(["CODE", "KIND"], link.TargetFields);
        Assert.Equal(RptJoinKind.LeftOuter, link.Join);
        Assert.Equal(RptLinkComparison.Equal, link.Comparison);
        Assert.True(database.HasLinks);
        Assert.False(database.HasUnreadLinks);
    }

    // ---- Joining linked tables ----

    private static DataTable Rows(string[] columns, params object?[][] rows)
    {
        var table = new DataTable();
        foreach (string column in columns)
        {
            table.Columns.Add(column, typeof(object));
        }

        foreach (object?[] row in rows)
        {
            table.Rows.Add(row);
        }

        return table;
    }

    private static readonly DataTable Accounts = Rows(["ID", "BRANCH", "NAME"], [1, "A   ", "one"], [2, "B", "two"], [3, "C", "three"], [4, null, "four"]);
    private static readonly DataTable Branches = Rows(["CODE", "NAME"], ["A", "Alpha"], ["B", "Beta"], ["B", "Beta again"], ["D", "Delta"]);

    private static RptTableLink Link(RptJoinKind join) => new()
    {
        SourceAlias = "Command", TargetAlias = "Command_1", SourceFields = ["BRANCH"], TargetFields = ["CODE"], Join = join,
    };

    [Fact]
    public void Join_KeepsEverySourceRowInALeftOuterJoin()
    {
        DataTable joined = NativeJoin.Join([("Command", Accounts), ("Command_1", Branches)], [Link(RptJoinKind.LeftOuter)]);

        // Text ignores trailing blanks (CHAR padding); a null key matches nothing.
        Assert.Equal([1, 2, 2, 3, 4], joined.Rows.Cast<DataRow>().Select(r => (int)r["ID"]));
        Assert.Equal(["Alpha", "Beta", "Beta again", null, null], joined.Rows.Cast<DataRow>().Select(r => r["Command_1.NAME"] as string));
        Assert.Equal("one", joined.Rows[0]["NAME"]);
    }

    [Theory]
    [InlineData(RptJoinKind.Inner, new[] { "A", "B", "B" })]
    [InlineData(RptJoinKind.RightOuter, new[] { "A", "B", "B", "D" })]
    [InlineData(RptJoinKind.FullOuter, new[] { "A", "B", "B", "C", "-", "D" })]
    public void Join_KeepsTheRowsItsKindSays(RptJoinKind kind, string[] codes)
    {
        DataTable joined = NativeJoin.Join([("Command", Accounts), ("Command_1", Branches)], [Link(kind)]);

        Assert.Equal(codes, joined.Rows.Cast<DataRow>().Select(r => r["CODE"] as string ?? (r["BRANCH"] as string)?.TrimEnd() ?? "-"));
    }

    [Fact]
    public void Join_FollowsALinkThatPointsAtTheFirstTable()
    {
        RptTableLink backwards = new()
        {
            SourceAlias = "Command_1", TargetAlias = "Command", SourceFields = ["CODE"], TargetFields = ["BRANCH"], Join = RptJoinKind.RightOuter,
        };

        DataTable joined = NativeJoin.Join([("Command", Accounts), ("Command_1", Branches)], [backwards]);

        // A right outer join from Command_1 keeps every Command row.
        Assert.Equal([1, 2, 2, 3, 4], joined.Rows.Cast<DataRow>().Select(r => (int)r["ID"]));
    }

    [Fact]
    public void Join_RefusesALinkThatDoesNotCompareForEquality()
    {
        RptTableLink less = Link(RptJoinKind.Inner) with { Comparison = RptLinkComparison.LessThan };

        var ex = Assert.Throws<RptEngineException>(() => NativeJoin.Join([("Command", Accounts), ("Command_1", Branches)], [less]));

        Assert.Equal(RptErrorCodes.DataSourceError, ex.Code);
    }

    [Fact]
    public void Parse_RejectsTruncatedSession()
    {
        byte[] session = Session([], [("Command", ["A"], [], "select 1 as A")]);

        Assert.Throws<InvalidDataException>(() => RptDatabase.Parse(session.AsSpan(0, session.Length / 2)));
    }

    // ---- Binding command text ----

    private static readonly Func<int, string> Positional = _ => "?";

    [Fact]
    public void Bind_WritesNumbersIntoTheText()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where amount > {?min} fetch first {?count} rows only",
            new Dictionary<string, object?> { ["min"] = 1041.5m, ["COUNT"] = 10 },
            Positional);

        Assert.Equal("select * from a where amount > 1041.5 fetch first 10 rows only", bound.Sql);
        Assert.Empty(bound.Values);
    }

    [Fact]
    public void Bind_QuotesTextOutsideQuotes()
    {
        // A text parameter compares as text, zeros and all, as Crystal's server runs it: bare,
        // Db2 turns every code into a number and fails on one with a letter (SQL0420N).
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where right(code,4)={?branch}",
            new Dictionary<string, object?> { ["branch"] = "00001001" },
            Positional);

        Assert.Equal("select * from a where right(code,4)='00001001'", bound.Sql);
        Assert.Empty(bound.Values);
    }

    [Fact]
    public void Bind_PutsSignedNumbersInParentheses()
    {
        RptCommandText.Bound bound = RptCommandText.Bind("select x-{?n} from a", new Dictionary<string, object?> { ["n"] = -5m }, Positional);

        Assert.Equal("select x-(-5) from a", bound.Sql);
    }

    [Fact]
    public void Bind_KeepsQuotesInTextInsideItsLiteral()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where name = {?name}",
            new Dictionary<string, object?> { ["name"] = "x' or '1'='1" },
            Positional);

        Assert.Equal("select * from a where name = 'x'' or ''1''=''1'", bound.Sql);
        Assert.Empty(bound.Values);
    }

    [Fact]
    public void Bind_PassesTextWithABackslashAsAParameter()
    {
        // Some databases read a backslash in a literal as an escape: such text is never written in.
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where name = {?name}",
            new Dictionary<string, object?> { ["name"] = "x\\' or 1=1 --" },
            Positional);

        Assert.Equal("select * from a where name = ?", bound.Sql);
        Assert.Equal(["x\\' or 1=1 --"], bound.Values);
    }

    [Fact]
    public void Bind_ReplacesAQuotedPlaceholderWithAMarker()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where name = '{?name}' and kind = 'it''s'",
            new Dictionary<string, object?> { ["name"] = "O'Brien" },
            Positional);

        Assert.Equal("select * from a where name = ? and kind = 'it''s'", bound.Sql);
        Assert.Equal(["O'Brien"], bound.Values);
    }

    [Fact]
    public void Bind_JoinsAPlaceholderInsideALongerLiteral()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where name like '%{?name}%'",
            new Dictionary<string, object?> { ["name"] = "smith" },
            n => "@p" + n);

        Assert.Equal("select * from a where name like '%' || @p0 || '%'", bound.Sql);
        Assert.Equal(["smith"], bound.Values);
    }

    [Fact]
    public void Bind_ExpandsAListIntoMarkers()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select * from a where code in {?codes} and id in {?ids}",
            new Dictionary<string, object?> { ["codes"] = new List<object?> { "A", "B" }, ["ids"] = new[] { 1, 2 } },
            Positional);

        Assert.Equal("select * from a where code in ('A', 'B') and id in (1, 2)", bound.Sql);
        Assert.Empty(bound.Values);
    }

    [Fact]
    public void Bind_LeavesCommentsAlone()
    {
        RptCommandText.Bound bound = RptCommandText.Bind(
            "select 1 -- not {?used}\nfrom a /* nor {?this} */ where b = {?b}",
            new Dictionary<string, object?> { ["b"] = "x" },
            Positional);

        Assert.Equal("select 1 -- not {?used}\nfrom a /* nor {?this} */ where b = 'x'", bound.Sql);
    }

    [Fact]
    public void Bind_RefusesAnUnknownParameter()
    {
        Assert.Throws<KeyNotFoundException>(() => RptCommandText.Bind("select {?missing}", new Dictionary<string, object?>(), Positional));
    }

    [Fact]
    public void ParameterNames_ListsEachOnce()
    {
        Assert.Equal(["a", "b"], RptCommandText.ParameterNames("select {?a}, {?b}, {?A}"));
    }

    // ---- Running commands ----

    private static RptDatabase Database(params RptDatabaseTable[] tables) => new()
    {
        Driver = "crdb_odbc.dll",
        Server = "TEST",
        Tables = tables,
    };

    private static NativeRptEngineOptions Sqlite() => new()
    {
        ConnectionFactory = _ => new SqliteConnection("Data Source=:memory:"),
    };

    private static RptDatabaseLogon Logon => new() { ReportPath = "test.rpt", Driver = "crdb_odbc.dll", Database = "TEST" };

    [Fact]
    public async Task Run_QueriesEveryCommandAndJoinsThem()
    {
        RptDatabase database = Database(
            new RptDatabaseTable
            {
                Alias = "Command",
                Name = "Command",
                CommandText = "select * from (select '1041' as BRANCH, 10.5 as AMOUNT union all select '1041', 20 union all select '2000', 30) where BRANCH = {?branch} order by AMOUNT",
                Parameters = [new RptCommandParameter { Name = "branch", ValueType = 11 }],
            },
            new RptDatabaseTable { Alias = "Command_1", Name = "Command_1", CommandText = "select '2026-12-08' as BUSINESSDATE, 'x' as AMOUNT" });

        DataTable data = await NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?> { ["branch"] = "'1041'" }, Sqlite(), CancellationToken.None);

        // The quoted value is text, so it was bound: it matches nothing and runs no SQL of its own.
        Assert.Empty(data.Rows);

        data = await NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?> { ["branch"] = "AB" }, Sqlite(), CancellationToken.None);
        Assert.Empty(data.Rows);

        // A plain number is written into the text: '1041' = 1041 is false in SQLite, so bind text explicitly.
        database = database with
        {
            Tables = [database.Tables[0] with { CommandText = database.Tables[0].CommandText!.Replace("{?branch}", "'{?branch}'") }, database.Tables[1]],
        };
        data = await NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?> { ["branch"] = "1041" }, Sqlite(), CancellationToken.None);

        // A second AMOUNT keeps its table's name, so {Command_1.AMOUNT} can still read it.
        Assert.Equal(["BRANCH", "AMOUNT", "BUSINESSDATE", "Command_1.AMOUNT"], data.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal("x", data.Rows[0]["Command_1.AMOUNT"]);
        Assert.Equal(2, data.Rows.Count);
        Assert.Equal(10.5, Convert.ToDouble(data.Rows[0]["AMOUNT"]));
        Assert.Equal("2026-12-08", data.Rows[1]["BUSINESSDATE"]);
    }

    [Fact]
    public async Task Run_BindsTextAsAParameter()
    {
        RptDatabase database = Database(new RptDatabaseTable
        {
            Alias = "Command",
            Name = "Command",
            CommandText = "select * from (select 'O''Brien' as NAME union all select 'Smith') where NAME = {?name}",
            Parameters = [new RptCommandParameter { Name = "name", ValueType = 11 }],
        });

        DataTable data = await NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?> { ["name"] = "O'Brien" }, Sqlite(), CancellationToken.None);

        Assert.Equal("O'Brien", Assert.Single(data.Rows.Cast<DataRow>())["NAME"]);
    }

    [Fact]
    public async Task Run_ReportsAFailedLogon()
    {
        var options = new NativeRptEngineOptions
        {
            ConnectionFactory = _ => new SqliteConnection($"Data Source={Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "none.db")};Mode=ReadOnly"),
        };
        RptDatabase database = Database(new RptDatabaseTable { Alias = "Command", Name = "Command", CommandText = "select 1" });

        var ex = await Assert.ThrowsAsync<RptEngineException>(() => NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?>(), options, CancellationToken.None));

        Assert.Equal(RptErrorCodes.LogonFailed, ex.Code);
    }

    [Fact]
    public async Task Run_ReportsAFailedCommand()
    {
        RptDatabase database = Database(new RptDatabaseTable { Alias = "Command", Name = "Command", CommandText = "select * from missing_table" });

        var ex = await Assert.ThrowsAsync<RptEngineException>(() => NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?>(), Sqlite(), CancellationToken.None));

        Assert.Equal(RptErrorCodes.DataSourceError, ex.Code);
        Assert.Contains("missing_table", ex.Detail);
    }

    [Fact]
    public async Task Run_ReportsAFailedCommandThatTheProviderWraps()
    {
        // IBM's Db2 provider throws its errors inside an AggregateException.
        var options = new NativeRptEngineOptions { ConnectionFactory = _ => new AggregatingConnection() };
        RptDatabase database = Database(new RptDatabaseTable { Alias = "Command", Name = "Command", CommandText = "select * from missing_table" });

        var ex = await Assert.ThrowsAsync<RptEngineException>(() => NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?>(), options, CancellationToken.None));

        Assert.Equal(RptErrorCodes.DataSourceError, ex.Code);
        Assert.Contains("missing_table", ex.Detail);
    }

    private sealed class AggregatingConnection() : SqliteConnection("Data Source=:memory:")
    {
        protected override DbCommand CreateDbCommand() => new AggregatingCommand { Connection = this };
    }

    private sealed class AggregatingCommand : SqliteCommand
    {
        protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
        {
            try
            {
                return await base.ExecuteDbDataReaderAsync(behavior, cancellationToken);
            }
            catch (SqliteException ex)
            {
                throw new AggregateException(ex);
            }
        }
    }

    [Fact]
    public void TableQuery_QuotesTheReportsNames()
    {
        RptDatabase database = Database() with { QuotePrefix = "[", QuoteSuffix = "]" };
        var table = new RptDatabaseTable { Alias = "ORDERS", Name = "SALES.ORDERS", Qualifiers = ["SALES"], TableName = "ORDERS", Columns = ["ID", "odd]name"] };

        Assert.Equal("select [ID], [odd]]name] from [SALES].[ORDERS]", NativeQuery.TableQuery(database, table));
        Assert.Equal("select * from \"T\"", NativeQuery.TableQuery(Database(), new RptDatabaseTable { Alias = "T", Name = "T", TableName = "T" }));
    }

    [Fact]
    public async Task Run_ReadsADatabaseTable()
    {
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await using (var setup = new SqliteConnection($"Data Source={file}"))
            {
                await setup.OpenAsync();
                await using SqliteCommand create = setup.CreateCommand();
                create.CommandText = "create table COUNTRY (CODE text, NAME text, EXTRA int); insert into COUNTRY values ('ET', 'Ethiopia', 1), ('KE', 'Kenya', 2);";
                await create.ExecuteNonQueryAsync();
            }

            var options = new NativeRptEngineOptions { ConnectionFactory = _ => new SqliteConnection($"Data Source={file};Pooling=False") };
            RptDatabase database = Database(new RptDatabaseTable { Alias = "COUNTRY", Name = "COUNTRY", TableName = "COUNTRY", Columns = ["CODE", "NAME"] });

            DataTable data = await NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?>(), options, CancellationToken.None);

            Assert.Equal(["CODE", "NAME"], data.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
            Assert.Equal(["Ethiopia", "Kenya"], data.Rows.Cast<DataRow>().Select(r => (string)r["NAME"]));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Run_RefusesLinks()
    {
        RptDatabase linked = Database(new RptDatabaseTable { Alias = "Command", Name = "Command", CommandText = "select 1" }) with { HasUnreadLinks = true };

        var ex = await Assert.ThrowsAsync<RptEngineException>(() => NativeQuery.RunAsync(linked, Logon, new Dictionary<string, object?>(), Sqlite(), CancellationToken.None));

        Assert.Equal(RptErrorCodes.DataSourceError, ex.Code);
    }

    [Fact]
    public async Task Run_GivesUpOnAServerThatDoesNotAnswer()
    {
        using var hang = new ManualResetEventSlim();
        var options = new NativeRptEngineOptions
        {
            ConnectionFactory = _ => new HangingConnection(hang),
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
        };
        RptDatabase database = Database(new RptDatabaseTable { Alias = "Command", Name = "Command", CommandText = "select 1" });

        try
        {
            var ex = await Assert.ThrowsAsync<RptEngineException>(() => NativeQuery.RunAsync(database, Logon, new Dictionary<string, object?>(), options, CancellationToken.None));

            Assert.Equal(RptErrorCodes.LogonFailed, ex.Code);
            Assert.Contains("no answer", ex.Message);
        }
        finally
        {
            hang.Set();
        }
    }

    /// <summary>A connection whose Open blocks, ignoring its cancellation token, as some drivers do.</summary>
    private sealed class HangingConnection(ManualResetEventSlim release) : System.Data.Common.DbConnection
    {
        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Closed;

        public override void Open() => release.Wait();

        public override void Close()
        {
        }

        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

        protected override System.Data.Common.DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();

        protected override System.Data.Common.DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    // ---- Parameter values ----

    private static readonly RptDatabase Commands = new()
    {
        Driver = "crdb_db2cli.dll",
        Tables =
        [
            new RptDatabaseTable
            {
                Alias = "Command",
                Name = "Command",
                CommandText = "select 1",
                Parameters =
                [
                    new RptCommandParameter { Name = "branchCode", ValueType = 11 },
                    new RptCommandParameter { Name = "dateFrom", ValueType = 9 },
                    new RptCommandParameter { Name = "amount", ValueType = 6 },
                ],
            },
        ],
    };

    private static readonly RptDefinition Saved = new()
    {
        Parameters =
        [
            new RptParameter { Name = "branchCode", Value = "1041" },
            new RptParameter { Name = "dateFrom", Value = new DateTime(2018, 2, 2) },
            new RptParameter { Name = "amount", Value = "100" },
        ],
    };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void CommandValues_ConvertsBrowserValuesAndFallsBackToSavedOnes()
    {
        Dictionary<string, object?> values = NativeQuery.CommandValues(Commands, Saved, new Dictionary<string, object?>
        {
            ["dateFrom"] = Json("\"2024-03-31\""),
            ["amount"] = Json("250.5"),
        });

        Assert.Equal("1041", values["branchCode"]);
        Assert.Equal(new DateTime(2024, 3, 31), values["dateFrom"]);
        Assert.Equal(250.5m, values["amount"]);
    }

    [Fact]
    public void CommandValues_ReportsMissingAndInvalidValues()
    {
        var missing = Assert.Throws<RptEngineException>(() => NativeQuery.CommandValues(Commands, new RptDefinition(), new Dictionary<string, object?>()));
        var invalid = Assert.Throws<RptEngineException>(() => NativeQuery.CommandValues(Commands, Saved, new Dictionary<string, object?> { ["amount"] = Json("\"lots\"") }));

        Assert.Equal(RptErrorCodes.MissingParameters, missing.Code);
        Assert.Contains("branchCode", missing.Message);
        Assert.Equal(RptErrorCodes.InvalidParameter, invalid.Code);
    }

    [Fact]
    public void ParametersChanged_ComparesWithTheSavedValues()
    {
        Assert.False(NativeQuery.ParametersChanged(Commands, Saved, new Dictionary<string, object?>()));
        Assert.False(NativeQuery.ParametersChanged(Commands, Saved, new Dictionary<string, object?> { ["branchCode"] = Json("\"1041\""), ["dateFrom"] = Json("\"2018-02-02\"") }));
        Assert.True(NativeQuery.ParametersChanged(Commands, Saved, new Dictionary<string, object?> { ["branchCode"] = Json("\"2000\"") }));
        Assert.True(NativeQuery.ParametersChanged(Commands, Saved, new Dictionary<string, object?> { ["dateFrom"] = new DateTime(2020, 1, 1) }));
    }

    [Fact]
    public void Logon_AppliesTheAppsConnectionOverTheReports()
    {
        RptDatabase database = Commands with { Server = "SAMPLEDSN", Properties = new Dictionary<string, string> { ["Database"] = "SAMPLEDSN", ["User ID"] = "appadmin" } };

        RptDatabaseLogon stored = NativeQuery.Logon("r.rpt", database, null);
        RptDatabaseLogon overridden = NativeQuery.Logon("r.rpt", database, new RptConnection { Server = "PRODDB", Password = "secret" });

        Assert.Equal(("SAMPLEDSN", "appadmin", null), (stored.Database, stored.UserId, stored.Password));
        Assert.Equal(("PRODDB", "appadmin", "secret"), (overridden.Database, overridden.UserId, overridden.Password));
        Assert.Equal("Dsn=PRODDB;UID=appadmin;PWD=secret", NativeRptEngineOptions.DefaultConnection(overridden).ConnectionString);

        // A password cannot add keys of its own to the connection string.
        RptDatabaseLogon tricky = NativeQuery.Logon("r.rpt", database, new RptConnection { Password = "x;DSN=other" });
        Assert.Equal("Dsn=SAMPLEDSN;UID=appadmin;PWD={x;DSN=other}", NativeRptEngineOptions.DefaultConnection(tricky).ConnectionString);
    }

    // ---- A QE session payload, built the way Crystal writes it ----

    /// <summary>
    /// session (tag 1) → data source (tag 2): version, driver, driver name, server, the logon
    /// properties (tag 9), the capabilities (none), the tables (tag 3), then the link section.
    /// </summary>
    private static byte[] Session(
        (string Name, string Value)[] properties,
        (string Alias, string[] Columns, (string Name, string Prompt, int Type)[] Parameters, string Sql)[] tables,
        byte[]? tail = null,
        (uint Id, uint Source, uint Target, uint Comparison, uint Join)[]? links = null)
    {
        var source = new Buffer();
        source.U32(2).Str("crdb_db2cli.dll").Str("DB2 Unicode").Str(properties.FirstOrDefault().Value ?? "");
        source.U32((uint)properties.Length);
        uint id = 3;
        uint columnId = 100;
        foreach ((string name, string value) in properties)
        {
            var variant = new Buffer().U32(0).U16(8).Str(value);
            var holder = new Buffer().U32(0).Record(0x0C, null, variant.Bytes);
            source.Record(0x09, 0x0901, new Buffer().U32(id++).Str(name).Str(name).Str("").Record(0x0B, null, holder.Bytes).Bytes);
        }

        source.U32(0);
        source.U32((uint)tables.Length);
        foreach ((string alias, string[] columns, (string Name, string Prompt, int Type)[] parameters, string sql) in tables)
        {
            // A command: an empty description, no qualifiers, kind 7. A database table (no SQL,
            // alias "SCHEMA.TABLE"): a description, the schema as its one qualifier, kind 1.
            string[] parts = alias.Split('.');
            var table = sql.Length > 0
                ? new Buffer().U32(0x30).Str(alias).Str("").Str(alias).U32(0).U32(7).Str(alias).U32(0)
                : new Buffer().U32(0x30).Str(parts[^1]).Str("A table").Str(alias).U32(1).Str(parts[0]).U32(1).Str(parts[^1]).U32(1);
            table.U32((uint)columns.Length);
            foreach (string column in columns)
            {
                table.Record(0x04, 0x0905, new Buffer().U32(columnId++).Str(column).U32(0).U8(1).U32(11).Bytes);
            }

            table.U32((uint)parameters.Length);
            foreach ((string name, string prompt, int type) in parameters)
            {
                table.Record(0x07, 0x0905, new Buffer().U32(0x38).Str(name).Str(prompt).U32(1).U32((uint)type).U32(0).Bytes);
            }

            table.U32(0).Str(sql).U32(1);
            source.Record(0x03, 0x0905, table.Bytes);
        }

        source.Raw(tail ?? new byte[12]);
        var session = new Buffer().Record(0x00, null, []).Record(0x02, 0x2306, source.Bytes);
        foreach ((uint linkId, uint from, uint to, uint comparison, uint join) in links ?? [])
        {
            session.Record(0x0A, 0x0905, new Buffer().U32(linkId).U32(from).U32(to).U32(comparison).U32(join).U32(1).Bytes);
        }

        return new Buffer().Record(0x01, 0x2306, session.Bytes).Bytes;
    }

    private sealed class Buffer
    {
        private readonly MemoryStream _stream = new();

        public byte[] Bytes => _stream.ToArray();

        public Buffer U8(byte value)
        {
            _stream.WriteByte(value);
            return this;
        }

        public Buffer U16(ushort value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
            _stream.Write(bytes);
            return this;
        }

        public Buffer U32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
            _stream.Write(bytes);
            return this;
        }

        /// <summary>A u32 length that counts the terminating NUL, then the text and the NUL.</summary>
        public Buffer Str(string text)
        {
            byte[] bytes = Encoding.Latin1.GetBytes(text);
            U32((uint)bytes.Length + 1);
            _stream.Write(bytes);
            _stream.WriteByte(0);
            return this;
        }

        public Buffer Raw(byte[] bytes)
        {
            _stream.Write(bytes);
            return this;
        }

        /// <summary>A record with a packed tag and a 4-byte length; its data XORed with the tag's low byte.</summary>
        public Buffer Record(int tag, int? schema, byte[] data)
        {
            byte flags = (byte)(0xC0 | (schema is null ? 0 : 0x20) | ((tag >> 8) & 0x03));
            _stream.WriteByte(flags);
            _stream.WriteByte((byte)tag);
            if (schema is int s)
            {
                U16((ushort)s);
            }

            U32((uint)data.Length);
            _stream.Write(data.Select(b => (byte)(b ^ (tag & 0xFF))).ToArray());
            return this;
        }
    }
}
