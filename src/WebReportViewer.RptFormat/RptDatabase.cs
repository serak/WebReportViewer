using System.Buffers.Binary;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>
/// The database a report was designed against: its driver, logon and tables, read from the
/// <c>QESession</c> stream. A table is either a database table or a SQL command (Crystal's
/// "Add Command"), whose text may hold <c>{?parameter}</c> placeholders.
/// </summary>
/// <remarks>
/// The password is never stored, so the caller supplies it. Links between tables are in
/// <see cref="Links"/>. See docs/format/14-database.md.
/// </remarks>
public sealed record RptDatabase
{
    /// <summary>The Crystal driver DLL, for example "crdb_db2cli.dll" or "crdb_odbc.dll".</summary>
    public required string Driver { get; init; }

    /// <summary>The driver's display name, for example "DB2 Unicode" or "ODBC (RDO)".</summary>
    public string? DriverName { get; init; }

    /// <summary>The server, data source name or database alias the report was saved with.</summary>
    public string? Server { get; init; }

    /// <summary>The logon properties the report stores ("DSN" or "Database", "User ID", ...).</summary>
    public IReadOnlyDictionary<string, string> Properties { get; init; } = new Dictionary<string, string>();

    /// <summary>The tables and commands, in the order the report lists them.</summary>
    public IReadOnlyList<RptDatabaseTable> Tables { get; init; } = [];

    /// <summary>
    /// How the report joins its tables and commands (Database Expert › Links), in the order
    /// Crystal lists them. Tables no link reaches are joined with every row of the others.
    /// </summary>
    public IReadOnlyList<RptTableLink> Links { get; init; } = [];

    /// <summary>True when the report links its tables.</summary>
    public bool HasLinks => Links.Count > 0 || HasUnreadLinks;

    /// <summary>
    /// True when the session holds link data in a layout that is not read, so the links cannot
    /// be applied.
    /// </summary>
    public bool HasUnreadLinks { get; init; }

    /// <summary>The user name the report was saved with, if any.</summary>
    public string? UserId => Properties.TryGetValue("User ID", out string? user) && user.Length > 0 ? user : null;

    /// <summary>The database name the report was saved with ("Database" or "DSN"), else <see cref="Server"/>.</summary>
    public string? Database =>
        Properties.TryGetValue("Database", out string? database) && database.Length > 0 ? database
        : Properties.TryGetValue("DSN", out string? dsn) && dsn.Length > 0 ? dsn
        : Server;

    /// <summary>
    /// What the driver puts around a table or column name that needs quoting, from its
    /// "Quote Prefix" and "Quote Suffix" capabilities; the SQL standard's double quote when the
    /// report does not say.
    /// </summary>
    public string QuotePrefix { get; init; } = "\"";

    /// <inheritdoc cref="QuotePrefix"/>
    public string QuoteSuffix { get; init; } = "\"";

    /// <summary>True when the driver is Crystal's ODBC driver.</summary>
    public bool IsOdbc => Driver.Contains("odbc", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the database description of an .rpt file. Null when the report has no
    /// <c>QESession</c> stream (older reports keep theirs elsewhere).
    /// </summary>
    /// <exception cref="InvalidDataException">The stream is there but cannot be read.</exception>
    public static RptDatabase? Read(string path)
    {
        using CompoundFile file = CompoundFile.Open(path);
        CompoundFileEntry? session = file.Find("QESession");
        return session is null ? null : Parse(QeSessionCodec.Decode(file.ReadStream(session)));
    }

    /// <summary>Reads the decoded (decrypted and inflated) <c>QESession</c> payload.</summary>
    /// <exception cref="InvalidDataException">The payload does not have the expected layout.</exception>
    internal static RptDatabase Parse(ReadOnlySpan<byte> payload)
    {
        // The session is one record (tag 1); the data source is its child with tag 2.
        if (!Tslv.TryReadAt(payload, 0, out TslvRecord session, out _) || session.Tag != 1)
        {
            throw new InvalidDataException("The QE session does not start with a session record.");
        }

        List<TslvRecord> sessionRecords = Tslv.Read(session.Data).ToList();
        TslvRecord? source = sessionRecords.Cast<TslvRecord?>().FirstOrDefault(r => r!.Value.Tag == 2);
        if (source is null)
        {
            throw new InvalidDataException("The QE session has no data source record.");
        }

        var reader = new Reader(source.Value.Data);
        reader.UInt32(); // layout version (2)
        string driver = reader.String();
        string driverName = reader.String();
        string server = reader.String();

        // Two counted groups of properties: the logon, then the driver's capabilities.
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (TslvRecord property in reader.Records(PropertyTag))
        {
            (string name, string? value) = ReadProperty(property.Data);
            if (value is not null)
            {
                properties[name] = value;
            }
        }

        var capabilities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (TslvRecord property in reader.Records(PropertyTag))
        {
            (string name, string? value) = ReadProperty(property.Data);
            if (value is not null)
            {
                capabilities[name] = value;
            }
        }

        var fieldIds = new Dictionary<uint, (string Alias, string Field)>();
        var tables = reader.Records(TableTag).Select(r => ReadTable(r.Data, fieldIds)).ToList();
        List<RptTableLink> links = ReadLinks(sessionRecords, fieldIds);

        // What follows the tables is all zeros in every report seen; anything else may be link
        // data in another layout.
        bool unreadLinks = links.Count == 0 && reader.Rest.IndexOfAnyExcept((byte)0) >= 0;

        return new RptDatabase
        {
            Driver = driver,
            DriverName = driverName,
            Server = server,
            Properties = properties,
            Tables = tables,
            Links = links,
            HasUnreadLinks = unreadLinks,
            QuotePrefix = capabilities.GetValueOrDefault("Quote Prefix") is { Length: > 0 } prefix ? prefix : "\"",
            QuoteSuffix = capabilities.GetValueOrDefault("Quote Suffix") is { Length: > 0 } suffix ? suffix : "\"",
        };
    }

    private const int TableTag = 0x03;
    private const int ColumnTag = 0x04;
    private const int ParameterTag = 0x07;
    private const int IndexTag = 0x08;
    private const int PropertyTag = 0x09;
    private const int LinkTag = 0x0A;

    /// <summary>
    /// The table links: records 0x0A beside the data source, one per pair of linked fields. Each
    /// holds big-endian u32s: the link id, the source and target field ids (as the table
    /// columns number them), the comparison and the join kind (one-hot codes, see
    /// <see cref="RptTableLink"/>), then whether the join is enforced. Pairs that join the same
    /// two tables the same way, one after another in id order, are one link on several fields.
    /// </summary>
    private static List<RptTableLink> ReadLinks(List<TslvRecord> sessionRecords, Dictionary<uint, (string Alias, string Field)> fieldIds)
    {
        var pairs = new List<(uint Id, RptTableLink Link)>();
        foreach (TslvRecord record in sessionRecords.Where(r => r.Tag == LinkTag && r.Data.Length >= 20))
        {
            var link = new Reader(record.Data);
            uint id = link.UInt32();
            uint sourceId = link.UInt32();
            uint targetId = link.UInt32();
            uint comparison = link.UInt32();
            uint join = link.UInt32();
            if (fieldIds.TryGetValue(sourceId, out var source) && fieldIds.TryGetValue(targetId, out var target))
            {
                pairs.Add((id, new RptTableLink
                {
                    SourceAlias = source.Alias,
                    TargetAlias = target.Alias,
                    SourceFields = [source.Field],
                    TargetFields = [target.Field],
                    Join = (RptJoinKind)join,
                    Comparison = (RptLinkComparison)comparison,
                }));
            }
        }

        var links = new List<RptTableLink>();
        foreach ((_, RptTableLink link) in pairs.OrderBy(p => p.Id))
        {
            if (links.Count > 0 && links[^1] is { } last && last.SourceAlias == link.SourceAlias &&
                last.TargetAlias == link.TargetAlias && last.Join == link.Join && last.Comparison == link.Comparison)
            {
                links[^1] = last with
                {
                    SourceFields = [.. last.SourceFields, .. link.SourceFields],
                    TargetFields = [.. last.TargetFields, .. link.TargetFields],
                };
            }
            else
            {
                links.Add(link);
            }
        }

        return links;
    }

    /// <summary>A property: id, name, display name, description, then its value as a variant.</summary>
    private static (string Name, string? Value) ReadProperty(byte[] data)
    {
        var reader = new Reader(data);
        reader.UInt32();
        string name = reader.String();
        reader.String();
        reader.String();

        // The value: a record (tag 0x0B) holding a u32 and a record (tag 0x0C) holding a u32,
        // the variant type (u16) and the value. Only text (VT_BSTR, 8) matters for the logon.
        if (reader.TryRecord(out TslvRecord outer) && outer.Data.Length >= 4)
        {
            var inner = new Reader(outer.Data);
            inner.UInt32();
            if (inner.TryRecord(out TslvRecord variant) && variant.Data.Length >= 6)
            {
                var value = new Reader(variant.Data);
                value.UInt32();
                if (value.UInt16() == 8)
                {
                    return (name, value.String());
                }
            }
        }

        return (name, null);
    }

    /// <summary>
    /// A table: id, the table's name, description, its qualified name, a counted list of
    /// qualifiers (the schema, for example), the kind (1 table, 7 command), the alias the report
    /// knows it by, two 16-bit flags, the columns, the command parameters, the indexes (0x08
    /// records), then the command text (empty for a database table). The alias differs from the
    /// name when a report uses one table twice.
    /// </summary>
    private static RptDatabaseTable ReadTable(byte[] data, Dictionary<uint, (string Alias, string Field)>? fieldIds = null)
    {
        var reader = new Reader(data);
        reader.UInt32();
        string tableName = reader.String();
        reader.String(); // description
        string name = reader.String();
        uint qualifierCount = reader.UInt32();
        var qualifiers = new List<string>();
        for (uint i = 0; i < qualifierCount; i++)
        {
            qualifiers.Add(reader.String());
        }

        reader.UInt32(); // kind
        string alias = reader.String();
        reader.UInt32();
        if (alias.Length == 0)
        {
            alias = tableName;
        }

        var columns = reader.Records(ColumnTag).Select(r =>
        {
            var column = new Reader(r.Data);
            uint id = column.UInt32();
            string columnName = column.String();
            if (fieldIds is not null)
            {
                fieldIds[id] = (alias, columnName);
            }

            return columnName;
        }).ToList();

        var parameters = reader.Records(ParameterTag).Select(r =>
        {
            var parameter = new Reader(r.Data);
            parameter.UInt32();
            string parameterName = parameter.String();
            string prompt = parameter.String();
            parameter.UInt32();
            int valueType = (int)parameter.UInt32();
            return new RptCommandParameter { Name = parameterName, Prompt = prompt.Length > 0 ? prompt : null, ValueType = valueType };
        }).ToList();

        reader.Records(IndexTag); // the table's indexes, not needed to query it
        string command = reader.String();

        return new RptDatabaseTable
        {
            Alias = alias,
            Name = name.Length > 0 ? name : string.Join('.', [.. qualifiers, tableName]),
            Qualifiers = qualifiers,
            TableName = tableName.Length > 0 ? tableName : name,
            CommandText = command.Length > 0 ? command : null,
            Columns = columns,
            Parameters = parameters,
        };
    }

    /// <summary>Reads the big-endian scalars, length-prefixed strings and records of a payload.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly ReadOnlySpan<byte> Rest => _data[_position..];

        public void Skip(int count)
        {
            Need(count);
            _position += count;
        }

        public ushort UInt16()
        {
            Need(2);
            ushort value = BinaryPrimitives.ReadUInt16BigEndian(_data[_position..]);
            _position += 2;
            return value;
        }

        public uint UInt32()
        {
            Need(4);
            uint value = BinaryPrimitives.ReadUInt32BigEndian(_data[_position..]);
            _position += 4;
            return value;
        }

        /// <summary>A u32 byte count that includes the terminating NUL, then the text.</summary>
        public string String()
        {
            uint length = UInt32();
            if (length == 0)
            {
                return "";
            }

            Need((int)Math.Min(length, int.MaxValue));
            string text = Encoding.Latin1.GetString(_data.Slice(_position, (int)length - 1));
            _position += (int)length;
            return text;
        }

        public bool TryRecord(out TslvRecord record)
        {
            if (!Tslv.TryReadAt(_data, _position, out record, out int next))
            {
                return false;
            }

            _position = next;
            return true;
        }

        /// <summary>A u32 count, then that many records, each with the expected tag.</summary>
        public List<TslvRecord> Records(int tag)
        {
            uint count = UInt32();
            var records = new List<TslvRecord>();
            for (uint i = 0; i < count; i++)
            {
                if (!TryRecord(out TslvRecord record) || record.Tag != tag)
                {
                    throw new InvalidDataException($"Expected record 0x{tag:X2} in the QE session at offset {_position}.");
                }

                records.Add(record);
            }

            return records;
        }

        private readonly void Need(int count)
        {
            if (count < 0 || _position + count > _data.Length)
            {
                throw new InvalidDataException("The QE session ends early.");
            }
        }
    }
}

/// <summary>A table or SQL command of a report.</summary>
public sealed record RptDatabaseTable
{
    /// <summary>The name fields use for it, for example "Command" or "Orders".</summary>
    public required string Alias { get; init; }

    /// <summary>The table's full name in the database, for example "SALES.ORDERS" (for a command, its alias again).</summary>
    public required string Name { get; init; }

    /// <summary>What comes before the table's own name, for example its schema ("SALES"). Empty for a command.</summary>
    public IReadOnlyList<string> Qualifiers { get; init; } = [];

    /// <summary>The table's own name, without qualifiers ("ORDERS"); null when not known.</summary>
    public string? TableName { get; init; }

    /// <summary>The SQL text of a command, or null for a database table.</summary>
    public string? CommandText { get; init; }

    /// <summary>The columns the report knows the table by.</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>The parameters a command's text refers to as <c>{?name}</c>.</summary>
    public IReadOnlyList<RptCommandParameter> Parameters { get; init; } = [];
}

/// <summary>A parameter of a SQL command.</summary>
public sealed record RptCommandParameter
{
    /// <summary>The name, as the command text refers to it after '?'.</summary>
    public required string Name { get; init; }

    /// <summary>The prompt text.</summary>
    public string? Prompt { get; init; }

    /// <summary>Crystal's value type: 6 number, 7 currency, 8 boolean, 9 date, 10 time, 11 string, 15 date-time.</summary>
    public int ValueType { get; init; }
}

/// <summary>
/// A link between two of a report's tables or commands: the rows of the target that go with
/// each row of the source.
/// </summary>
public sealed record RptTableLink
{
    /// <summary>The alias of the table the link starts from.</summary>
    public required string SourceAlias { get; init; }

    /// <summary>The alias of the table the link goes to.</summary>
    public required string TargetAlias { get; init; }

    /// <summary>The source's fields, paired in order with <see cref="TargetFields"/>.</summary>
    public required IReadOnlyList<string> SourceFields { get; init; }

    /// <summary>The target's fields.</summary>
    public required IReadOnlyList<string> TargetFields { get; init; }

    /// <summary>Which rows the join keeps.</summary>
    public RptJoinKind Join { get; init; } = RptJoinKind.Inner;

    /// <summary>How the paired fields compare.</summary>
    public RptLinkComparison Comparison { get; init; } = RptLinkComparison.Equal;
}

/// <summary>A link's join kind, as the session stores it (one-hot codes).</summary>
public enum RptJoinKind
{
    /// <summary>Only rows that have a match on both sides.</summary>
    Inner = 1,

    /// <summary>Every source row, with its matches or with blanks.</summary>
    LeftOuter = 2,

    /// <summary>Every target row, with its matches or with blanks.</summary>
    RightOuter = 4,

    /// <summary>Every row of both sides.</summary>
    FullOuter = 8,
}

/// <summary>How a link compares its fields, as the session stores it (one-hot codes).</summary>
public enum RptLinkComparison
{
    /// <summary>Equal.</summary>
    Equal = 0x04,

    /// <summary>Not equal.</summary>
    NotEqual = 0x08,

    /// <summary>Less than.</summary>
    LessThan = 0x10,

    /// <summary>Less than or equal.</summary>
    LessOrEqual = 0x20,

    /// <summary>Greater than.</summary>
    GreaterThan = 0x40,

    /// <summary>Greater than or equal.</summary>
    GreaterOrEqual = 0x80,
}
