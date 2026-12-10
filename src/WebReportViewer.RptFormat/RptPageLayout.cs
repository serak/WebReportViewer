using System.Data;
using System.Globalization;

namespace WebReportViewer.RptFormat;

/// <summary>An object placed on a page, in twips from the page's top-left corner.</summary>
/// <param name="Object">The object.</param>
/// <param name="X">Left position in twips.</param>
/// <param name="Y">Top position in twips.</param>
/// <param name="RowIndex">The data row whose value the object prints, when it has one.</param>
/// <param name="Scope">The rows a summary on the object aggregates over, when it is one.</param>
/// <param name="GrownHeight">
/// For a Can Grow object in a band that grows, its height after growing to fit its content
/// (never less than its own); null when the object keeps its designed height.
/// </param>
public sealed record PlacedObject(
    RptObject Object,
    int X,
    int Y,
    int? RowIndex = null,
    IReadOnlyList<int>? Scope = null,
    int? GrownHeight = null)
{
    /// <summary>
    /// True for a suppressed formula field that is placed only to be evaluated, not drawn: its
    /// formula can set variables that other fields print (Crystal evaluates it all the same).
    /// </summary>
    public bool Hidden { get; init; }

    /// <summary>The height the object prints at, in twips.</summary>
    public int Height => GrownHeight ?? Object.Height;
}

/// <summary>One laid-out page.</summary>
/// <param name="Number">The 1-based page number.</param>
/// <param name="Objects">The objects on it, in print order.</param>
public sealed record PlacedPage(int Number, IReadOnlyList<PlacedObject> Objects);

/// <summary>
/// Whether a conditional Suppress formula gives true for a record (its row index) or a group
/// (the rows it spans, with its first or last row).
/// </summary>
public delegate bool SuppressCondition(string formula, int? row, IReadOnlyList<int>? scope);

/// <summary>
/// Places the objects of a report on pages. Areas are stacked in print order and each
/// section contributes its height; object coordinates are relative to their section.
/// Report and page headers print at the top, page footers at the bottom, and the detail
/// area repeats once per data row (within its groups, when the report has any),
/// continuing on the next page when it runs out of room.
/// </summary>
public static class RptPageLayout
{
    /// <summary>
    /// Places the objects that fall on the first page.
    /// </summary>
    /// <param name="definition">The report.</param>
    /// <param name="detailRows">How many times the detail area repeats (one per data row).</param>
    /// <param name="page">The page and its margins; the report's own page setup when null.</param>
    /// <param name="data">Data rows, for grouping. Without it every group prints once.</param>
    /// <param name="measure">The content height of a Can Grow object, in twips; without it nothing grows.</param>
    /// <param name="suppress">Evaluates conditional Suppress formulas; without it none suppresses.</param>
    public static IReadOnlyList<PlacedObject> PlaceFirstPage(
        RptDefinition definition,
        int detailRows = 1,
        RptPageSetup? page = null,
        DataTable? data = null,
        Func<PlacedObject, int>? measure = null,
        SuppressCondition? suppress = null) =>
        PlacePages(definition, detailRows, page, data, maxPages: 1, measure: measure, suppress: suppress)
            .FirstOrDefault()?.Objects ?? [];

    /// <summary>
    /// Places every object on as many pages as it takes. The detail area repeats once per
    /// row; page headers repeat on every page and page footers sit at the bottom of each.
    /// </summary>
    /// <param name="definition">The report.</param>
    /// <param name="detailRows">How many times the detail area repeats (one per data row).</param>
    /// <param name="page">The page and its margins; the report's own page setup when null.</param>
    /// <param name="data">Data rows, for grouping. Without it every group prints once.</param>
    /// <param name="maxPages">Stop after this many pages.</param>
    /// <param name="measure">
    /// The content height of a Can Grow object, in twips. A band holding one that needs more
    /// room than its box stretches, and the objects below it move down; page headers and
    /// footers never grow. Without it nothing grows.
    /// </param>
    /// <param name="suppress">
    /// Evaluates the conditional Suppress formulas of sections and objects for a record or
    /// group. Without it no formula suppresses.
    /// </param>
    public static IReadOnlyList<PlacedPage> PlacePages(
        RptDefinition definition,
        int detailRows = 1,
        RptPageSetup? page = null,
        DataTable? data = null,
        int maxPages = int.MaxValue,
        Func<PlacedObject, int>? measure = null,
        SuppressCondition? suppress = null)
    {
        detailRows = Math.Max(1, detailRows);
        page ??= definition.PageSetup;
        int margin = page.MarginLeft;

        RptArea[] reportHeaders = Areas(definition, RptAreaKind.ReportHeader);
        RptArea[] pageHeaders = Areas(definition, RptAreaKind.PageHeader);
        RptArea[] pageFooters = Areas(definition, RptAreaKind.PageFooter);
        RptArea[] reportFooters = Areas(definition, RptAreaKind.ReportFooter);

        // The body, in print order. With data and groups, each group's header, its rows and
        // its footer are emitted in turn; otherwise the group header and footer print once.
        var body = new Queue<(RptArea Area, int? Row, IReadOnlyList<int>? Scope)>();
        int[] allRows = Enumerable.Range(0, detailRows).ToArray();
        if (definition.Groups.Count > 0 && data is not null && data.Rows.Count > 0)
        {
            EmitGroups(body, definition, data, Enumerable.Range(0, Math.Min(detailRows, data.Rows.Count)).ToArray(), level: 0);
        }
        else
        {
            foreach (RptArea area in Areas(definition, RptAreaKind.GroupHeader))
            {
                body.Enqueue((area, null, null));
            }

            foreach (RptArea area in Areas(definition, RptAreaKind.Detail))
            {
                for (int row = 0; row < detailRows; row++)
                {
                    body.Enqueue((area, row, null));
                }
            }

            foreach (RptArea area in Areas(definition, RptAreaKind.GroupFooter))
            {
                body.Enqueue((area, null, allRows));
            }
        }

        // The report footer prints after the last record, which is still the current one: a
        // page header above it, or a field in it, shows that record.
        int? lastRecord = data is { Rows.Count: > 0 } && allRows.Length > 0 ? allRows[^1] : null;
        foreach (RptArea area in reportFooters)
        {
            body.Enqueue((area, lastRecord, allRows));
        }

        var pages = new List<PlacedPage>();
        int pageNumber = 0;
        do
        {
            pageNumber++;
            var placed = new List<PlacedObject>();
            int y = page.MarginTop;
            bool anyBody = false;

            // A report header with New Page After (often an empty one) ends the first page.
            bool pageEnded = false;
            if (pageNumber == 1)
            {
                foreach (RptArea area in reportHeaders)
                {
                    y += PlaceArea(placed, definition, area, margin, y, null, null, measure, suppress);
                    pageEnded |= area.NewPageAfter && !area.Hidden;
                }
            }

            // Page headers print the record the page starts with (a group name there names the
            // group the page opens in); page footers the last record printed on the page.
            int? firstRow = FirstRow(body);
            foreach (RptArea area in pageHeaders)
            {
                y += PlaceArea(placed, definition, area, margin, y, firstRow, null, null, suppress);
            }

            int? lastRow = firstRow;

            int footerHeight = pageFooters.Sum(Height);
            int bottom = page.Height - page.MarginBottom - footerHeight;
            while (!pageEnded && body.Count > 0)
            {
                (RptArea area, int? row, IReadOnlyList<int>? scope) = body.Peek();

                // New Page Before starts a page for the area, unless this one is still empty.
                if (anyBody && area.NewPageBefore && Height(area) > 0)
                {
                    break;
                }

                var block = new List<PlacedObject>();
                int height = PlaceArea(block, definition, area, margin, y, row, scope, measure, suppress);

                // Move the block to the next page when it does not fit, unless no body block
                // has been placed on this page yet: then it would never make progress.
                if (anyBody && y + height > bottom)
                {
                    break;
                }

                body.Dequeue();
                lastRow = row ?? (scope is { Count: > 0 } ? scope[^1] : lastRow);
                placed.AddRange(block);
                y += height;
                anyBody = true;

                // New Page After ends the page once the area has printed, even when its sections
                // are suppressed (an empty footer that only breaks the page, as Crystal does).
                if (area.NewPageAfter && !area.Hidden)
                {
                    break;
                }
            }

            int footerY = page.Height - page.MarginBottom - footerHeight;
            foreach (RptArea area in pageFooters)
            {
                footerY += PlaceArea(placed, definition, area, margin, footerY, lastRow, null, null, suppress);
            }

            pages.Add(new PlacedPage(pageNumber, placed));
        }
        while (body.Count > 0 && pageNumber < maxPages);

        return pages;
    }

    /// <summary>The first record the remaining body prints, or null when it prints none.</summary>
    private static int? FirstRow(IEnumerable<(RptArea Area, int? Row, IReadOnlyList<int>? Scope)> body)
    {
        foreach ((_, int? row, IReadOnlyList<int>? scope) in body)
        {
            if (row is not null)
            {
                return row;
            }

            if (scope is { Count: > 0 })
            {
                return scope[0];
            }
        }

        return null;
    }

    /// <summary>
    /// Emits the blocks of one group level: for every group value (sorted as the report
    /// says) its header area, the next level or the detail rows, and its footer area.
    /// Header and footer objects print the first and last row of the group.
    /// </summary>
    private static void EmitGroups(
        Queue<(RptArea Area, int? Row, IReadOnlyList<int>? Scope)> body,
        RptDefinition definition,
        DataTable data,
        IReadOnlyList<int> rows,
        int level)
    {
        if (rows.Count == 0)
        {
            return;
        }

        if (level >= definition.Groups.Count)
        {
            foreach (int row in rows)
            {
                foreach (RptArea area in Areas(definition, RptAreaKind.Detail))
                {
                    body.Enqueue((area, row, null));
                }
            }

            return;
        }

        RptGroup group = definition.Groups[level];
        RptArea? header = Areas(definition, RptAreaKind.GroupHeader).ElementAtOrDefault(level);
        RptArea? footer = Areas(definition, RptAreaKind.GroupFooter).ElementAtOrDefault(level);

        foreach (List<int> bucket in Buckets(definition, data, rows, group))
        {
            if (header is not null)
            {
                body.Enqueue((header, bucket[0], bucket));
            }

            EmitGroups(body, definition, data, bucket, level + 1);

            if (footer is not null)
            {
                body.Enqueue((footer, bucket[^1], bucket));
            }
        }
    }

    /// <summary>
    /// For each row, the rows of its group at <paramref name="level"/> (0 the outermost), as the
    /// layout splits them; null for a row no group keeps (a Top N group left out).
    /// </summary>
    internal static List<int>?[] GroupScopes(RptDefinition definition, DataTable data, int level)
    {
        var scopes = new List<int>?[data.Rows.Count];
        void Split(IReadOnlyList<int> rows, int depth)
        {
            foreach (List<int> bucket in Buckets(definition, data, rows, definition.Groups[depth]))
            {
                if (depth == level)
                {
                    foreach (int row in bucket)
                    {
                        scopes[row] = bucket;
                    }
                }
                else
                {
                    Split(bucket, depth + 1);
                }
            }
        }

        if (level >= 0 && level < definition.Groups.Count)
        {
            Split(Enumerable.Range(0, data.Rows.Count).ToList(), 0);
        }

        return scopes;
    }

    /// <summary>
    /// The rows split by a group field, ordered by it (or as the source returns them). The
    /// group field is a data column, or a formula evaluated for each row (Crystal groups on
    /// formulas such as <c>@cardStatus</c>).
    /// </summary>
    private static IEnumerable<List<int>> Buckets(RptDefinition definition, DataTable data, IReadOnlyList<int> rows, RptGroup group)
    {
        DataColumn? column = data.Columns.Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, group.FieldName, StringComparison.OrdinalIgnoreCase));
        string field = group.FieldName.TrimStart('@', '#');
        RptFormula? formula = column is null
            ? FormulaEvaluator.FormulaNamed(definition, field)
            : null;
        if (column is null && formula is null)
        {
            yield return rows.ToList();
            yield break;
        }

        object? KeyOf(int row)
        {
            if (column is not null)
            {
                return data.Rows[row][column] is DBNull ? null : data.Rows[row][column];
            }

            // Without assignments a row's value never changes: the layout and the drawing,
            // and every level that groups on it, share one evaluation per row.
            if (!FormulaEvaluator.Assigns(definition))
            {
                return SummaryTotals.For(data).FormulaValue(definition, formula!, row);
            }

            try
            {
                return FormulaEvaluator.Evaluate(formula!.Expression, new FormulaContext
                {
                    Definition = definition,
                    Data = data,
                    Row = row,
                });
            }
            catch (FormatException)
            {
                return null;
            }
        }

        List<IGrouping<object?, int>> buckets = rows.GroupBy(KeyOf).ToList();

        if (group.SortOrder is RptGroupSortOrder.Ascending or RptGroupSortOrder.Descending)
        {
            buckets.Sort((a, b) => CompareValues(a.Key, b.Key));
            if (group.SortOrder == RptGroupSortOrder.Descending)
            {
                buckets.Reverse();
            }
        }

        foreach (List<int> bucket in TopN(definition, data, group, buckets.Select(b => b.ToList()).ToList()))
        {
            yield return bucket;
        }
    }

    /// <summary>
    /// A Top or Bottom N group keeps its N groups with the largest (or smallest) totals, in that
    /// order: the total is the plain summary the report's summary sort names. Ties keep their
    /// order by group value. Any other group keeps every bucket as it is.
    /// </summary>
    internal static IEnumerable<List<int>> TopN(RptDefinition definition, DataTable data, RptGroup group, List<List<int>> buckets)
    {
        RptSortField? sort = definition.SortFields.FirstOrDefault(s => s.Kind == RptSortKind.Summary);
        RptSummary? summary = sort is null ? null : definition.PlainSummaries.ElementAtOrDefault(sort.Index);
        if (group.TopN <= 0 || sort is null || summary is null)
        {
            return buckets;
        }

        object? Total(List<int> rows) => RptPdfRenderer.TryAggregate(summary, rows, definition, data, out object? total) ? total : null;

        List<(List<int> Rows, object? Total)> ranked = buckets.Select(b => (b, Total(b))).ToList();
        int Compare((List<int> Rows, object? Total) a, (List<int> Rows, object? Total) b) =>
            (a.Total, b.Total) switch
            {
                (null, null) => 0,
                (null, _) => 1,
                (_, null) => -1,
                _ => (sort.Descending ? -1 : 1) * RptPdfRenderer.CompareValues(a.Total!, b.Total!),
            };

        // A stable sort, so groups with equal totals stay in group-value order.
        return ranked
            .Select((item, index) => (item, index))
            .OrderBy(x => x.item, Comparer<(List<int> Rows, object? Total)>.Create(Compare))
            .ThenBy(x => x.index)
            .Take(group.TopN)
            .Select(x => x.item.Rows);
    }

    private static int CompareValues(object? a, object? b)
    {
        if (a is null)
        {
            return b is null ? 0 : -1;
        }

        if (b is null)
        {
            return 1;
        }

        if (a is IComparable comparable && a.GetType() == b.GetType())
        {
            return comparable.CompareTo(b);
        }

        return string.Compare(
            Convert.ToString(a, CultureInfo.InvariantCulture),
            Convert.ToString(b, CultureInfo.InvariantCulture),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The areas whose name starts with <paramref name="kind"/>, in file order.</summary>
    private static RptArea[] Areas(RptDefinition definition, RptAreaKind kind) =>
        definition.Areas.Where(a => a.Kind == kind).ToArray();

    /// <summary>The height an area takes: its sections', leaving out suppressed ones; none when hidden.</summary>
    internal static int Height(RptArea area) => area.Hidden ? 0 : Math.Max(0, area.Sections.Where(s => !s.Suppressed).Sum(s => s.Height));

    /// <summary>
    /// Where an object's section starts within its area, after the sections above it that
    /// print; null when the section is suppressed. An object's Top is relative to its section.
    /// </summary>
    private static int? SectionTop(RptArea area, int? section, bool[] off)
    {
        // An object that names no section sits in the first.
        int index = section ?? 0;
        if (index < 0 || index >= area.Sections.Count)
        {
            return 0;
        }

        if (off[index])
        {
            return null;
        }

        return area.Sections.Take(index).Where((_, i) => !off[i]).Sum(s => Math.Max(0, s.Height));
    }

    /// <summary>
    /// Which of an area's sections print nothing for this record or group. A section with a
    /// Suppress formula is suppressed where the formula gives true, whatever its Suppress box
    /// says (Crystal lets the formula decide); the others where the box is ticked.
    /// </summary>
    private static bool[] SuppressedSections(RptArea area, int? row, IReadOnlyList<int>? scope, SuppressCondition? suppress) =>
        area.Sections
            .Select(s => s.SuppressFormula is { } formula && suppress is not null ? suppress(formula, row, scope) : s.Suppressed)
            .ToArray();

    /// <summary>
    /// Places an area's objects at <paramref name="y"/> and returns the height it takes: its
    /// designed height, stretched to hold any Can Grow object that grew. An object that starts
    /// below a grown one moves down by as much as that one grew.
    /// </summary>
    private static int PlaceArea(
        List<PlacedObject> placed,
        RptDefinition definition,
        RptArea area,
        int margin,
        int y,
        int? row,
        IReadOnlyList<int>? scope,
        Func<PlacedObject, int>? measure,
        SuppressCondition? suppress)
    {
        // A hidden area prints nothing and takes no room.
        if (area.Hidden)
        {
            return 0;
        }

        // Objects of suppressed sections do not print; the others sit in their own section. An
        // object suppressed by its own formula leaves its section as it is.
        bool[] off = SuppressedSections(area, row, scope, suppress);
        var tops = new Dictionary<RptObject, int>();
        var evaluatedOnly = new List<PlacedObject>();
        foreach (RptObject candidate in definition.Objects.Where(o => string.Equals(o.Area, area.Name, StringComparison.OrdinalIgnoreCase)))
        {
            // An object's Suppress formula decides, as a section's does; without one, its box.
            bool hidden = candidate.SuppressFormula is { } formula && suppress is not null
                ? suppress(formula, row, scope)
                : candidate.Suppressed;
            if (SectionTop(area, candidate.Section, off) is int sectionTop)
            {
                if (!hidden)
                {
                    tops[candidate] = sectionTop + candidate.Top;
                }
                else if (candidate.ReferenceKind == RptReferenceKind.Formula && FormulaEvaluator.Assigns(definition))
                {
                    evaluatedOnly.Add(new PlacedObject(candidate, margin + candidate.Left, y + sectionTop + candidate.Top, row, scope) { Hidden = true });
                }
            }
        }

        // Hidden formula fields come first: in Crystal's order they are evaluated with their
        // section, before the fields that print what they set.
        placed.AddRange(evaluatedOnly);

        RptObject[] objects = tops.Keys.ToArray();
        int height = Math.Max(0, area.Sections.Where((_, i) => !off[i]).Sum(s => s.Height));
        var grown = new List<(RptObject Object, int Growth)>();
        if (measure is not null)
        {
            foreach (RptObject obj in objects.Where(o => o.CanGrow && o.Kind is "text" or "field"))
            {
                int content = measure(new PlacedObject(obj, margin + obj.Left, y + tops[obj], row, scope));
                if (content > obj.Height)
                {
                    grown.Add((obj, content - obj.Height));
                }
            }
        }

        int bottom = 0;
        foreach (RptObject obj in objects)
        {
            // Pushed down by the most any object above it grew.
            int shift = grown
                .Where(g => g.Object != obj && tops[obj] >= tops[g.Object] + g.Object.Height)
                .Select(g => g.Growth)
                .DefaultIfEmpty(0)
                .Max();
            int? grownHeight = obj.CanGrow && measure is not null && obj.Kind is "text" or "field"
                ? obj.Height + grown.Where(g => g.Object == obj).Select(g => g.Growth).DefaultIfEmpty(0).Max()
                : null;
            var item = new PlacedObject(obj, margin + obj.Left, y + tops[obj] + shift, row, scope, grownHeight);
            placed.Add(item);
            bottom = Math.Max(bottom, tops[obj] + shift + item.Height);
        }

        return grown.Count > 0 ? Math.Max(height, bottom) : height;
    }
}
