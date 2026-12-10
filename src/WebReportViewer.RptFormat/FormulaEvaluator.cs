using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace WebReportViewer.RptFormat;

/// <summary>What a formula is evaluated against.</summary>
public sealed class FormulaContext
{
    /// <summary>The report, for resolving formula, summary and field names.</summary>
    public RptDefinition? Definition { get; init; }

    /// <summary>The data rows.</summary>
    public DataTable? Data { get; init; }

    /// <summary>The row being printed.</summary>
    public int Row { get; internal set; }

    /// <summary>The rows of the current group, for aggregate functions.</summary>
    public IReadOnlyList<int>? Scope { get; init; }

    /// <summary>Parameter values by name, without the '?'.</summary>
    public IReadOnlyDictionary<string, object?>? Parameters { get; init; }

    /// <summary>The page being printed, for PageNumber; null when not known.</summary>
    public int? PageNumber { get; init; }

    /// <summary>The report's page count, for TotalPageCount; null when not known.</summary>
    public int? PageCount { get; init; }

    /// <summary>The value of the field a formatting formula belongs to, for CurrentFieldValue.</summary>
    public object? CurrentFieldValue { get; init; }

    /// <summary>The culture ToText and string concatenation format dates with. Null uses the current culture.</summary>
    public CultureInfo? Culture { get; init; }

    /// <summary>
    /// The report's global and shared variables. Give every evaluation of one run of the
    /// report the same store, so values carry from record to record as they do in Crystal.
    /// </summary>
    public FormulaVariables Variables { get; init; } = new();

    /// <summary>Formulas being resolved, to stop a reference cycle.</summary>
    internal HashSet<string> Active { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Set when the formula sees only the data and the definition (no parameters, page or
    /// group): the formulas it refers to then share the values kept for the table.
    /// </summary>
    internal bool DataOnly { get; init; }

    /// <summary>
    /// Formulas already worked out from this context, by row: a formula that refers to another
    /// thirty times evaluates it once per row, as Crystal does.
    /// </summary>
    internal Dictionary<(string Name, int Row), object?> Worked { get; } = new(NameAndRow.Comparer);

    private sealed class NameAndRow : IEqualityComparer<(string Name, int Row)>
    {
        public static NameAndRow Comparer { get; } = new();

        public bool Equals((string Name, int Row) x, (string Name, int Row) y) =>
            x.Row == y.Row && string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, int Row) key) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(key.Name), key.Row);
    }
}

/// <summary>The global and shared variables of one run of a report.</summary>
public sealed class FormulaVariables
{
    internal Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Forgets every variable, as at the start of a run.</summary>
    public void Clear() => Values.Clear();
}

/// <summary>
/// Evaluates Crystal formula syntax: literals, <c>{Table.Field}</c>, <c>{?parameter}</c>,
/// <c>{@formula}</c>, <c>{#summary}</c>, operators, ranges, <c>if</c>, <c>select</c>, loops,
/// statement sequences, variable declarations and assignments, print-state names
/// (PageNumber, RecordNumber, OnFirstRecord...) and the common functions. A formula is
/// parsed once into a tree; evaluating it only takes the branches its conditions choose.
/// </summary>
public static class FormulaEvaluator
{
    // Loops stop here rather than hang on a formula whose condition never changes.
    private const int MaxIterations = 100_000;

    private static readonly ConcurrentDictionary<string, Node> Parsed = new(StringComparer.Ordinal);

    /// <summary>Evaluates a formula, returning its value (string, decimal, DateTime, TimeSpan, bool, a list or null).</summary>
    /// <exception cref="FormatException">The formula is not in the supported subset.</exception>
    public static object? Evaluate(string expression, FormulaContext context)
    {
        Node node = Parsed.GetOrAdd(expression ?? "", static text =>
        {
            try
            {
                var parser = new Parser(new Lexer(text).Tokens());
                Node formula = parser.ParseFormula();
                parser.ExpectEnd();
                return formula;
            }
            catch (FormatException ex)
            {
                return new Invalid(ex.Message);
            }
        });
        return new Interpreter(context).Run(node);
    }

    /// <summary>Aggregates values the way a summary does; non-numeric values are skipped.</summary>
    public static object? Aggregate(RptAggregate function, IEnumerable<object?> values)
    {
        List<object?> all = values.ToList();
        List<decimal> numbers = all.Select(Numeric).Where(n => n.HasValue).Select(n => n!.Value).ToList();
        return function switch
        {
            RptAggregate.Count => all.Count(v => v is not null),
            RptAggregate.DistinctCount => all.Where(v => v is not null)
                .Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).Distinct().Count(),
            RptAggregate.Sum => numbers.Sum(),
            RptAggregate.Average => numbers.Count > 0 ? numbers.Average() : null,
            RptAggregate.Minimum => numbers.Count > 0 ? numbers.Min() : MinMax(all, max: false),
            RptAggregate.Maximum => numbers.Count > 0 ? numbers.Max() : MinMax(all, max: true),
            _ => null,
        };
    }

    // The latest or earliest of dates (or texts), which have no numeric value.
    private static object? MinMax(List<object?> values, bool max)
    {
        List<object> present = values.Where(v => v is not null and not DBNull).Select(v => v!).ToList();
        if (present.Count == 0)
        {
            return null;
        }

        present.Sort(Compare);
        return max ? present[^1] : present[0];
    }

    /// <summary>What is worked out once about a report's formulas.</summary>
    private sealed class FormulaFacts(RptDefinition definition)
    {
        public bool Assigns { get; } = definition.Formulas.Any(f => f.Expression.Contains(":=", StringComparison.Ordinal));

        public Dictionary<string, RptFormula> ByName { get; } = definition.Formulas
            .DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<RptDefinition, FormulaFacts> Facts = new();

    /// <summary>
    /// Whether any formula of the report assigns a variable, so a formula's value can change
    /// from one evaluation to the next on the same row.
    /// </summary>
    internal static bool Assigns(RptDefinition definition) => Facts.GetValue(definition, d => new FormulaFacts(d)).Assigns;

    /// <summary>The report's formula of this name (without the '@'), the first of that name, or null.</summary>
    internal static RptFormula? FormulaNamed(RptDefinition definition, string name) =>
        Facts.GetValue(definition, d => new FormulaFacts(d)).ByName.GetValueOrDefault(name);

    /// <summary>Reads a field, parameter, formula or summary reference (the text inside braces).</summary>
    internal static object? Resolve(string reference, FormulaContext context)
    {
        if (reference.StartsWith('?'))
        {
            return context.Parameters is not null && context.Parameters.TryGetValue(reference[1..], out object? parameter)
                ? parameter
                : null;
        }

        if (reference.StartsWith('@'))
        {
            string name = reference[1..];
            RptFormula? formula = context.Definition is null ? null : FormulaNamed(context.Definition, name);
            if (formula is null)
            {
                return null;
            }

            // Without assignments a formula's value depends only on its row, so it is kept.
            bool keep = !Assigns(context.Definition!);
            if (keep && context.DataOnly && context.Data is not null)
            {
                return SummaryTotals.For(context.Data).FormulaValue(context.Definition!, formula, context.Row);
            }

            if (keep && context.Worked.TryGetValue((name, context.Row), out object? worked))
            {
                return worked;
            }

            if (!context.Active.Add(name))
            {
                return null;
            }

            try
            {
                object? value = Evaluate(formula.Expression, context);
                if (keep)
                {
                    context.Worked[(name, context.Row)] = value;
                }

                return value;
            }
            finally
            {
                context.Active.Remove(name);
            }
        }

        if (reference.StartsWith('#'))
        {
            string name = reference[1..];
            RptSummary? summary = context.Definition?.Summaries
                .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
            if (summary is null || context.Data is null)
            {
                return null;
            }

            DataColumn? summaryColumn = FindColumn(context.Data, summary.FieldName);
            RptFormula? summaryFormula = summaryColumn is null && context.Definition is not null
                ? context.Definition.Formulas.FirstOrDefault(f => string.Equals(f.Name, summary.FieldName.TrimStart('@', '.'), StringComparison.OrdinalIgnoreCase))
                : null;
            if (summaryColumn is null && summaryFormula is null)
            {
                return null;
            }

            IReadOnlyList<int>? scope = summary.IsRunning && summary.Reset is not null
                ? SummaryTotals.For(context.Data).RunningScope(summary, context.Row, context.Scope, context.Definition!)
                : context.Scope;
            IEnumerable<int> rows = scope ?? Enumerable.Range(0, context.Data.Rows.Count);
            if (summary.IsRunning)
            {
                // A running total accumulates the rows printed so far.
                rows = rows.Where(r => r <= context.Row);
            }

            return Aggregate(summary.Function, rows.Select(r => RowValue(context, summaryColumn, summaryFormula, r)));
        }

        int dot = reference.LastIndexOf('.');
        string field = dot >= 0 ? reference[(dot + 1)..] : reference;

        // Joined tables that share a field name keep the later table's as "Table.Field".
        DataColumn? column = (dot >= 0 ? FindColumn(context.Data, reference) : null) ?? FindColumn(context.Data, field);
        object? cell = context.Data is null ? null : Cell(context.Data, column, context.Row);
        return cell is null && column is not null && context.Definition is { ConvertNullsToDefault: true } definition
            ? NullDefault(definition, field, column)
            : cell;
    }

    /// <summary>
    /// What a null database field reads as when the report converts nulls to defaults: 0 for a
    /// number, "" for text, false for a boolean, by the type the report declares (else the
    /// column's). Null for a date or time, which have no printable default.
    /// </summary>
    internal static object? NullDefault(RptDefinition definition, string field, DataColumn? column)
    {
        RptValueType? type = definition.FieldTypes.TryGetValue(field, out RptValueType declared) ? declared : null;
        Type? data = column?.DataType;
        return type switch
        {
            RptValueType.Number or RptValueType.Currency => 0m,
            RptValueType.String => "",
            RptValueType.Boolean => false,
            null when data == typeof(string) => "",
            null when data == typeof(bool) => false,
            null when data is not null && (data == typeof(decimal) || data == typeof(double) || data == typeof(float) ||
                data == typeof(int) || data == typeof(long) || data == typeof(short)) => 0m,
            _ => null,
        };
    }

    /// <summary>
    /// The value of a formula that has no code, only comments or nothing: Crystal gives the
    /// default of the formula's declared type (0 for a number, "" for text, false for a
    /// boolean). Null for a formula that has code, or whose type is not known.
    /// </summary>
    internal static object? EmptyFormulaValue(RptFormula formula)
    {
        foreach (string line in formula.Expression.Split('\n'))
        {
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            if ((comment >= 0 ? line[..comment] : line).Trim().Length > 0)
            {
                return null;
            }
        }

        return formula.ValueType switch
        {
            RptValueType.Number or RptValueType.Currency => 0m,
            RptValueType.String => "",
            RptValueType.Boolean => false,
            _ => null,
        };
    }

    internal static DataColumn? FindColumn(DataTable? data, string? name)
    {
        if (data is null || name is null)
        {
            return null;
        }

        // The collection's own lookup is hashed and ignores case; it refuses a name that
        // only differs in case from two columns, which the scan settles on the first.
        if (data.Columns.IndexOf(name) is int at and >= 0)
        {
            return data.Columns[at];
        }

        return data.Columns.Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, name, StringComparison.OrdinalIgnoreCase));
    }

    private static object? Cell(DataTable data, DataColumn? column, int row)
    {
        if (column is null || row < 0 || row >= data.Rows.Count)
        {
            return null;
        }

        // Rows[i] walks a tree: look the row up once.
        object value = data.Rows[row][column];
        return value is DBNull ? null : value;
    }

    /// <summary>The summarized value for one row: its column, or its formula evaluated there.</summary>
    private static object? RowValue(FormulaContext context, DataColumn? column, RptFormula? formula, int row)
    {
        if (column is not null || formula is null || context.Data is null)
        {
            return Cell(context.Data!, column, row);
        }

        int saved = context.Row;
        context.Row = row;
        try
        {
            return Evaluate(formula.Expression, context);
        }
        catch (FormatException)
        {
            return null;
        }
        finally
        {
            context.Row = saved;
        }
    }

    private static decimal? Numeric(object? value)
    {
        switch (value)
        {
            case null or DBNull or bool or DateTime or TimeSpan:
                return null;
            case decimal d:
                return d;
            case int or long or short or byte or sbyte or ushort or uint or ulong:
                return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            case double or float:
                double real = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return double.IsFinite(real) && Math.Abs(real) < 7.9e28 ? (decimal)real : null;
            default:
                return decimal.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out decimal parsed)
                    ? parsed
                    : null;
        }
    }

    private static bool Truthy(object? value) => value switch
    {
        null => false,
        bool flag => flag,
        string text => text.Length > 0,
        _ => Numeric(value) is { } number ? number != 0 : true,
    };

    private static bool IsNumber(object? value) =>
        value is decimal or int or long or short or byte or sbyte or ushort or uint or ulong or double or float;

    private static bool Equal(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (IsNumber(a) && IsNumber(b) && Numeric(a) is { } na && Numeric(b) is { } nb)
        {
            return na == nb;
        }

        if (a is DateTime da && b is DateTime db)
        {
            return da == db;
        }

        if (a is TimeSpan ta && b is TimeSpan tb)
        {
            return ta == tb;
        }

        if ((IsNumber(a) || IsNumber(b)) && Numeric(a) is { } xa && Numeric(b) is { } xb)
        {
            return xa == xb;
        }

        return string.Equals(PlainText(a), PlainText(b), StringComparison.Ordinal);
    }

    private static int Compare(object? a, object? b)
    {
        if (a is null || b is null)
        {
            return a is null ? (b is null ? 0 : -1) : 1;
        }

        if ((IsNumber(a) || IsNumber(b)) && Numeric(a) is { } na && Numeric(b) is { } nb)
        {
            return na.CompareTo(nb);
        }

        if (a is DateTime da && b is DateTime db)
        {
            return da.CompareTo(db);
        }

        if (a is TimeSpan ta && b is TimeSpan tb)
        {
            return ta.CompareTo(tb);
        }

        return string.Compare(PlainText(a), PlainText(b), StringComparison.Ordinal);
    }

    // Text for comparisons and keys: no number formatting.
    private static string PlainText(object? value) => value switch
    {
        null => "",
        DateTime date => date.ToString("o", CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>A Crystal range (<c>1 to 5</c>, <c>1 _to 5</c>...) and whether it holds a value.</summary>
    private sealed record FormulaRange(object? From, object? To, bool FromIncluded, bool ToIncluded)
    {
        public bool Contains(object? value)
        {
            if (value is null)
            {
                return false;
            }

            int low = Compare(value, From), high = Compare(value, To);
            return (FromIncluded ? low >= 0 : low > 0) && (ToIncluded ? high <= 0 : high < 0);
        }
    }

    // ---- Syntax tree ------------------------------------------------------------------

    private abstract record Node;

    private sealed record Literal(object? Value) : Node;

    private sealed record Reference(string Text) : Node;

    private sealed record Name(string Text) : Node;

    private sealed record Unary(string Op, Node Operand) : Node;

    private sealed record Binary(string Op, Node Left, Node Right) : Node;

    private sealed record Call(string Function, IReadOnlyList<Node> Args) : Node;

    private sealed record ArrayOf(IReadOnlyList<Node> Items) : Node;

    private sealed record RangeOf(Node From, Node To, bool FromIncluded, bool ToIncluded) : Node;

    private sealed record If(Node Condition, Node Then, Node? Else) : Node;

    private sealed record Select(Node Selector, IReadOnlyList<(IReadOnlyList<Node> Labels, Node Value)> Cases, Node? Default) : Node;

    private sealed record Assign(string Variable, Node? Index, Node Value) : Node;

    private sealed record Declare(string Scope, string Type, bool IsArray, string Variable, Node? Value) : Node;

    private sealed record Sequence(IReadOnlyList<Node> Statements) : Node;

    private sealed record For(string Variable, Node From, Node To, Node? Step, Node Body) : Node;

    private sealed record While(Node Condition, Node Body, bool TestFirst) : Node;

    private sealed record Exit : Node;

    private sealed record Index(Node Target, Node Position) : Node;

    private sealed record NoOp : Node;

    private sealed record Invalid(string Message) : Node;

    private sealed class ExitLoop : Exception;

    // ---- Lexer ------------------------------------------------------------------------

    private enum Kind
    {
        Number,
        String,
        Date,
        Reference,
        Identifier,
        Operator,
        End,
    }

    private readonly record struct Token(Kind Kind, string Text, object? Value = null);

    /// <summary>Splits a formula into tokens, skipping whitespace and comments.</summary>
    private sealed class Lexer(string text)
    {
        private int _position;

        public List<Token> Tokens()
        {
            var tokens = new List<Token>();
            while (true)
            {
                Token token = Next();
                tokens.Add(token);
                if (token.Kind == Kind.End)
                {
                    return tokens;
                }
            }
        }

        private Token Next()
        {
            while (_position < text.Length)
            {
                char c = text[_position];
                if (char.IsWhiteSpace(c))
                {
                    _position++;
                }
                else if (c == '/' && Peek(1) == '/')
                {
                    while (_position < text.Length && text[_position] != '\n')
                    {
                        _position++;
                    }
                }
                else if (c == '/' && Peek(1) == '*')
                {
                    int end = text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                    _position = end < 0 ? text.Length : end + 2;
                }
                else
                {
                    break;
                }
            }

            if (_position >= text.Length)
            {
                return new Token(Kind.End, "");
            }

            char ch = text[_position];
            if (ch == '{')
            {
                int end = text.IndexOf('}', _position + 1);
                if (end < 0)
                {
                    throw new FormatException("Unterminated field reference.");
                }

                string reference = text[(_position + 1)..end];
                _position = end + 1;
                return new Token(Kind.Reference, reference);
            }

            if (ch == '#')
            {
                int end = text.IndexOf('#', _position + 1);
                if (end < 0)
                {
                    throw new FormatException("Unterminated date literal.");
                }

                string literal = text[(_position + 1)..end];
                _position = end + 1;
                return DateTime.TryParse(literal, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
                    ? new Token(Kind.Date, literal, date)
                    : throw new FormatException($"Invalid date literal '{literal}'.");
            }

            if (ch is '"' or '\'')
            {
                // A doubled quote inside the string stands for one quote.
                var value = new StringBuilder();
                _position++;
                while (_position < text.Length)
                {
                    if (text[_position] == ch)
                    {
                        if (Peek(1) == ch)
                        {
                            value.Append(ch);
                            _position += 2;
                            continue;
                        }

                        break;
                    }

                    value.Append(text[_position++]);
                }

                _position++;
                return new Token(Kind.String, value.ToString(), value.ToString());
            }

            if (char.IsDigit(ch) || (ch == '.' && char.IsDigit(Peek(1))))
            {
                int start = _position;
                while (_position < text.Length && (char.IsDigit(text[_position]) || text[_position] == '.'))
                {
                    _position++;
                }

                string number = text[start.._position];
                return decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal parsed)
                    ? new Token(Kind.Number, number, parsed)
                    : throw new FormatException($"Invalid number '{number}'.");
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                int start = _position;
                while (_position < text.Length && (char.IsLetterOrDigit(text[_position]) || text[_position] == '_'))
                {
                    _position++;
                }

                return new Token(Kind.Identifier, text[start.._position]);
            }

            foreach (string op in (string[])[":=", "<=", ">=", "<>", "!=", "=="])
            {
                if (string.CompareOrdinal(text, _position, op, 0, op.Length) == 0)
                {
                    _position += op.Length;
                    return new Token(Kind.Operator, op);
                }
            }

            _position++;
            return new Token(Kind.Operator, ch.ToString());
        }

        private char Peek(int offset) =>
            _position + offset < text.Length ? text[_position + offset] : '\0';
    }

    // ---- Parser -----------------------------------------------------------------------

    /// <summary>Recursive-descent parser from tokens to a syntax tree.</summary>
    private sealed class Parser(List<Token> tokens)
    {
        private static readonly HashSet<string> VariableTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "NumberVar", "CurrencyVar", "StringVar", "BooleanVar", "DateVar", "TimeVar", "DateTimeVar",
        };

        private int _position;

        private Token Current => tokens[_position];

        private Token Ahead(int offset) => tokens[Math.Min(_position + offset, tokens.Count - 1)];

        private bool Match(Kind kind, string? text = null)
        {
            if (Current.Kind != kind || (text is not null && !string.Equals(Current.Text, text, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            _position++;
            return true;
        }

        private bool MatchKeyword(string keyword) => Match(Kind.Identifier, keyword);

        private bool IsKeyword(string keyword) =>
            Current.Kind == Kind.Identifier && string.Equals(Current.Text, keyword, StringComparison.OrdinalIgnoreCase);

        private void Expect(string text)
        {
            if (!Match(Kind.Operator, text))
            {
                throw new FormatException($"Expected '{text}' but found '{Current.Text}'.");
            }
        }

        private void ExpectKeyword(string keyword)
        {
            if (!MatchKeyword(keyword))
            {
                throw new FormatException($"Expected '{keyword}' but found '{Current.Text}'.");
            }
        }

        private string ExpectName()
        {
            if (Current.Kind != Kind.Identifier)
            {
                throw new FormatException($"Expected a name but found '{Current.Text}'.");
            }

            return tokens[_position++].Text;
        }

        public void ExpectEnd()
        {
            if (Current.Kind != Kind.End)
            {
                throw new FormatException($"Unexpected '{Current.Text}'.");
            }
        }

        /// <summary>A whole formula: statements separated by semicolons; its value is the last one's.</summary>
        public Node ParseFormula() => ParseStatements(closing: null);

        private Node ParseStatements(string? closing)
        {
            var statements = new List<Node>();
            while (Current.Kind != Kind.End && !(closing is not null && Current.Kind == Kind.Operator && Current.Text == closing))
            {
                if (Match(Kind.Operator, ";"))
                {
                    continue;
                }

                statements.Add(ParseStatement());
                if (!Match(Kind.Operator, ";"))
                {
                    break;
                }
            }

            return statements.Count switch
            {
                0 => new Literal(null),
                1 => statements[0],
                _ => new Sequence(statements),
            };
        }

        private Node ParseStatement()
        {
            if (MatchKeyword("WhilePrintingRecords") || MatchKeyword("WhileReadingRecords") || MatchKeyword("BeforeReadingRecords"))
            {
                return new NoOp();
            }

            if (IsKeyword("Local") || IsKeyword("Global") || IsKeyword("Shared") ||
                (Current.Kind == Kind.Identifier && VariableTypes.Contains(Current.Text)))
            {
                string scope = "Global";
                if (IsKeyword("Local") || IsKeyword("Global") || IsKeyword("Shared"))
                {
                    scope = tokens[_position++].Text;
                }

                string type = ExpectName();
                if (!VariableTypes.Contains(type))
                {
                    throw new FormatException($"Unknown variable type '{type}'.");
                }

                bool isArray = MatchKeyword("Array");
                MatchKeyword("Range");
                string variable = ExpectName();
                Node? value = Match(Kind.Operator, ":=") ? ParseExpression() : null;
                return new Declare(scope, type, isArray, variable, value);
            }

            return ParseExpression();
        }

        private Node ParseExpression()
        {
            if (MatchKeyword("if"))
            {
                Node condition = ParseExpression();
                ExpectKeyword("then");
                Node then = ParseExpression();
                Node? other = MatchKeyword("else") ? ParseExpression() : null;
                return new If(condition, then, other);
            }

            if (MatchKeyword("select"))
            {
                return ParseSelect();
            }

            if (MatchKeyword("for"))
            {
                string variable = ExpectName();
                Expect(":=");
                Node from = ParseOr();
                ExpectKeyword("to");
                Node to = ParseOr();
                Node? step = MatchKeyword("step") ? ParseOr() : null;
                ExpectKeyword("do");
                return new For(variable, from, to, step, ParseExpression());
            }

            if (MatchKeyword("while"))
            {
                Node condition = ParseOr();
                ExpectKeyword("do");
                return new While(condition, ParseExpression(), TestFirst: true);
            }

            if (MatchKeyword("do"))
            {
                Node body = ParseExpression();
                ExpectKeyword("while");
                return new While(ParseOr(), body, TestFirst: false);
            }

            if (MatchKeyword("exit"))
            {
                if (!MatchKeyword("for") && !MatchKeyword("while"))
                {
                    throw new FormatException($"Expected 'for' or 'while' but found '{Current.Text}'.");
                }

                return new Exit();
            }

            if (Current.Kind == Kind.Identifier && Ahead(1) is { Kind: Kind.Operator, Text: ":=" })
            {
                string variable = ExpectName();
                _position++;
                return new Assign(variable, null, ParseExpression());
            }

            if (Current.Kind == Kind.Identifier && Ahead(1) is { Kind: Kind.Operator, Text: "[" })
            {
                // An element assignment, x[i] := value; anything else is read again as an expression.
                int start = _position;
                string variable = ExpectName();
                _position++;
                Node index = ParseExpression();
                if (Match(Kind.Operator, "]") && Match(Kind.Operator, ":="))
                {
                    return new Assign(variable, index, ParseExpression());
                }

                _position = start;
            }

            return ParseOr();
        }

        private Node ParseSelect()
        {
            Node selector = ParseOr();
            var cases = new List<(IReadOnlyList<Node>, Node)>();
            while (true)
            {
                if (MatchKeyword("case"))
                {
                    var labels = new List<Node>();
                    do
                    {
                        labels.Add(MaybeRange(ParseConcat()));
                    }
                    while (Match(Kind.Operator, ","));
                    Expect(":");
                    cases.Add((labels, ParseExpression()));
                }
                else if (MatchKeyword("default"))
                {
                    Expect(":");
                    return new Select(selector, cases, ParseExpression());
                }
                else
                {
                    return new Select(selector, cases, null);
                }
            }
        }

        /// <summary>A range when a range keyword follows the lower bound.</summary>
        private Node MaybeRange(Node from)
        {
            foreach ((string keyword, bool fromIncluded, bool toIncluded) in (ReadOnlySpan<(string, bool, bool)>)
                [("to", true, true), ("_to", false, true), ("to_", true, false), ("_to_", false, false)])
            {
                if (MatchKeyword(keyword))
                {
                    return new RangeOf(from, ParseConcat(), fromIncluded, toIncluded);
                }
            }

            return from;
        }

        private Node ParseOr()
        {
            Node left = ParseAnd();
            while (true)
            {
                if (MatchKeyword("or"))
                {
                    left = new Binary("or", left, ParseAnd());
                }
                else if (MatchKeyword("xor"))
                {
                    left = new Binary("xor", left, ParseAnd());
                }
                else
                {
                    return left;
                }
            }
        }

        private Node ParseAnd()
        {
            Node left = ParseNot();
            while (MatchKeyword("and"))
            {
                left = new Binary("and", left, ParseNot());
            }

            return left;
        }

        private Node ParseNot() => MatchKeyword("not") ? new Unary("not", ParseNot()) : ParseComparison();

        private Node ParseComparison()
        {
            Node left = ParseConcat();
            while (true)
            {
                string? op = Current switch
                {
                    { Kind: Kind.Operator, Text: "=" or "==" } => "=",
                    { Kind: Kind.Operator, Text: "<>" or "!=" } => "<>",
                    { Kind: Kind.Operator, Text: "<" or ">" or "<=" or ">=" } => Current.Text,
                    { Kind: Kind.Identifier } when IsKeyword("in") || IsKeyword("like") || IsKeyword("startswith") =>
                        Current.Text.ToLowerInvariant(),
                    _ => null,
                };
                if (op is null)
                {
                    return left;
                }

                _position++;
                left = new Binary(op, left, op is "in" ? MaybeRange(ParseConcat()) : ParseConcat());
            }
        }

        private Node ParseConcat()
        {
            Node left = ParseAdditive();
            while (Match(Kind.Operator, "&"))
            {
                left = new Binary("&", left, ParseAdditive());
            }

            return left;
        }

        private Node ParseAdditive()
        {
            Node left = ParseMultiplicative();
            while (Current is { Kind: Kind.Operator, Text: "+" or "-" })
            {
                string op = tokens[_position++].Text;
                left = new Binary(op, left, ParseMultiplicative());
            }

            return left;
        }

        private Node ParseMultiplicative()
        {
            Node left = ParseUnary();
            while (true)
            {
                string? op = Current switch
                {
                    { Kind: Kind.Operator, Text: "*" or "/" or "\\" or "%" } => Current.Text,
                    { Kind: Kind.Identifier } when IsKeyword("mod") => "mod",
                    _ => null,
                };
                if (op is null)
                {
                    return left;
                }

                _position++;
                left = new Binary(op, left, ParseUnary());
            }
        }

        private Node ParseUnary()
        {
            if (Match(Kind.Operator, "-"))
            {
                return new Unary("-", ParseUnary());
            }

            if (Match(Kind.Operator, "+"))
            {
                return ParseUnary();
            }

            Node left = ParsePostfix();
            return Match(Kind.Operator, "^") ? new Binary("^", left, ParseUnary()) : left;
        }

        private Node ParsePostfix()
        {
            Node node = ParsePrimary();
            while (Match(Kind.Operator, "["))
            {
                node = new Index(node, ParseExpression());
                Expect("]");
            }

            return node;
        }

        private Node ParsePrimary()
        {
            Token token = Current;
            switch (token.Kind)
            {
                case Kind.Number:
                case Kind.String:
                case Kind.Date:
                    _position++;
                    return new Literal(token.Value);

                case Kind.Reference:
                    _position++;
                    return new Reference(token.Text);

                case Kind.Operator when token.Text == "(":
                    _position++;
                    Node inner = ParseStatements(closing: ")");
                    Expect(")");
                    return inner;

                case Kind.Operator when token.Text == "[":
                    _position++;
                    var items = new List<Node>();
                    if (!Match(Kind.Operator, "]"))
                    {
                        do
                        {
                            items.Add(MaybeRange(ParseExpression()));
                        }
                        while (Match(Kind.Operator, ","));
                        Expect("]");
                    }

                    return new ArrayOf(items);

                case Kind.Identifier:
                    _position++;
                    if (Match(Kind.Operator, "("))
                    {
                        var args = new List<Node>();
                        if (!Match(Kind.Operator, ")"))
                        {
                            do
                            {
                                args.Add(MaybeRange(ParseExpression()));
                            }
                            while (Match(Kind.Operator, ","));
                            Expect(")");
                        }

                        return new Call(token.Text, args);
                    }

                    return new Name(token.Text);

                default:
                    throw new FormatException($"Unexpected '{token.Text}'.");
            }
        }
    }

    // ---- Interpreter ------------------------------------------------------------------

    /// <summary>Evaluates a syntax tree for one row; local variables live as long as it does.</summary>
    private sealed class Interpreter(FormulaContext context)
    {
        private readonly Dictionary<string, object?> _locals = new(StringComparer.OrdinalIgnoreCase);

        private CultureInfo Culture => context.Culture ?? CultureInfo.CurrentCulture;

        public object? Run(Node node)
        {
            try
            {
                return Eval(node);
            }
            catch (ExitLoop)
            {
                throw new FormatException("'exit' outside a loop.");
            }
        }

        private object? Eval(Node node) => node switch
        {
            Literal literal => literal.Value,
            Reference reference => Resolve(reference.Text, context),
            Name name => NameValue(name.Text),
            Unary unary => EvalUnary(unary),
            Binary binary => EvalBinary(binary),
            Call call => EvalCall(call),
            ArrayOf array => array.Items.Select(Eval).ToList(),
            RangeOf range => new FormulaRange(Eval(range.From), Eval(range.To), range.FromIncluded, range.ToIncluded),
            If branch => Truthy(Eval(branch.Condition))
                ? Eval(branch.Then)
                : branch.Else is not null ? Eval(branch.Else) : DefaultLike(branch.Then),
            Select select => EvalSelect(select),
            Assign assign => EvalAssign(assign),
            Declare declare => EvalDeclare(declare),
            Sequence sequence => sequence.Statements.Aggregate((object?)null, (_, statement) => Eval(statement)),
            For loop => EvalFor(loop),
            While loop => EvalWhile(loop),
            Exit => throw new ExitLoop(),
            Index index => EvalIndex(index),
            NoOp => null,
            Invalid invalid => throw new FormatException(invalid.Message),
            _ => throw new FormatException("Unsupported formula."),
        };

        // An if without else gives its branch type's default: "" for text, 0 for a number.
        /// <summary>
        /// The value of an <c>if</c> without <c>else</c> whose condition fails: the default of
        /// the type the <c>then</c> branch has, as in Crystal (0 for a number, so that
        /// <c>{@income} + {@expenses}</c> still adds up when one of them is not taken).
        /// </summary>
        private object? DefaultLike(Node then) => then switch
        {
            Literal { Value: string } => "",
            Literal { Value: decimal } => 0m,
            Literal { Value: bool } => false,
            Reference reference => DefaultOf(ReferenceSample(reference.Text)),
            Binary { Op: "*" or "/" or "\\" or "mod" or "%" or "^" } => 0m,
            Binary { Op: "&" } => "",
            Binary { Op: "=" or "<>" or "<" or ">" or "<=" or ">=" or "in" or "like" or "startswith" or "and" or "or" or "xor" } => false,
            Binary { Op: "+" or "-" } binary => DefaultLike(binary.Left) ?? DefaultLike(binary.Right),
            Unary { Op: "not" } => false,
            Unary unary => DefaultLike(unary.Operand),
            If branch => DefaultLike(branch.Then) ?? (branch.Else is null ? null : DefaultLike(branch.Else)),
            Sequence { Statements.Count: > 0 } sequence => DefaultLike(sequence.Statements[^1]),
            Call call => DefaultOfCall(call.Function),
            _ => null,
        };

        /// <summary>The default of a function's result type, for the functions whose type is fixed.</summary>
        private static object? DefaultOfCall(string function) => function.ToLowerInvariant() switch
        {
            "totext" or "cstr" or "left" or "right" or "mid" or "trim" or "trimleft" or "trimright" or "ltrim" or "rtrim"
                or "uppercase" or "ucase" or "lowercase" or "lcase" or "propercase" or "replace" or "space"
                or "replicatestring" or "strreverse" or "chr" or "chrw" or "join" => "",
            "sum" or "average" or "count" or "distinctcount" or "abs" or "round" or "truncate" or "len" or "length"
                or "val" or "tonumber" or "cdbl" or "instr" or "instrrev" or "remainder" or "int" or "fix" or "sgn"
                or "sqr" or "exp" or "log" or "asc" or "ascw" or "year" or "month" or "day" or "hour" or "minute"
                or "second" or "dayofweek" or "datediff" or "recordnumber" or "pagenumber" or "totalpagecount" => 0m,
            "isnull" or "isnumeric" or "isdate" or "onfirstrecord" or "onlastrecord" or "previousisnull" or "nextisnull" => false,
            _ => null,
        };

        private static object? DefaultOf(object? sample) => sample switch
        {
            string => "",
            bool => false,
            decimal or int or long or short or byte or sbyte or ushort or uint or ulong or double or float => 0m,
            _ => null,
        };

        /// <summary>
        /// A value with the type a reference has, without choosing it: the formula's own value
        /// on this row (when nothing assigns variables), a parameter's value, or a value of the
        /// field's column.
        /// </summary>
        private object? ReferenceSample(string reference)
        {
            if (reference.StartsWith('@'))
            {
                return context.Definition is not null && !Assigns(context.Definition) ? Resolve(reference, context) : null;
            }

            if (reference.StartsWith('?'))
            {
                return Resolve(reference, context);
            }

            if (reference.StartsWith('#'))
            {
                return 0m;
            }

            int dot = reference.LastIndexOf('.');
            return ColumnSample(FindColumn(context.Data, dot >= 0 ? reference[(dot + 1)..] : reference));
        }

        /// <summary>The column's type as a value: its declared type, or its first value when it holds any type.</summary>
        private static object? ColumnSample(DataColumn? column)
        {
            if (column is null)
            {
                return null;
            }

            if (column.DataType != typeof(object))
            {
                return column.DataType == typeof(string) ? "" : column.DataType == typeof(bool) ? false
                    : column.DataType == typeof(DateTime) ? null : 0m;
            }

            const string key = "rpt.sample";
            if (!column.ExtendedProperties.ContainsKey(key))
            {
                column.ExtendedProperties[key] = column.Table!.Rows.Cast<DataRow>()
                    .Select(r => r[column]).FirstOrDefault(v => v is not DBNull);
            }

            return column.ExtendedProperties[key];
        }

        private object? NameValue(string name)
        {
            if (_locals.TryGetValue(name, out object? local))
            {
                return local;
            }

            if (context.Variables.Values.TryGetValue(name, out object? global))
            {
                return global;
            }

            int rows = context.Data?.Rows.Count ?? 0;
            return name.ToLowerInvariant() switch
            {
                "true" => true,
                "false" => false,
                "null" => null,
                "pagenumber" => (decimal)(context.PageNumber ?? 1),
                "totalpagecount" => (decimal)(context.PageCount ?? context.PageNumber ?? 1),
                "pagenofm" => $"Page {context.PageNumber ?? 1} of {context.PageCount ?? context.PageNumber ?? 1}",
                "recordnumber" => (decimal)(context.Row + 1),
                "onfirstrecord" => context.Row == 0,
                "onlastrecord" => rows == 0 || context.Row >= rows - 1,
                "currentfieldvalue" => context.CurrentFieldValue,
                "defaultattribute" => null,
                "currentdate" or "printdate" or "datadate" or "today" => DateTime.Today,
                "currentdatetime" or "printdatetime" or "datadatetime" => DateTime.Now,
                "currenttime" or "printtime" or "datatime" => DateTime.Now.TimeOfDay,
                "pi" => (decimal)Math.PI,
                "crblack" => 0m,
                "crmaroon" => 128m,
                "crgreen" => 32768m,
                "crolive" => 32896m,
                "crnavy" => 8388608m,
                "crpurple" => 8388736m,
                "crteal" => 8421376m,
                "crgray" or "crgrey" => 8421504m,
                "crsilver" => 12632256m,
                "crred" => 255m,
                "crlime" => 65280m,
                "cryellow" => 65535m,
                "crblue" => 16711680m,
                "crfuchsia" => 16711935m,
                "craqua" => 16776960m,
                "crwhite" => 16777215m,
                "crnocolor" => -1m,
                "crsunday" => 1m,
                "crmonday" => 2m,
                "crtuesday" => 3m,
                "crwednesday" => 4m,
                "crthursday" => 5m,
                "crfriday" => 6m,
                "crsaturday" => 7m,
                "crdefaultalign" => 0m,
                "crleftalign" => 1m,
                "crcenteredalign" => 2m,
                "crrightalign" => 3m,
                "crjustified" => 4m,
                "crnoline" => 0m,
                "crsingleline" => 1m,
                "crdoubleline" => 2m,
                "crdashedline" => 3m,
                "crdottedline" => 4m,
                _ => throw new FormatException($"Unknown name '{name}'."),
            };
        }

        private object? EvalUnary(Unary unary)
        {
            object? value = Eval(unary.Operand);
            return unary.Op switch
            {
                "not" => !Truthy(value),
                "-" => Numeric(value) is { } n ? -n : null,
                _ => value,
            };
        }

        private object? EvalBinary(Binary binary)
        {
            switch (binary.Op)
            {
                case "and":
                    return Truthy(Eval(binary.Left)) && Truthy(Eval(binary.Right));
                case "or":
                    return Truthy(Eval(binary.Left)) || Truthy(Eval(binary.Right));
            }

            object? left = Eval(binary.Left);
            object? right = Eval(binary.Right);

            // Only arithmetic needs the operands as numbers; reading text as one is not free.
            decimal? a = null, b = null;
            if (binary.Op is "*" or "/" or "\\" or "mod" or "%" or "^")
            {
                a = Numeric(left);
                b = Numeric(right);
            }

            return binary.Op switch
            {
                "xor" => Truthy(left) ^ Truthy(right),
                "=" => Equal(left, right),
                "<>" => !Equal(left, right),
                "<" => left is not null && right is not null && Compare(left, right) < 0,
                ">" => left is not null && right is not null && Compare(left, right) > 0,
                "<=" => left is not null && right is not null && Compare(left, right) <= 0,
                ">=" => left is not null && right is not null && Compare(left, right) >= 0,
                "in" => In(left, right),
                "like" => AnyOf(right, pattern => Like(Text(left), Text(pattern))),
                "startswith" => AnyOf(right, prefix => Text(left).StartsWith(Text(prefix), StringComparison.Ordinal)),
                "&" => Text(left) + Text(right),
                "+" => Add(left, right),
                "-" => Subtract(left, right),
                "*" => a is { } x && b is { } y ? x * y : null,
                "/" => a is { } x2 && b is { } y2 && y2 != 0 ? x2 / y2 : null,
                "\\" => a is { } x3 && b is { } y3 && y3 != 0 ? decimal.Truncate(x3 / y3) : null,
                "mod" => a is { } x4 && b is { } y4 && y4 != 0 ? x4 % y4 : null,
                "%" => a is { } x5 && b is { } y5 && y5 != 0 ? x5 / y5 * 100 : null,
                "^" => a is { } x6 && b is { } y6 ? ToDecimal(Math.Pow((double)x6, (double)y6)) : null,
                _ => throw new FormatException($"Unsupported operator '{binary.Op}'."),
            };
        }

        private static bool AnyOf(object? candidates, Func<object?, bool> test) =>
            candidates is List<object?> list ? list.Any(test) : test(candidates);

        private static bool In(object? value, object? set) => set switch
        {
            List<object?> list => list.Any(item => item is FormulaRange range ? range.Contains(value) : Equal(value, item)),
            FormulaRange range => range.Contains(value),
            string text when value is string part => text.Contains(part, StringComparison.Ordinal),
            _ => Equal(value, set),
        };

        private static bool Like(string text, string pattern)
        {
            string regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return Regex.IsMatch(text, regex, RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        }

        private object? Add(object? left, object? right)
        {
            if (left is DateTime date && Numeric(right) is { } days)
            {
                return date.AddDays((double)days);
            }

            if (left is DateTime day && right is TimeSpan time)
            {
                return day.Date + time;
            }

            // Numeric when both sides are numbers (codes with a leading zero stay text).
            if (Numeric(left) is { } a && Numeric(right) is { } b && !LooksLikeCode(left) && !LooksLikeCode(right))
            {
                return a + b;
            }

            return left is string || right is string ? Text(left) + Text(right) : null;
        }

        private static object? Subtract(object? left, object? right)
        {
            if (left is DateTime a && right is DateTime b)
            {
                return (decimal)(a - b).TotalDays;
            }

            if (left is DateTime date && Numeric(right) is { } days)
            {
                return date.AddDays(-(double)days);
            }

            if (left is TimeSpan ta && right is TimeSpan tb)
            {
                return (decimal)(ta - tb).TotalSeconds;
            }

            return Numeric(left) is { } x && Numeric(right) is { } y ? x - y : null;
        }

        private static bool LooksLikeCode(object? value) =>
            value is string text && text.Length > 1 && text[0] == '0' && char.IsDigit(text[1]);

        private object? EvalSelect(Select select)
        {
            object? selector = Eval(select.Selector);
            foreach ((IReadOnlyList<Node> labels, Node value) in select.Cases)
            {
                if (labels.Any(label => Eval(label) is var item && (item is FormulaRange range ? range.Contains(selector) : Equal(selector, item))))
                {
                    return Eval(value);
                }
            }

            return select.Default is not null ? Eval(select.Default) : null;
        }

        private Dictionary<string, object?> StoreOf(string variable) =>
            _locals.ContainsKey(variable) ? _locals : context.Variables.Values;

        private object? EvalAssign(Assign assign)
        {
            object? value = Eval(assign.Value);
            Dictionary<string, object?> store = StoreOf(assign.Variable);
            if (assign.Index is null)
            {
                store[assign.Variable] = value;
                return value;
            }

            int position = (int)(Numeric(Eval(assign.Index)) ?? 0);
            if (!store.TryGetValue(assign.Variable, out object? current) || current is not List<object?> list ||
                position < 1 || position > list.Count)
            {
                throw new FormatException($"Index {position} is outside the array '{assign.Variable}'.");
            }

            list[position - 1] = value;
            return value;
        }

        private object? EvalDeclare(Declare declare)
        {
            bool local = string.Equals(declare.Scope, "Local", StringComparison.OrdinalIgnoreCase);
            Dictionary<string, object?> store = local ? _locals : context.Variables.Values;
            if (declare.Value is not null)
            {
                object? value = Eval(declare.Value);
                store[declare.Variable] = value;
                return value;
            }

            // Declaring a global again keeps the value it already has.
            if (!store.TryGetValue(declare.Variable, out object? existing))
            {
                existing = declare.IsArray ? new List<object?>() : DefaultOf(declare.Type);
                store[declare.Variable] = existing;
            }

            return existing;
        }

        private static object? DefaultOf(string type) => type.ToLowerInvariant() switch
        {
            "numbervar" or "currencyvar" => 0m,
            "stringvar" => "",
            "booleanvar" => false,
            "timevar" => TimeSpan.Zero,
            _ => null,
        };

        private object? EvalFor(For loop)
        {
            Dictionary<string, object?> store = StoreOf(loop.Variable);
            decimal step = loop.Step is null ? 1 : Numeric(Eval(loop.Step)) ?? 1;
            if (step == 0)
            {
                throw new FormatException("A for loop's step cannot be 0.");
            }

            store[loop.Variable] = Numeric(Eval(loop.From)) ?? 0;
            decimal to = Numeric(Eval(loop.To)) ?? 0;
            for (int iteration = 0; ; iteration++)
            {
                decimal current = Numeric(store[loop.Variable]) ?? 0;
                if (step > 0 ? current > to : current < to)
                {
                    return null;
                }

                Guard(iteration);
                try
                {
                    Eval(loop.Body);
                }
                catch (ExitLoop)
                {
                    return null;
                }

                store[loop.Variable] = (Numeric(store[loop.Variable]) ?? 0) + step;
            }
        }

        private object? EvalWhile(While loop)
        {
            for (int iteration = 0; ; iteration++)
            {
                if (loop.TestFirst && !Truthy(Eval(loop.Condition)))
                {
                    return null;
                }

                Guard(iteration);
                try
                {
                    Eval(loop.Body);
                }
                catch (ExitLoop)
                {
                    return null;
                }

                if (!loop.TestFirst && !Truthy(Eval(loop.Condition)))
                {
                    return null;
                }
            }
        }

        private static void Guard(int iteration)
        {
            if (iteration >= MaxIterations)
            {
                throw new FormatException("A loop ran too long.");
            }
        }

        private object? EvalIndex(Index index)
        {
            object? target = Eval(index.Target);
            int position = (int)(Numeric(Eval(index.Position)) ?? 0);
            return target switch
            {
                List<object?> list when position >= 1 && position <= list.Count => list[position - 1],
                string text when position >= 1 && position <= text.Length => text[position - 1].ToString(),
                string => "",
                null => null,
                _ => throw new FormatException($"Index {position} is outside the array."),
            };
        }

        // ---- Functions ----------------------------------------------------------------

        private object? EvalCall(Call call)
        {
            string name = call.Function.ToLowerInvariant();
            IReadOnlyList<Node> nodes = call.Args;

            // Functions that read a field on other rows take the reference itself.
            switch (name)
            {
                case "sum" or "average" or "avg" or "maximum" or "max" or "minimum" or "min" or "count" or "distinctcount"
                    when nodes.Count > 0 && nodes[0] is Reference reference:
                    return AggregateReference(AggregateOf(name), reference.Text);
                case "previous" or "next" or "previousvalue" or "nextvalue" or "previousisnull" or "nextisnull"
                    when nodes.Count > 0 && nodes[0] is Reference other:
                    int row = context.Row + (name.StartsWith("previous", StringComparison.Ordinal) ? -1 : 1);
                    object? neighbour = row < 0 || row >= (context.Data?.Rows.Count ?? 0) ? null : AtRow(row, other.Text);
                    return name.EndsWith("isnull", StringComparison.Ordinal) ? neighbour is null : neighbour;
                case "evaluateafter":
                    return null;
                case "iif":
                    return Truthy(nodes.Count > 0 ? Eval(nodes[0]) : null)
                        ? (nodes.Count > 1 ? Eval(nodes[1]) : null)
                        : (nodes.Count > 2 ? Eval(nodes[2]) : null);
            }

            List<object?> args = nodes.Select(Eval).ToList();
            object? Arg(int i) => i < args.Count ? args[i] : null;
            string S(int i) => Text(Arg(i));
            decimal N(int i, decimal fallback = 0) => Numeric(Arg(i)) ?? fallback;
            int I(int i, int fallback = 0) => (int)(Numeric(Arg(i)) ?? fallback);

            switch (name)
            {
                case "sum" or "average" or "avg" or "maximum" or "max" or "minimum" or "min" or "count" or "distinctcount":
                    return Aggregate(AggregateOf(name), args.Count == 1 && Arg(0) is List<object?> values ? values : args);
                case "ubound":
                    return Arg(0) is List<object?> array ? array.Count : 0m;
                case "isnull":
                    return Arg(0) is null;
                case "choose":
                    return I(0) >= 1 && I(0) < args.Count ? Arg(I(0)) : null;
                case "switch":
                    for (int i = 0; i + 1 < args.Count; i += 2)
                    {
                        if (Truthy(args[i]))
                        {
                            return args[i + 1];
                        }
                    }

                    return null;
                case "color" or "rgb":
                    return N(0) + N(1) * 256 + N(2) * 65536;
                case "groupname":
                    return Text(Arg(0));

                // Text.
                case "mid":
                    return Mid(S(0), N(1, 1), args.Count > 2 ? N(2) : null);
                case "left":
                    return S(0)[..Math.Clamp(I(1), 0, S(0).Length)];
                case "right":
                    return S(0)[Math.Max(0, S(0).Length - Math.Clamp(I(1), 0, S(0).Length))..];
                case "length" or "len":
                    return (decimal)S(0).Length;
                case "uppercase" or "ucase":
                    return S(0).ToUpperInvariant();
                case "lowercase" or "lcase":
                    return S(0).ToLowerInvariant();
                case "propercase":
                    return ProperCase(S(0));
                case "trim":
                    return S(0).Trim();
                case "ltrim" or "trimleft":
                    return S(0).TrimStart();
                case "rtrim" or "trimright":
                    return S(0).TrimEnd();
                case "space":
                    return new string(' ', Math.Max(0, I(0)));
                case "replicatestring":
                    return string.Concat(Enumerable.Repeat(S(0), Math.Max(0, I(1))));
                case "strreverse":
                    return new string(S(0).Reverse().ToArray());
                case "replace":
                    return Replace(S(0), S(1), S(2), args.Count > 3 ? I(3, 1) : 1, args.Count > 4 ? I(4, -1) : -1, args.Count > 5 && I(5) == 1);
                case "instr":
                    return InStr(args, reverse: false);
                case "instrrev":
                    return InStr(args, reverse: true);
                case "strcmp":
                    return (decimal)Math.Sign(string.Compare(S(0), S(1), args.Count > 2 && I(2) == 1 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                case "split":
                    return S(0).Split(args.Count > 1 ? S(1) : " ").Select(part => (object?)part).ToList();
                case "join":
                    return Arg(0) is List<object?> parts ? string.Join(args.Count > 1 ? S(1) : " ", parts.Select(Text)) : S(0);
                case "chr" or "chrw":
                    return ((char)I(0)).ToString();
                case "asc" or "ascw":
                    return S(0).Length > 0 ? (decimal)S(0)[0] : 0m;
                case "isnumeric" or "numerictext":
                    return decimal.TryParse(S(0), NumberStyles.Number, CultureInfo.InvariantCulture, out _);
                case "val":
                    return Val(S(0));
                case "totext" or "cstr":
                    return ToText(args);

                // Numbers.
                case "tonumber" or "cdbl" or "ccur" or "cint":
                    return Arg(0) is bool flag ? (flag ? 1m : 0m) : Numeric(Arg(0)) ?? Val(S(0));
                case "abs":
                    return Numeric(Arg(0)) is { } abs ? Math.Abs(abs) : null;
                case "round":
                    return Numeric(Arg(0)) is { } round ? Math.Round(round, Math.Clamp(I(1), 0, 28), MidpointRounding.AwayFromZero) : null;
                case "truncate" or "fix":
                    return Numeric(Arg(0)) is { } whole ? Truncate(whole, I(1)) : null;
                case "int":
                    return Numeric(Arg(0)) is { } floor ? Math.Floor(floor) : null;
                case "remainder":
                    return Numeric(Arg(0)) is { } dividend && Numeric(Arg(1)) is { } divisor && divisor != 0 ? dividend % divisor : null;
                case "sgn":
                    return Numeric(Arg(0)) is { } sign ? (decimal)Math.Sign(sign) : null;
                case "sqr":
                    return Numeric(Arg(0)) is { } root && root >= 0 ? ToDecimal(Math.Sqrt((double)root)) : null;
                case "exp":
                    return Numeric(Arg(0)) is { } power ? ToDecimal(Math.Exp((double)power)) : null;
                case "log":
                    return Numeric(Arg(0)) is { } log && log > 0 ? ToDecimal(Math.Log((double)log)) : null;

                // Dates and times.
                case "cdate" or "datevalue" or "date":
                    return args.Count >= 3 ? DateSerial(I(0), I(1), I(2)) : DateOf(Arg(0))?.Date;
                case "cdatetime" or "datetimevalue" or "datetime":
                    return args.Count >= 3
                        ? DateSerial(I(0), I(1), I(2)).Add(new TimeSpan(I(3), I(4), I(5)))
                        : args.Count == 2 && DateOf(Arg(0)) is { } on ? on.Date + (TimeOf(Arg(1)) ?? TimeSpan.Zero) : DateOf(Arg(0));
                case "ctime" or "timevalue" or "time":
                    return args.Count >= 3 ? new TimeSpan(I(0), I(1), I(2)) : TimeOf(Arg(0));
                case "dateserial":
                    return DateSerial(I(0), I(1), I(2));
                case "timeserial":
                    return new TimeSpan(I(0), I(1), I(2));
                case "year":
                    return DateOf(Arg(0))?.Year;
                case "month":
                    return DateOf(Arg(0))?.Month;
                case "day":
                    return DateOf(Arg(0))?.Day;
                case "hour":
                    return TimeOf(Arg(0))?.Hours;
                case "minute":
                    return TimeOf(Arg(0))?.Minutes;
                case "second":
                    return TimeOf(Arg(0))?.Seconds;
                case "dayofweek" or "weekday":
                    return DateOf(Arg(0)) is { } weekday ? (decimal)(((int)weekday.DayOfWeek - (args.Count > 1 && I(1) > 0 ? I(1) - 1 : 0) + 7) % 7 + 1) : null;
                case "weekdayname":
                    return I(0) is >= 1 and <= 7
                        ? (args.Count > 1 && Truthy(Arg(1)) ? Culture.DateTimeFormat.AbbreviatedDayNames : Culture.DateTimeFormat.DayNames)[I(0) - 1]
                        : null;
                case "monthname":
                    return I(0) is >= 1 and <= 12
                        ? (args.Count > 1 && Truthy(Arg(1)) ? Culture.DateTimeFormat.AbbreviatedMonthNames : Culture.DateTimeFormat.MonthNames)[I(0) - 1]
                        : null;
                case "dateadd":
                    return DateOf(Arg(2)) is { } start ? DateAdd(S(0), I(1), start) : null;
                case "datediff":
                    return DateOf(Arg(1)) is { } first && DateOf(Arg(2)) is { } second ? DateDiff(S(0), first, second) : null;
                case "isdate" or "isdatetime":
                    return DateOf(Arg(0)) is not null;
                case "istime":
                    return TimeOf(Arg(0)) is not null;
                case "currentdate" or "today":
                    return DateTime.Today;
                case "currentdatetime":
                    return DateTime.Now;
            }

            throw new FormatException($"Unsupported function '{call.Function}'.");
        }

        private static RptAggregate AggregateOf(string name) => name switch
        {
            "maximum" or "max" => RptAggregate.Maximum,
            "minimum" or "min" => RptAggregate.Minimum,
            "sum" => RptAggregate.Sum,
            "average" or "avg" => RptAggregate.Average,
            "count" => RptAggregate.Count,
            _ => RptAggregate.DistinctCount,
        };

        /// <summary>Aggregates one field reference over the group's rows (or the whole report).</summary>
        private object? AggregateReference(RptAggregate function, string reference)
        {
            IEnumerable<int> rows = context.Scope
                ?? (context.Data is null ? [context.Row] : Enumerable.Range(0, context.Data.Rows.Count));
            return Aggregate(function, rows.Select(row => AtRow(row, reference)).ToList());
        }

        private object? AtRow(int row, string reference)
        {
            int saved = context.Row;
            context.Row = row;
            try
            {
                return Resolve(reference, context);
            }
            finally
            {
                context.Row = saved;
            }
        }

        /// <summary>
        /// A value as ToText gives it with no format: numbers with two decimals and thousands
        /// separators, dates in the host's short date pattern.
        /// </summary>
        private string Text(object? value) => value switch
        {
            null => "",
            string text => text,
            DateTime date => date.TimeOfDay == TimeSpan.Zero
                ? date.ToString(Culture.DateTimeFormat.ShortDatePattern, Culture)
                : date.ToString(Culture.DateTimeFormat.ShortDatePattern + " " + Culture.DateTimeFormat.LongTimePattern, Culture),
            TimeSpan time => DateTime.Today.Add(time).ToString(Culture.DateTimeFormat.LongTimePattern, Culture),
            bool flag => flag ? "True" : "False",
            List<object?> list => string.Join(", ", list.Select(Text)),
            _ when Numeric(value) is { } number => number.ToString("#,##0.00", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
        };

        /// <summary>
        /// ToText(x), ToText(number, decimals[, thousands separator[, decimal separator]]),
        /// ToText(value, "format") and ToText(boolean, "true text", "false text").
        /// </summary>
        private string ToText(List<object?> args)
        {
            object? value = args.Count > 0 ? args[0] : null;
            if (args.Count < 2)
            {
                return Text(value);
            }

            object? second = args[1];
            if (value is bool flag)
            {
                return flag ? Text(second) : Text(args.Count > 2 ? args[2] : "");
            }

            if (value is DateTime or TimeSpan && second is string dateFormat)
            {
                DateTime when = value is TimeSpan time ? DateTime.Today.Add(time) : (DateTime)value;
                return when.ToString(dateFormat.Length == 1 ? "%" + dateFormat : dateFormat, Culture);
            }

            if (Numeric(value) is not { } number)
            {
                return Text(value);
            }

            if (second is string numberFormat)
            {
                return number.ToString(numberFormat, CultureInfo.InvariantCulture);
            }

            int decimals = Math.Clamp((int)(Numeric(second) ?? 2), 0, 28);
            string formatted = Math.Round(number, decimals, MidpointRounding.AwayFromZero)
                .ToString("#,##0" + (decimals > 0 ? "." + new string('0', decimals) : ""), CultureInfo.InvariantCulture);
            string thousands = args.Count > 2 ? Text(args[2]) : ",";
            string point = args.Count > 3 ? Text(args[3]) : ".";
            return formatted.Replace(",", "\u0001").Replace(".", point).Replace("\u0001", thousands);
        }

        private static string ProperCase(string text)
        {
            var result = new StringBuilder(text.Length);
            bool start = true;
            foreach (char c in text)
            {
                result.Append(start ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c));
                start = !char.IsLetterOrDigit(c) && c != '\'';
            }

            return result.ToString();
        }

        private static string Replace(string text, string find, string replacement, int start, int count, bool ignoreCase)
        {
            if (find.Length == 0)
            {
                return text;
            }

            int from = Math.Clamp(start - 1, 0, text.Length);
            var result = new StringBuilder(text[..from]);
            StringComparison comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            int done = 0;
            while (from < text.Length)
            {
                int at = count >= 0 && done >= count ? -1 : text.IndexOf(find, from, comparison);
                if (at < 0)
                {
                    result.Append(text, from, text.Length - from);
                    break;
                }

                result.Append(text, from, at - from).Append(replacement);
                from = at + find.Length;
                done++;
            }

            return result.ToString();
        }

        private decimal InStr(List<object?> args, bool reverse)
        {
            // InStr([start,] text, find[, compare]); InStrRev(text, find[, start[, compare]]).
            bool hasStart = !reverse && args.Count > 2 && Numeric(args[0]) is not null && args[0] is not string;
            string text = Text(args.Count > (hasStart ? 1 : 0) ? args[hasStart ? 1 : 0] : null);
            string find = Text(args.Count > (hasStart ? 2 : 1) ? args[hasStart ? 2 : 1] : null);
            if (find.Length == 0)
            {
                return 0;
            }

            if (reverse)
            {
                int end = args.Count > 2 && Numeric(args[2]) is { } from && from > 0 ? Math.Min((int)from, text.Length) : text.Length;
                return text[..end].LastIndexOf(find, StringComparison.Ordinal) + 1;
            }

            int begin = hasStart ? Math.Max(0, (int)(Numeric(args[0]) ?? 1) - 1) : 0;
            return begin >= text.Length ? 0 : text.IndexOf(find, begin, StringComparison.Ordinal) + 1;
        }

        private static object? Mid(string text, decimal start, decimal? length)
        {
            int from = Math.Clamp((int)start - 1, 0, text.Length);
            if (length is null)
            {
                return text[from..];
            }

            int count = Math.Clamp((int)length.Value, 0, text.Length - from);
            return text.Substring(from, count);
        }

        private static decimal Val(string text)
        {
            Match match = Regex.Match(text.TrimStart(), @"^[+-]?(\d+\.?\d*|\.\d+)");
            return match.Success ? decimal.Parse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
        }

        private static decimal Truncate(decimal value, int decimals)
        {
            decimal scale = (decimal)Math.Pow(10, Math.Clamp(decimals, 0, 20));
            return decimal.Truncate(value * scale) / scale;
        }

        private static decimal? ToDecimal(double value) =>
            double.IsFinite(value) && Math.Abs(value) < 7.9e28 ? (decimal)value : null;

        private static DateTime DateSerial(int year, int month, int day)
        {
            // Out-of-range months and days roll over, as in Crystal.
            DateTime first = new(Math.Clamp(year, 1, 9999), 1, 1);
            return first.AddMonths(month - 1).AddDays(day - 1);
        }

        private DateTime? DateOf(object? value) => value switch
        {
            DateTime date => date,
            null => null,
            _ when Numeric(value) is not null => null,
            _ => DateTime.TryParse(Text(value), Culture, DateTimeStyles.None, out DateTime parsed) ||
                DateTime.TryParse(Text(value), CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed)
                ? parsed
                : null,
        };

        private TimeSpan? TimeOf(object? value) => value switch
        {
            TimeSpan time => time,
            DateTime date => date.TimeOfDay,
            null => null,
            _ => DateTime.TryParse(Text(value), Culture, DateTimeStyles.None, out DateTime parsed) ? parsed.TimeOfDay : null,
        };

        private static DateTime DateAdd(string interval, int count, DateTime date) => interval.ToLowerInvariant() switch
        {
            "yyyy" => date.AddYears(count),
            "q" => date.AddMonths(3 * count),
            "m" => date.AddMonths(count),
            "ww" => date.AddDays(7 * count),
            "h" => date.AddHours(count),
            "n" => date.AddMinutes(count),
            "s" => date.AddSeconds(count),
            _ => date.AddDays(count),
        };

        private static decimal DateDiff(string interval, DateTime first, DateTime second) => interval.ToLowerInvariant() switch
        {
            "yyyy" => second.Year - first.Year,
            "q" => (second.Year - first.Year) * 4 + (second.Month - 1) / 3 - (first.Month - 1) / 3,
            "m" => (second.Year - first.Year) * 12 + second.Month - first.Month,
            "ww" or "w" => (decimal)Math.Floor((second.Date - first.Date).TotalDays / 7),
            "h" => (decimal)Math.Floor((second - first).TotalHours),
            "n" => (decimal)Math.Floor((second - first).TotalMinutes),
            "s" => (decimal)Math.Floor((second - first).TotalSeconds),
            _ => (decimal)(second.Date - first.Date).TotalDays,
        };
    }
}
