using System.Data;
using System.Globalization;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Native;

/// <summary>
/// Joins the rows of a report's tables and commands the way its links say, as Crystal does
/// when it cannot hand the join to the database (commands are always joined that way).
/// </summary>
/// <remarks>
/// The result is one flat table. A column keeps its field's name; when two tables have a field
/// of the same name, the first table's keeps the name and the other's is added as
/// <c>Alias.Field</c>. Tables no link reaches are joined with every row of the others.
/// </remarks>
internal static class NativeJoin
{
    /// <summary>Joins <paramref name="tables"/> (by alias, in the report's order) along <paramref name="links"/>.</summary>
    /// <exception cref="RptEngineException">A link compares its fields other than by equality.</exception>
    public static DataTable Join(IReadOnlyList<(string Alias, DataTable Data)> tables, IReadOnlyList<RptTableLink> links)
    {
        if (tables.Count == 0)
        {
            return new DataTable("Command");
        }

        if (links.FirstOrDefault(l => l.Comparison != RptLinkComparison.Equal) is { } unsupported)
        {
            throw new RptEngineException(
                RptErrorCodes.DataSourceError,
                $"The report links {unsupported.SourceAlias} to {unsupported.TargetAlias} with a {unsupported.Comparison} comparison; the native renderer joins on equal fields only.");
        }

        var byAlias = tables.ToDictionary(t => t.Alias, t => t.Data, StringComparer.OrdinalIgnoreCase);
        var result = new Joined(tables[0].Alias, tables[0].Data);
        var pending = links.Where(l => byAlias.ContainsKey(l.SourceAlias) && byAlias.ContainsKey(l.TargetAlias)).ToList();

        // Follow the links outward from the first table: each step joins one more table to the
        // ones already joined, in the order the report lists its links.
        while (pending.FirstOrDefault(l => result.Has(l.SourceAlias) != result.Has(l.TargetAlias)) is { } link)
        {
            bool forward = result.Has(link.SourceAlias);
            string alias = forward ? link.TargetAlias : link.SourceAlias;
            IReadOnlyList<string> joinedFields = forward ? link.SourceFields : link.TargetFields;
            string joinedAlias = forward ? link.SourceAlias : link.TargetAlias;
            IReadOnlyList<string> newFields = forward ? link.TargetFields : link.SourceFields;
            RptJoinKind kind = forward ? link.Join : Flip(link.Join);
            result = result.Add(alias, byAlias[alias], joinedAlias, joinedFields, newFields, kind);
            pending.Remove(link);
        }

        // Links between two tables already joined (a cycle) narrow the rows to those that match.
        foreach (RptTableLink extra in pending.Where(l => result.Has(l.SourceAlias) && result.Has(l.TargetAlias)))
        {
            result = result.Filter(extra);
        }

        foreach ((string alias, DataTable data) in tables.Where(t => !result.Has(t.Alias)))
        {
            result = result.Add(alias, data, null, [], [], RptJoinKind.Inner);
        }

        return result.Table;
    }

    private static RptJoinKind Flip(RptJoinKind kind) => kind switch
    {
        RptJoinKind.LeftOuter => RptJoinKind.RightOuter,
        RptJoinKind.RightOuter => RptJoinKind.LeftOuter,
        _ => kind,
    };

    /// <summary>
    /// The key a row joins on: its fields' values, compared as SQL compares them. A null never
    /// matches; text ignores trailing blanks (CHAR padding); numbers compare by value.
    /// </summary>
    private static string? Key(IEnumerable<object?> values)
    {
        var parts = new List<string>();
        foreach (object? value in values)
        {
            string? part = value switch
            {
                null or DBNull => null,
                string text => "s" + text.TrimEnd(),
                byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal =>
                    "n" + Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("G29", CultureInfo.InvariantCulture),
                DateTime moment => "d" + moment.ToString("O", CultureInfo.InvariantCulture),
                _ => "o" + Convert.ToString(value, CultureInfo.InvariantCulture),
            };
            if (part is null)
            {
                return null;
            }

            parts.Add(part);
        }

        return string.Join('\u001F', parts);
    }

    /// <summary>The rows joined so far, and which column holds each table's fields.</summary>
    private sealed class Joined
    {
        private readonly Dictionary<(string Alias, string Field), DataColumn> _columns;

        public DataTable Table { get; }

        public Joined(string alias, DataTable data)
        {
            Table = data;
            _columns = new Dictionary<(string, string), DataColumn>(AliasFieldComparer.Instance);
            foreach (DataColumn column in data.Columns)
            {
                _columns[(alias, column.ColumnName)] = column;
            }
        }

        private Joined(DataTable table, Dictionary<(string, string), DataColumn> columns)
        {
            Table = table;
            _columns = columns;
        }

        public bool Has(string alias) => _columns.Keys.Any(k => string.Equals(k.Alias, alias, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The rows with <paramref name="data"/>'s joined in: those whose <paramref name="newFields"/>
        /// equal the joined table's <paramref name="joinedFields"/>, or every row when no field
        /// pairs them.
        /// </summary>
        public Joined Add(string alias, DataTable data, string? joinedAlias, IReadOnlyList<string> joinedFields, IReadOnlyList<string> newFields, RptJoinKind kind)
        {
            DataTable table = Table.Clone();
            var columns = new Dictionary<(string, string), DataColumn>(AliasFieldComparer.Instance);
            foreach (((string a, string f), DataColumn column) in _columns)
            {
                columns[(a, f)] = table.Columns[column.Ordinal];
            }

            // The new table's columns: under their own name, or Alias.Field when that is taken.
            var added = new List<(DataColumn From, DataColumn To)>();
            foreach (DataColumn column in data.Columns)
            {
                string name = table.Columns.Contains(column.ColumnName) ? $"{alias}.{column.ColumnName}" : column.ColumnName;
                if (table.Columns.Contains(name))
                {
                    continue;
                }

                DataColumn to = table.Columns.Add(name, column.DataType);
                added.Add((column, to));
                columns[(alias, column.ColumnName)] = to;
            }

            DataColumn[] leftKey = joinedAlias is null ? [] : joinedFields.Select(f => Column(joinedAlias, f)).ToArray();
            DataColumn[] rightKey = newFields.Select(f => data.Columns[f] ?? throw Missing(alias, f)).ToArray();

            // The new table's rows by key, in their order.
            var index = new Dictionary<string, List<DataRow>>(StringComparer.Ordinal);
            foreach (DataRow row in data.Rows)
            {
                if (Key(rightKey.Select(c => row[c])) is { } key)
                {
                    if (!index.TryGetValue(key, out List<DataRow>? rows))
                    {
                        index[key] = rows = [];
                    }

                    rows.Add(row);
                }
            }

            var matched = new HashSet<DataRow>();
            table.BeginLoadData();
            foreach (DataRow left in Table.Rows)
            {
                IEnumerable<DataRow> matches = leftKey.Length == 0
                    ? data.Rows.Cast<DataRow>()
                    : Key(leftKey.Select(c => left[c])) is { } key && index.TryGetValue(key, out List<DataRow>? found) ? found : [];
                bool any = false;
                foreach (DataRow right in matches)
                {
                    any = true;
                    matched.Add(right);
                    AddRow(table, left, right, added);
                }

                if (!any && kind is RptJoinKind.LeftOuter or RptJoinKind.FullOuter)
                {
                    AddRow(table, left, null, added);
                }
            }

            if (kind is RptJoinKind.RightOuter or RptJoinKind.FullOuter)
            {
                foreach (DataRow right in data.Rows)
                {
                    if (!matched.Contains(right))
                    {
                        AddRow(table, null, right, added);
                    }
                }
            }

            table.EndLoadData();
            return new Joined(table, columns);
        }

        /// <summary>The rows whose fields match along a link between two tables already joined.</summary>
        public Joined Filter(RptTableLink link)
        {
            DataColumn[] source = link.SourceFields.Select(f => Column(link.SourceAlias, f)).ToArray();
            DataColumn[] target = link.TargetFields.Select(f => Column(link.TargetAlias, f)).ToArray();
            DataTable table = Table.Clone();
            table.BeginLoadData();
            foreach (DataRow row in Table.Rows)
            {
                if (Key(source.Select(c => row[c])) is { } key && key == Key(target.Select(c => row[c])))
                {
                    table.ImportRow(row);
                }
            }

            table.EndLoadData();
            var columns = _columns.ToDictionary(p => p.Key, p => table.Columns[p.Value.Ordinal], AliasFieldComparer.Instance);
            return new Joined(table, columns);
        }

        private DataColumn Column(string alias, string field) =>
            _columns.TryGetValue((alias, field), out DataColumn? column) ? column : throw Missing(alias, field);

        private static RptEngineException Missing(string alias, string field) =>
            new(RptErrorCodes.DataSourceError, $"The report links on {alias}.{field}, which its query does not return.");

        private static void AddRow(DataTable table, DataRow? left, DataRow? right, List<(DataColumn From, DataColumn To)> added)
        {
            DataRow row = table.NewRow();
            if (left is not null)
            {
                for (int i = 0; i < left.Table.Columns.Count; i++)
                {
                    row[i] = left[i];
                }
            }

            if (right is not null)
            {
                foreach ((DataColumn from, DataColumn to) in added)
                {
                    row[to] = right[from];
                }
            }

            table.Rows.Add(row);
        }
    }

    private sealed class AliasFieldComparer : IEqualityComparer<(string Alias, string Field)>
    {
        public static AliasFieldComparer Instance { get; } = new();

        public bool Equals((string Alias, string Field) x, (string Alias, string Field) y) =>
            string.Equals(x.Alias, y.Alias, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Field, y.Field, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Alias, string Field) key) => HashCode.Combine(
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.Alias),
            StringComparer.OrdinalIgnoreCase.GetHashCode(key.Field));
    }
}
