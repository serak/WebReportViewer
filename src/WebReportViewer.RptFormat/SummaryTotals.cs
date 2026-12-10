using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Summary totals over a data table, worked out once and reused. A report prints the same
/// total more than once (it is measured, then drawn), several totals often sum the same
/// formula, and a running total in a detail row covers every row before it; done naively,
/// a large report evaluates its formulas millions of times. Each table keeps a formula's value
/// per row, a plain total per group, and a running total's value after each row. Any change
/// to the table clears what it kept.
/// </summary>
internal sealed class SummaryTotals
{
    private static readonly ConditionalWeakTable<DataTable, SummaryTotals> Tables = new();
    private static readonly object AllRows = new();
    private static readonly object NotYet = new();
    private static readonly object Working = new();

    private readonly DataTable _data;
    private readonly ConditionalWeakTable<RptDefinition, Kept> _byDefinition = new();
    private readonly Lock _gate = new();
    private DataRow[]? _rows;

    private SummaryTotals(DataTable data)
    {
        _data = data;
        data.RowChanged += (_, _) => Clear();
        data.RowDeleted += (_, _) => Clear();
        data.ColumnChanged += (_, _) => Clear();
        data.TableCleared += (_, _) => Clear();
        data.Columns.CollectionChanged += (_, _) => Clear();
    }

    /// <summary>What is kept for one report definition over this table.</summary>
    private sealed class Kept
    {
        public Dictionary<string, object?[]> FormulaValues { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<(RptSummary Summary, object Scope), object?> Totals { get; } = new(ScopeComparer.Instance);

        public Dictionary<(RptSummary Summary, object Scope), RunningTotal> Running { get; } = new(ScopeComparer.Instance);

        public Dictionary<string, SharedValues> Shared { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<int, List<int>?[]> GroupScopes { get; } = [];
    }

    /// <summary>
    /// The rows a running total covers, up to the row it is printed with: from the start of the
    /// report when it never resets, or from the start of the group whose change resets it. Null
    /// means every row. A total whose reset condition was not read covers the rows it is placed
    /// with (<paramref name="placed"/>).
    /// </summary>
    public IReadOnlyList<int>? RunningScope(RptSummary summary, int row, IReadOnlyList<int>? placed, RptDefinition definition)
    {
        switch (summary.Reset)
        {
            case { Kind: RptTotalConditionKind.None }:
                return null;
            case { Kind: RptTotalConditionKind.OnChangeOfGroup, Group: int level } when level >= 0 && level < definition.Groups.Count:
                List<int>?[]? scopes;
                lock (_gate)
                {
                    _byDefinition.GetValue(definition, _ => new Kept()).GroupScopes.TryGetValue(level, out scopes);
                }

                if (scopes is null)
                {
                    // Worked out outside the lock: grouping on a formula reads kept values.
                    scopes = RptPageLayout.GroupScopes(definition, _data, level);
                    lock (_gate)
                    {
                        Kept kept = _byDefinition.GetValue(definition, _ => new Kept());
                        if (!kept.GroupScopes.TryAdd(level, scopes))
                        {
                            scopes = kept.GroupScopes[level];
                        }
                    }
                }

                return row >= 0 && row < scopes.Length && scopes[row] is { } scope ? scope : placed;
            default:
                return placed;
        }
    }

    /// <summary>
    /// A running total over a scope's rows (in index order). It keeps the total every
    /// <see cref="Step"/> rows and adds the few rows after the last one when asked: a total
    /// after every row would hold tens of millions of values on a large report.
    /// </summary>
    private sealed class RunningTotal(int[] rows, Accumulator[] checkpoints, object?[]? after = null)
    {
        public const int Step = 64;

        public int[] Rows { get; } = rows;

        public object? After(int at, Func<int, object?> value)
        {
            if (after is not null)
            {
                return after[at];
            }

            Accumulator total = checkpoints[at / Step].Copy();
            for (int i = at / Step * Step; i <= at; i++)
            {
                total.Add(value(Rows[i]));
            }

            return total.Result;
        }
    }

    /// <summary>
    /// One instance of each repeated value a formula gives (its group names, codes and zeros),
    /// up to a limit, so that keeping a value per row of a large report stays small.
    /// </summary>
    private sealed class SharedValues
    {
        private const int Limit = 1 << 16;
        private readonly Dictionary<string, object> _texts = new(StringComparer.Ordinal);
        private readonly Dictionary<decimal, object> _numbers = new(ExactDecimal.Instance);

        public object? Share(object? value)
        {
            switch (value)
            {
                case string text:
                    if (_texts.TryGetValue(text, out object? shared))
                    {
                        return shared;
                    }

                    if (_texts.Count < Limit)
                    {
                        _texts[text] = text;
                    }

                    return text;
                case decimal number:
                    if (_numbers.TryGetValue(number, out object? boxed))
                    {
                        return boxed;
                    }

                    if (_numbers.Count < Limit)
                    {
                        _numbers[number] = value;
                    }

                    return value;
                default:
                    return value;
            }
        }
    }

    /// <summary>Decimals equal in value and in scale (1.0 and 1.00 print differently).</summary>
    private sealed class ExactDecimal : IEqualityComparer<decimal>
    {
        public static ExactDecimal Instance { get; } = new();

        public bool Equals(decimal x, decimal y) => x == y && x.Scale == y.Scale;

        public int GetHashCode(decimal value) => HashCode.Combine(value, value.Scale);
    }

    /// <summary>Summaries compare by value, scopes (lists of rows) by identity.</summary>
    private sealed class ScopeComparer : IEqualityComparer<(RptSummary Summary, object Scope)>
    {
        public static ScopeComparer Instance { get; } = new();

        public bool Equals((RptSummary Summary, object Scope) x, (RptSummary Summary, object Scope) y) =>
            ReferenceEquals(x.Scope, y.Scope) && x.Summary.Equals(y.Summary);

        public int GetHashCode((RptSummary Summary, object Scope) key) =>
            HashCode.Combine(key.Summary, RuntimeHelpers.GetHashCode(key.Scope));
    }

    public static SummaryTotals For(DataTable data) => Tables.GetValue(data, d => new SummaryTotals(d));

    private void Clear()
    {
        lock (_gate)
        {
            _byDefinition.Clear();
            _rows = null;
        }
    }

    /// <summary>
    /// A summary's total over a scope (null: every row), or over the rows of the scope up to
    /// <paramref name="through"/> (a row index) for a running total. False when the summarized
    /// field is neither a column nor a formula.
    /// </summary>
    public bool TryTotal(RptSummary summary, IReadOnlyList<int>? scope, int? through, RptDefinition definition, out object? total)
    {
        total = null;
        lock (_gate)
        {
            Kept kept = _byDefinition.GetValue(definition, _ => new Kept());
            Func<int, object?>? value = ValueReader(summary, definition, kept);
            if (value is null)
            {
                return false;
            }

            var key = (summary, scope ?? AllRows);
            if (through is not int last)
            {
                if (!kept.Totals.TryGetValue(key, out total))
                {
                    total = Aggregate(summary.Function, Rows(scope), value);
                    kept.Totals[key] = total;
                }

                return true;
            }

            if (!kept.Running.TryGetValue(key, out RunningTotal? running))
            {
                running = RunningTotals(summary.Function, Rows(scope), value);
                kept.Running[key] = running;
            }

            // The rows of the scope are in index order: the total after the last one at or before the cutoff.
            int at = Array.BinarySearch(running.Rows, last);
            at = at >= 0 ? at : ~at - 1;
            total = at >= 0 ? running.After(at, value) : Aggregate(summary.Function, [], value);
            return true;
        }
    }

    /// <summary>A summary's total over some rows, with nothing kept but the formula values.</summary>
    public bool TryTotal(RptSummary summary, IEnumerable<int> rows, RptDefinition definition, out object? total)
    {
        total = null;
        lock (_gate)
        {
            Func<int, object?>? value = ValueReader(summary, definition, _byDefinition.GetValue(definition, _ => new Kept()));
            if (value is null)
            {
                return false;
            }

            int count = _data.Rows.Count;
            total = Aggregate(summary.Function, rows.Where(r => r >= 0 && r < count), value);
        }

        return true;
    }

    /// <summary>
    /// A formula's value on a row, worked out once while the table does not change. Only for
    /// reports whose formulas assign no variables, where a row always gives the same value.
    /// </summary>
    public object? FormulaValue(RptDefinition definition, RptFormula formula, int row)
    {
        lock (_gate)
        {
            Kept kept = _byDefinition.GetValue(definition, _ => new Kept());
            DataRow[] rows = _rows ??= _data.Rows.Cast<DataRow>().ToArray();
            if (!kept.FormulaValues.TryGetValue(formula.Name, out object?[]? values))
            {
                values = new object?[rows.Length];
                Array.Fill(values, NotYet);
                kept.FormulaValues[formula.Name] = values;
            }

            if (row < 0 || row >= values.Length)
            {
                return Evaluate(definition, formula, row);
            }

            return KeptValue(values, row, definition, formula, SharedFor(kept, formula));
        }
    }

    /// <summary>
    /// A kept formula value, worked out on first use. A formula that comes back to itself
    /// (directly or through others) reads null there, as the evaluator's own cycle check does.
    /// </summary>
    private static SharedValues SharedFor(Kept kept, RptFormula formula)
    {
        if (!kept.Shared.TryGetValue(formula.Name, out SharedValues? shared))
        {
            shared = new SharedValues();
            kept.Shared[formula.Name] = shared;
        }

        return shared;
    }

    private object? KeptValue(object?[] values, int row, RptDefinition definition, RptFormula formula, SharedValues shared)
    {
        if (ReferenceEquals(values[row], Working))
        {
            return null;
        }

        if (ReferenceEquals(values[row], NotYet))
        {
            values[row] = Working;
            try
            {
                values[row] = shared.Share(Evaluate(definition, formula, row));
            }
            catch
            {
                values[row] = NotYet;
                throw;
            }
        }

        return values[row];
    }

    private IEnumerable<int> Rows(IReadOnlyList<int>? scope)
    {
        int count = _data.Rows.Count;
        return scope is null ? Enumerable.Range(0, count) : scope.Where(r => r >= 0 && r < count);
    }

    /// <summary>
    /// Reads the summarized field on a row: a column, or a formula worked out once per row.
    /// Called under the lock. Null when the field is neither.
    /// </summary>
    private Func<int, object?>? ValueReader(RptSummary summary, RptDefinition definition, Kept kept)
    {
        // DataTable.Rows[i] walks a tree; an array of the rows is read directly.
        DataRow[] rows = _rows ??= _data.Rows.Cast<DataRow>().ToArray();
        DataColumn? column = _data.Columns.Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, summary.FieldName, StringComparison.OrdinalIgnoreCase));
        if (column is not null)
        {
            return row => rows[row][column] is var value && value is DBNull ? null : value;
        }

        RptFormula? formula = FormulaEvaluator.FormulaNamed(definition, summary.FieldName.TrimStart('@'));
        if (formula is null)
        {
            return null;
        }

        if (!kept.FormulaValues.TryGetValue(formula.Name, out object?[]? values))
        {
            values = new object?[rows.Length];
            Array.Fill(values, NotYet);
            kept.FormulaValues[formula.Name] = values;
        }

        SharedValues shared = SharedFor(kept, formula);
        return row => KeptValue(values, row, definition, formula, shared);
    }

    /// <summary>The value of a summary's underlying formula on one row, or null.</summary>
    private object? Evaluate(RptDefinition definition, RptFormula formula, int row)
    {
        try
        {
            return FormulaEvaluator.Evaluate(formula.Expression, new FormulaContext
            {
                Definition = definition,
                Data = _data,
                Row = row,
                DataOnly = true,
            });
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static object? Aggregate(RptAggregate function, IEnumerable<int> rows, Func<int, object?> value)
    {
        var total = new Accumulator(function);
        foreach (int row in rows)
        {
            total.Add(value(row));
        }

        return total.Result;
    }

    private static RunningTotal RunningTotals(RptAggregate function, IEnumerable<int> rows, Func<int, object?> value)
    {
        int[] ordered = rows.Order().ToArray();
        if (function == RptAggregate.DistinctCount)
        {
            // Its total is a set, too big to copy at checkpoints: keep the count after each row.
            var after = new object?[ordered.Length];
            var distinct = new Accumulator(function);
            for (int i = 0; i < ordered.Length; i++)
            {
                distinct.Add(value(ordered[i]));
                after[i] = distinct.Result;
            }

            return new RunningTotal(ordered, [], after);
        }

        var checkpoints = new Accumulator[ordered.Length / RunningTotal.Step + 1];
        var total = new Accumulator(function);
        for (int i = 0; i < ordered.Length; i++)
        {
            if (i % RunningTotal.Step == 0)
            {
                checkpoints[i / RunningTotal.Step] = total.Copy();
            }

            total.Add(value(ordered[i]));
        }

        checkpoints[^1] ??= total.Copy();
        return new RunningTotal(ordered, checkpoints);
    }

    /// <summary>
    /// One summary function, fed a value at a time. Count counts values; distinct count, their
    /// distinct text; sum and average take the numbers. Minimum and maximum take the numbers,
    /// or the dates and text when there are none (the first of equal values wins).
    /// </summary>
    private sealed class Accumulator(RptAggregate function)
    {
        private int _count;
        private int _numbers;
        private decimal _sum;
        private decimal _least;
        private decimal _most;
        private object? _best;
        private HashSet<string>? _distinct;

        /// <summary>The same total, to go on adding to without changing this one.</summary>
        public Accumulator Copy()
        {
            var copy = (Accumulator)MemberwiseClone();
            copy._distinct = _distinct is null ? null : new HashSet<string>(_distinct, StringComparer.Ordinal);
            return copy;
        }

        public void Add(object? value)
        {
            if (value is null)
            {
                return;
            }

            _count++;
            switch (function)
            {
                case RptAggregate.DistinctCount:
                    (_distinct ??= new HashSet<string>(StringComparer.Ordinal)).Add(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "");
                    break;
                case RptAggregate.Sum or RptAggregate.Average or RptAggregate.Minimum or RptAggregate.Maximum:
                    if (RptPdfRenderer.ToDecimal(value, out decimal number))
                    {
                        _sum += number;
                        _least = _numbers == 0 ? number : Math.Min(_least, number);
                        _most = _numbers == 0 ? number : Math.Max(_most, number);
                        _numbers++;
                    }
                    else if (function is RptAggregate.Minimum or RptAggregate.Maximum &&
                        (_best is null || Math.Sign(RptPdfRenderer.CompareValues(value, _best)) == (function == RptAggregate.Maximum ? 1 : -1)))
                    {
                        _best = value;
                    }

                    break;
            }
        }

        public object? Result => function switch
        {
            RptAggregate.Count => _count,
            RptAggregate.DistinctCount => _distinct?.Count ?? 0,
            // A sum of nothing but nulls is null: Crystal prints it blank, not 0.00.
            RptAggregate.Sum => _numbers > 0 ? _sum : null,
            RptAggregate.Average => _numbers > 0 ? _sum / _numbers : null,
            RptAggregate.Minimum => _numbers > 0 ? _least : _best,
            RptAggregate.Maximum => _numbers > 0 ? _most : _best,
            _ => null,
        };
    }
}
