using System.Data;
using System.Globalization;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>Options for <see cref="RptPdfRenderer"/>.</summary>
public sealed class RptRenderOptions
{
    /// <summary>The page and its margins, in twips. Null uses the report's own page setup.</summary>
    public RptPageSetup? Page { get; init; }

    /// <summary>Font size in points.</summary>
    public double FontSize { get; init; } = 8;

    /// <summary>
    /// Data for the detail area, one row per printed record. Columns are matched to the
    /// report's field names (case-insensitively); missing columns print the field name.
    /// </summary>
    public DataTable? Data { get; init; }

    /// <summary>
    /// Parameter values supplied by the caller, keyed by parameter name. They override the
    /// values the report file itself stores.
    /// </summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// The culture whose Windows date and time patterns a field set to the system default
    /// uses, as Crystal uses the host's. Null uses the current culture.
    /// </summary>
    public CultureInfo? Culture { get; init; }

    /// <summary>When the report prints, for its Print Date and Print Time fields; now when null.</summary>
    public DateTime? PrintTime { get; init; }

    /// <summary>
    /// True when <see cref="Data"/> has already been through the report's record selection: the
    /// rows a report saved, which Crystal selected when it saved them and does not select again
    /// until the report is refreshed. False (the default) applies the selection formula.
    /// </summary>
    public bool DataIsSelected { get; init; }

    /// <summary>The formulas' global variables for one render; cleared when a render starts and after layout.</summary>
    internal FormulaVariables Variables { get; } = new();

    /// <summary>The fields that have printed their currency symbol, by page, for formats that print it once a page.</summary>
    internal HashSet<(int Page, string Object)> SymbolsShown { get; } = [];
}

/// <summary>
/// Renders a report definition as PDF: text objects as their text, field objects as their
/// value from <see cref="RptRenderOptions.Data"/> (or their field name between brackets when
/// no data is given), formatted as the field says, with lines, boxes and pictures.
/// </summary>
public static class RptPdfRenderer
{
    /// <summary>Twips per point.</summary>
    public const double TwipsPerPoint = 20.0;

    /// <summary>Renders the first page.</summary>
    public static byte[] RenderFirstPage(RptDefinition definition, RptRenderOptions? options = null)
    {
        options = Resolve(definition, options);
        options.Variables.Clear();
        options.SymbolsShown.Clear();
        int rows = options.Data?.Rows.Count ?? 1;
        var pdf = new SimplePdfWriter(options.Page!.Width / TwipsPerPoint, options.Page.Height / TwipsPerPoint);

        int bodyBottom = BodyBottom(definition, options);
        foreach (PlacedObject placed in RptPageLayout.PlaceFirstPage(definition, rows, options.Page, options.Data, Measurer(definition, options), Suppressor(definition, options)))
        {
            Draw(pdf, placed, definition, options, pageNumber: 1, pageCount: 1, bodyBottom: bodyBottom);
        }

        return pdf.Build();
    }

    /// <summary>Renders every page: detail rows continue on new pages until the data ends.</summary>
    public static byte[] RenderPages(RptDefinition definition, RptRenderOptions? options = null)
    {
        options = Resolve(definition, options);
        int rows = options.Data?.Rows.Count ?? 1;
        options.Variables.Clear();
        options.SymbolsShown.Clear();
        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, rows, options.Page, options.Data, measure: Measurer(definition, options), suppress: Suppressor(definition, options));

        // Measuring evaluated the formulas once already; printing starts the variables afresh.
        options.Variables.Clear();
        options.SymbolsShown.Clear();
        var pdf = new SimplePdfWriter(options.Page!.Width / TwipsPerPoint, options.Page.Height / TwipsPerPoint);

        foreach (PlacedPage page in pages)
        {
            if (page.Number > 1)
            {
                pdf.NewPage();
            }

            int bodyBottom = BodyBottom(definition, options);
            if (page.Number == pages.Count)
            {
                // On the last page the vertical rules stop where the printed content ends;
                // while the report continues they run to the page footer.
                int content = page.Objects
                    .Where(o => !o.Hidden && (o.Object.Kind != "line" || o.Object.Height == 0) &&
                        !definition.Areas.Any(a => a.Kind == RptAreaKind.PageFooter && a.Name == o.Object.Area))
                    .Select(o => o.Y + Math.Max(0, o.Height))
                    .DefaultIfEmpty(bodyBottom)
                    .Max();
                bodyBottom = Math.Min(bodyBottom, content);
            }

            foreach (PlacedObject placed in page.Objects)
            {
                Draw(pdf, placed, definition, options, page.Number, pages.Count, bodyBottom);
            }

        }

        return pdf.Build();
    }

    /// <summary>The options with the page filled in from the report when the caller left it out.</summary>
    private static RptRenderOptions Resolve(RptDefinition definition, RptRenderOptions? options)
    {
        options ??= new RptRenderOptions();
        DataTable? data = Selected(definition, options);
        return options.Page is not null && ReferenceEquals(data, options.Data)
            ? options
            : new RptRenderOptions { Page = options.Page ?? definition.PageSetup, FontSize = options.FontSize, Data = data, Parameters = options.Parameters, Culture = options.Culture, PrintTime = options.PrintTime, DataIsSelected = true };
    }

    /// <summary>
    /// The rows the report's record selection formula keeps, as Crystal filters them before
    /// grouping and totals; the data as it is when the report has no such formula. A row the
    /// formula cannot be evaluated for is kept.
    /// </summary>
    private static DataTable? Selected(RptDefinition definition, RptRenderOptions options)
    {
        if (options.DataIsSelected || options.Data is not { Rows.Count: > 0 } data || definition.RecordSelectionFormula is not { } selection)
        {
            return options.Data;
        }

        IReadOnlyDictionary<string, object?> parameters = FormulaParameters(definition, options);
        var context = new FormulaContext { Definition = definition, Data = data, Parameters = parameters, Culture = options.Culture };
        DataTable kept = data.Clone();
        kept.BeginLoadData();
        for (int row = 0; row < data.Rows.Count; row++)
        {
            context.Row = row;
            bool keep;
            try
            {
                keep = FormulaEvaluator.Evaluate(selection, context) is not false;
            }
            catch (FormatException)
            {
                keep = true;
            }

            if (keep)
            {
                kept.ImportRow(data.Rows[row]);
            }
        }

        kept.EndLoadData();
        return kept.Rows.Count == data.Rows.Count ? data : kept;
    }

    /// <summary>How tall a Can Grow object's text is once wrapped at its box width, in twips.</summary>
    private static Func<PlacedObject, int> Measurer(RptDefinition definition, RptRenderOptions options) => placed =>
    {
        string? text = TextOf(placed, definition, options, null, null);
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        CrystalFont font = FontOf(placed.Object, options);
        return font.LineHeight + (Wrap(text, placed.Object.Width / TwipsPerPoint, font).Count() - 1) * font.LinePitch;
    };

    /// <summary>
    /// Evaluates a conditional Suppress formula for a record or group. A formula that cannot
    /// be evaluated suppresses nothing, so the content still prints.
    /// </summary>
    private static SuppressCondition Suppressor(RptDefinition definition, RptRenderOptions options)
    {
        IReadOnlyDictionary<string, object?> parameters = FormulaParameters(definition, options);
        return (formula, row, scope) =>
        {
            try
            {
                return FormulaEvaluator.Evaluate(formula, new FormulaContext
                {
                    Definition = definition,
                    Data = options.Data,
                    Row = row ?? 0,
                    Scope = scope,
                    Parameters = parameters,
                    Culture = options.Culture,
                }) is true;
            }
            catch (FormatException)
            {
                return false;
            }
        };
    }

    private static CrystalFont FontOf(RptObject obj, RptRenderOptions options) =>
        CrystalFontMetrics.Resolve(obj.FontName, obj.FontSize > 0 ? obj.FontSize : options.FontSize, obj.FontBold, obj.FontItalic);

    /// <summary>The text a text or field object prints.</summary>
    private static string? TextOf(PlacedObject placed, RptDefinition definition, RptRenderOptions options, int? pageNumber, int? pageCount)
    {
        RptObject obj = placed.Object;
        string? special = obj switch
        {
            { IsGroupName: true, ReferenceIndex: int level } => GroupNameValue(obj, level, placed, definition, options),
            { ReferenceKind: RptReferenceKind.None } => GroupValueOf(obj.Name, placed, definition, options.Data)
                ?? SpecialValue(obj, obj.Name, placed, options, pageNumber, pageCount),
            { ReferenceKind: RptReferenceKind.Special } => SpecialValue(obj, obj.FieldName, placed, options, pageNumber, pageCount),
            _ => null,
        };
        // A report saved without records prints like one blank record: every band once, its
        // database fields and totals blank (Crystal prints no 0.00 there).
        bool noRows = options.Data is { Rows.Count: 0 };
        if (obj.Kind == "text" && obj.TextParts is { } parts)
        {
            // A field embedded in a text prints as a field object would there.
            return string.Concat(parts.Select(part => part.ReferenceKind == RptReferenceKind.None
                ? part.Text
                : TextOf(placed with
                {
                    Object = obj with
                    {
                        Kind = "field",
                        Name = part.FieldName ?? "",
                        Text = null,
                        TextParts = null,
                        ReferenceKind = part.ReferenceKind,
                        TableName = part.TableName,
                        FieldName = part.FieldName,
                        ReferenceIndex = null,
                    },
                }, definition, options, pageNumber, pageCount) is { } value && !value.StartsWith('[') ? value : ""));
        }

        return obj.Kind == "text"
            ? obj.Text ?? obj.Name
            : special
                ?? (noRows ? null : SummaryValue(obj, placed.Scope, definition, options.Data, placed.RowIndex))
                // A supplied column named like a formula or parameter holds its value, unless the
                // column is one of the report's database fields (@sourceBranch is not the
                // SOURCEBRANCH column).
                ?? (IsDatabaseFieldName(obj, definition) ? null : ValueOf(obj, placed.RowIndex, options.Data, options.Culture, definition))
                ?? FormulaValue(obj, placed, definition, options.Data, options.Culture, FormulaParameters(definition, options), pageNumber, pageCount, options.Variables)
                ?? ParameterValue(obj, definition, options)
                // A placeholder is only for a preview without data: a field whose column the
                // data has is null on this row, and prints blank.
                ?? (noRows || HasColumn(options.Data, obj) ? "" : $"[{obj.FieldName ?? obj.Name}]");
    }

    /// <summary>
    /// Whether a formula or parameter object has the name of one of the report's database
    /// fields, so that a column of that name is the field, not the object's value.
    /// </summary>
    private static bool IsDatabaseFieldName(RptObject obj, RptDefinition definition) =>
        obj.ReferenceKind is RptReferenceKind.Formula or RptReferenceKind.Parameter &&
        obj.FieldName is { } name && definition.FieldTypes.ContainsKey(name);

    /// <summary>Whether the data has the column a database field reads.</summary>
    private static bool HasColumn(DataTable? data, RptObject obj) =>
        data is not null && obj.ReferenceKind == RptReferenceKind.Database && obj.FieldName is { } field
        && (data.Columns.Contains(field) || (obj.TableName is { } table && data.Columns.Contains($"{table}.{field}")));

    /// <summary>
    /// The value of a page or record special field, by its stored name ("Page Number") or the
    /// name Crystal gives its object ("PageNumber1"); null for any other.
    /// </summary>
    internal static string? SpecialValue(RptObject obj, string? name, PlacedObject placed, RptRenderOptions options, int? pageNumber, int? pageCount)
    {
        string key = (name ?? "").Replace(" ", "", StringComparison.Ordinal);
        bool Is(string special) => key.StartsWith(special, StringComparison.OrdinalIgnoreCase);
        DateTime printed = options.PrintTime ?? DateTime.Now;
        CultureInfo culture = options.Culture ?? CultureInfo.CurrentCulture;
        if (Is("PrintDate"))
        {
            return FormatFor(obj, printed.Date, culture, hasTime: false);
        }

        if (Is("PrintTime"))
        {
            return RptDateFormatter.FormatTime(printed, obj.TimeFormat ?? new RptTimeFormat(), culture);
        }

        if (Is("PageNofM"))
        {
            return pageNumber is int number && pageCount is int count ? $"Page {number} of {count}" : null;
        }

        if (Is("PageNumber"))
        {
            return pageNumber is int number ? Format(number) : null;
        }

        if (Is("TotalPageCount"))
        {
            return pageCount is int count ? Format(count) : null;
        }

        if (Is("RecordNumber"))
        {
            return placed.RowIndex is int row ? Format(row + 1) : null;
        }

        return null;
    }

    private static void Draw(
        SimplePdfWriter pdf,
        PlacedObject placed,
        RptDefinition definition,
        RptRenderOptions options,
        int? pageNumber = null,
        int? pageCount = null,
        int? bodyBottom = null)
    {
        RptObject obj = placed.Object;
        if (placed.Hidden)
        {
            // Evaluated for the variables it sets, never drawn.
            _ = TextOf(placed, definition, options, pageNumber, pageCount);
            return;
        }

        if (obj.Kind == "picture")
        {
            if (obj.ImageData is { Length: > 0 } image)
            {
                DrawImage(pdf, placed, obj, image, options);
            }

            return;
        }

        if (obj.Kind == "line")
        {
            DrawLine(pdf, placed, obj, options, bodyBottom);
            return;
        }

        string? text = TextOf(placed, definition, options, pageNumber, pageCount);
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        // A format that prints its currency symbol once a page drops it after the first value.
        if (NumberFormatOf(obj) is { OneSymbolPerPage: true, SymbolFormat: not RptCurrencySymbolFormat.NoSymbol, CurrencySymbol.Length: > 0 } once
            && pageNumber is int page && text.Contains(once.CurrencySymbol, StringComparison.Ordinal)
            && !options.SymbolsShown.Add((page, obj.Name)))
        {
            int at = text.IndexOf(once.CurrencySymbol, StringComparison.Ordinal);
            text = text.Remove(at, once.CurrencySymbol.Length);
        }

        CrystalFont font = FontOf(obj, options);
        double boxLeft = placed.X / TwipsPerPoint;
        double boxWidth = obj.Width / TwipsPerPoint;
        double top = (options.Page!.Height - placed.Y) / TwipsPerPoint;
        // A Can Grow object wraps (its box has grown to hold every line). A text object wraps
        // when its box holds a line, a field when a second line's baseline would be
        // inside it; otherwise the line is cut at the box's edge. Of wrapped lines, Crystal
        // prints those whose baseline is inside the box.
        bool wrap = placed.GrownHeight is not null
            || (obj.Kind == "text" ? obj.Height >= font.LineHeight : obj.Height >= font.LinePitch + font.Ascent);
        bool clip = boxWidth > 0 && placed.Height > 0;
        if (clip)
        {
            // A small pad, so a glyph ending right on the box edge is not shaved by rounding.
            pdf.Clip(boxLeft, top - placed.Height / TwipsPerPoint, boxWidth + 2, placed.Height / TwipsPerPoint);
        }

        // Crystal places each line on whole twips: its baseline one ascent below the line's top.
        int lineTop = placed.Y;
        foreach (string wrapped in Wrap(text, wrap ? boxWidth : 0, font))
        {
            if (lineTop > placed.Y && placed.Height > 0 && lineTop + font.Ascent > placed.Y + placed.Height)
            {
                break;
            }

            string line = wrapped;
            RptAlignment alignment = obj.Alignment == RptAlignment.Default && IsTextParameter(obj, definition)
                ? RptAlignment.Left
                : EffectiveAlignment(obj, line);
            if (alignment == RptAlignment.Left && boxWidth > 0)
            {
                line = FittingStart(line, boxWidth, font);
            }

            double textWidth = font.Width(line);
            double x = alignment switch
            {
                RptAlignment.Right => boxLeft + boxWidth - textWidth,
                RptAlignment.Center => boxLeft + (boxWidth - textWidth) / 2,
                _ => boxLeft,
            };
            x = Math.Round(x * TwipsPerPoint) / TwipsPerPoint;
            double y = (options.Page!.Height - lineTop - font.Ascent) / TwipsPerPoint;
            pdf.Text(Math.Max(x, 0), Math.Max(y, 0), font, line);
            lineTop += font.LinePitch;
        }

        if (clip)
        {
            pdf.Restore();
        }

        DrawBorder(pdf, placed, obj, options);
    }

    /// <summary>
    /// The start of a left-aligned line that fits the box: Crystal prints the characters that
    /// begin before its right edge and leaves out the rest, rather than printing them clipped.
    /// </summary>
    private static string FittingStart(string line, double width, CrystalFont font)
    {
        if (font.Width(line) <= width)
        {
            return line;
        }

        // The most characters whose last one starts inside the box (at least one), by halving.
        int fits = 1, over = line.Length + 1;
        while (over - fits > 1)
        {
            int middle = (fits + over) / 2;
            if (font.Width(line[..(middle - 1)]) < width)
            {
                fits = middle;
            }
            else
            {
                over = middle;
            }
        }

        return line[..Math.Min(fits, line.Length)];
    }

    /// <summary>
    /// Splits text into the lines that fit a box width, breaking at spaces. A word wider than
    /// the box is left whole (a long number must not be split), and a box without a width
    /// prints one line.
    /// </summary>
    private static IEnumerable<string> Wrap(string text, double width, CrystalFont font)
    {
        if (width <= 0 || text.Length == 0)
        {
            yield return text;
            yield break;
        }

        var line = new StringBuilder();
        foreach (string word in text.Split(' '))
        {
            string candidate = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && font.LayoutWidth(candidate) > width)
            {
                yield return line.ToString();
                line.Clear();
                line.Append(word);
            }
            else
            {
                line.Clear();
                line.Append(candidate);
            }
        }

        if (line.Length > 0)
        {
            yield return line.ToString();
        }
    }

    /// <summary>
    /// Draws a line or box object: its box runs from the position by its width and height.
    /// Vertical rules extend to the bottom of the page body, as Crystal draws them (their
    /// stored height is shorter than what it prints).
    /// </summary>
    private static void DrawLine(SimplePdfWriter pdf, PlacedObject placed, RptObject obj, RptRenderOptions options, int? bodyBottom)
    {
        double left = placed.X / TwipsPerPoint;
        double top = (options.Page!.Height - placed.Y) / TwipsPerPoint;
        double width = obj.Width / TwipsPerPoint;
        double height = obj.Height / TwipsPerPoint;
        if (!BeginPen(pdf, obj))
        {
            return;
        }

        // The pen's edge, not its middle, is on the line's position: a thick horizontal line
        // hangs below it and a thick vertical one sits to its right.
        double half = obj.LineWidth / TwipsPerPoint / 2;

        // A double line repeats the stroke a little apart.
        double gap = obj.LineStyle == RptLineStyle.Double ? Math.Max(obj.LineWidth / TwipsPerPoint * 2, 1.5) : 0;
        if (obj.Border == RptBorderShape.Box || (width > 0 && height > 0))
        {
            pdf.Rectangle(left, top - height, width, height);
            if (gap > 0 && width > 2 * gap && height > 2 * gap)
            {
                pdf.Rectangle(left + gap, top - height + gap, width - 2 * gap, height - 2 * gap);
            }
        }
        else if (width > 0)
        {
            pdf.Line(left, top - half, left + width, top - half);
            if (gap > 0)
            {
                pdf.Line(left, top - half - gap, left + width, top - half - gap);
            }
        }
        else if (height > 0)
        {
            int end = Math.Max(placed.Y + obj.Height, bodyBottom ?? placed.Y + obj.Height);
            double bottom = (options.Page!.Height - end) / TwipsPerPoint;
            pdf.Line(left + half, top, left + half, bottom);
            if (gap > 0)
            {
                pdf.Line(left + half + gap, top, left + half + gap, bottom);
            }
        }

        pdf.Restore();
    }

    /// <summary>
    /// Sets the pen an object's line, box or border is drawn with, as Crystal draws it: the
    /// object's width (0 a hairline), dashed 11 on 5 off, dotted 1 on 3 off. False, with no
    /// pen set, when the object draws no line at all.
    /// </summary>
    private static bool BeginPen(SimplePdfWriter pdf, RptObject obj)
    {
        double width = obj.LineWidth / TwipsPerPoint;
        switch (obj.LineStyle)
        {
            case RptLineStyle.None:
                return false;
            case RptLineStyle.Dash:
                pdf.Pen(width, 11, 5);
                break;
            case RptLineStyle.Dot:
                pdf.Pen(width, 1, 3);
                break;
            default:
                pdf.Pen(width);
                break;
        }

        return true;
    }

    /// <summary>Where the page body ends, in twips from the page top: above the page footer.</summary>
    private static int BodyBottom(RptDefinition definition, RptRenderOptions options)
    {
        int footer = definition.Areas
            .Where(a => a.Kind == RptAreaKind.PageFooter)
            .Sum(RptPageLayout.Height);
        return options.Page!.Height - options.Page.MarginBottom - footer;
    }

    /// <summary>
    /// Draws the object's border: a box around its box, or a rule along its bottom edge (right
    /// edge for tall objects).
    /// </summary>
    private static void DrawBorder(SimplePdfWriter pdf, PlacedObject placed, RptObject obj, RptRenderOptions options)
    {
        if (obj.Border == RptBorderShape.None || obj.Width <= 0 || obj.Height <= 0)
        {
            return;
        }

        double left = placed.X / TwipsPerPoint;
        double width = obj.Width / TwipsPerPoint;
        double height = placed.Height / TwipsPerPoint;
        double bottom = (options.Page!.Height - placed.Y - placed.Height) / TwipsPerPoint;
        if (!BeginPen(pdf, obj))
        {
            return;
        }

        if (obj.Border == RptBorderShape.Box)
        {
            pdf.Rectangle(left, bottom, width, height);
        }
        else if (width >= height)
        {
            // A rule along the bottom, plus the right edge: every cell drawing these two
            // edges tiles into the table grid.
            pdf.Line(left, bottom, left + width, bottom);
            pdf.Line(left + width, bottom, left + width, bottom + height);
        }
        else
        {
            pdf.Line(left + width, bottom, left + width, bottom + height);
        }

        pdf.Restore();
    }

    /// <summary>The parameter values formulas see: the report's saved values, overridden by the caller's.</summary>
    private static Dictionary<string, object?> FormulaParameters(RptDefinition definition, RptRenderOptions options)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (RptParameter parameter in definition.Parameters)
        {
            values[parameter.Name] = parameter.Value;
        }

        foreach ((string name, object? value) in options.Parameters)
        {
            values[name] = value;
        }

        return values;
    }

    /// <summary>
    /// The value of a parameter object: the caller's supplied value when there is one,
    /// otherwise the value the report saved. Null when the report has neither.
    /// </summary>
    private static string? ParameterValue(RptObject obj, RptDefinition definition, RptRenderOptions options)
    {
        if (obj.ReferenceKind != RptReferenceKind.Parameter || obj.FieldName is null)
        {
            return null;
        }

        if (options.Parameters.TryGetValue(obj.FieldName, out object? supplied))
        {
            return FormatFor(obj, supplied, options.Culture);
        }

        RptParameter? parameter = definition.Parameters
            .FirstOrDefault(p => string.Equals(p.Name, obj.FieldName, StringComparison.OrdinalIgnoreCase));
        return parameter?.Value is { } value ? FormatFor(obj, value, options.Culture) : null;
    }

    /// <summary>
    /// The value of a "GroupName..." special field: the group whose field name the object
    /// name continues (GroupNamecardStatus1 is the value of the group on cardStatus).
    /// </summary>
    /// <summary>
    /// The name of the group at <paramref name="level"/> for the rows an object is placed
    /// with: the group field's value, formatted as the object formats it.
    /// </summary>
    internal static string? GroupNameValue(RptObject obj, int level, PlacedObject placed, RptDefinition definition, RptRenderOptions options)
    {
        DataTable? data = options.Data;
        RptGroup? group = definition.Groups.ElementAtOrDefault(level);
        if (group is null || data is null || placed.RowIndex is not int row || row < 0 || row >= data.Rows.Count)
        {
            return null;
        }

        return GroupKeyOf(group, row, definition, data, out object? value)
            ? FormatFor(obj, value, options.Culture)
            : null;
    }

    /// <summary>A group field's value on a row: a data column, or a formula evaluated for it.</summary>
    private static bool GroupKeyOf(RptGroup group, int row, RptDefinition definition, DataTable data, out object? value)
    {
        value = null;
        string field = group.FieldName.TrimStart('@', '#');
        DataColumn? column = data.Columns.Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, field, StringComparison.OrdinalIgnoreCase));
        if (column is not null)
        {
            value = data.Rows[row][column] is DBNull ? null : data.Rows[row][column];
            return true;
        }

        RptFormula? formula = definition.Formulas
            .FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));
        if (formula is null)
        {
            return false;
        }

        try
        {
            value = FormulaEvaluator.Evaluate(formula.Expression, new FormulaContext { Definition = definition, Data = data, Row = row });
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string? GroupValueOf(string objectName, PlacedObject placed, RptDefinition definition, DataTable? data)
    {
        if (!objectName.StartsWith("GroupName", StringComparison.OrdinalIgnoreCase) || data is null ||
            placed.RowIndex is not int row || row < 0 || row >= data.Rows.Count)
        {
            return null;
        }

        string suffix = objectName["GroupName".Length..];
        RptGroup? group = definition.Groups
            .Where(g => suffix.StartsWith(g.FieldName.TrimStart('@', '#'), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(g => g.FieldName.Length)
            .FirstOrDefault();
        if (group is null)
        {
            return null;
        }

        string field = group.FieldName.TrimStart('@', '#');
        DataColumn? column = data.Columns.Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, field, StringComparison.OrdinalIgnoreCase));
        if (column is not null)
        {
            return Format(data.Rows[row][column] is DBNull ? null : data.Rows[row][column]);
        }

        RptFormula? formula = definition.Formulas
            .FirstOrDefault(f => string.Equals(f.Name, field, StringComparison.OrdinalIgnoreCase));
        if (formula is null)
        {
            return null;
        }

        try
        {
            return Format(FormulaEvaluator.Evaluate(formula.Expression, new FormulaContext
            {
                Definition = definition,
                Data = data,
                Row = row,
            }));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Draws a picture scaled to fit its object box, centered.</summary>
    private static void DrawImage(SimplePdfWriter pdf, PlacedObject placed, RptObject obj, byte[] image, RptRenderOptions options)
    {
        // A picture repeated on every page is decoded and stored once.
        if (!pdf.TryGetImage(image, out int number, out int width, out int height))
        {
            if (BmpImage.TryDecode(image, out width, out height, out byte[] rgb))
            {
                number = pdf.AddImage(image, rgb, width, height, jpeg: false);
            }
            else if (IsJpeg(image, out width, out height))
            {
                number = pdf.AddImage(image, image, width, height, jpeg: true);
            }
            else
            {
                return;
            }
        }

        double boxWidth = obj.Width / TwipsPerPoint;
        double boxHeight = obj.Height / TwipsPerPoint;
        if (boxWidth <= 0 || boxHeight <= 0)
        {
            return;
        }

        double scale = Math.Min(boxWidth / width, boxHeight / height);
        double drawnWidth = width * scale;
        double drawnHeight = height * scale;
        double x = placed.X / TwipsPerPoint + (boxWidth - drawnWidth) / 2;
        double boxTop = (options.Page!.Height - placed.Y) / TwipsPerPoint;
        double y = boxTop - drawnHeight - (boxHeight - drawnHeight) / 2;
        pdf.Image(number, Math.Max(x, 0), Math.Max(y, 0), drawnWidth, drawnHeight);
    }

    /// <summary>True for a JPEG, reading its size from the frame header.</summary>
    private static bool IsJpeg(byte[] data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
        {
            return false;
        }

        int i = 2;
        while (i + 9 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }

            byte marker = data[i + 1];
            int length = (data[i + 2] << 8) | data[i + 3];
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                return true;
            }

            i += 2 + length;
        }

        return false;
    }

    /// <summary>
    /// A parameter object whose saved value is text: a string parameter, which Crystal keeps
    /// left even when it holds digits (a branch code "1041").
    /// </summary>
    private static bool IsTextParameter(RptObject obj, RptDefinition definition) =>
        obj.ReferenceKind == RptReferenceKind.Parameter && obj.FieldName is { } name &&
        definition.Parameters.Any(p => p.Value is string && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The alignment used to draw: the object's own when set, otherwise Crystal's default of
    /// right for numbers and left for everything else. A field declared as text is left; where
    /// the type is not known the text decides. A digit string with a leading zero
    /// (an account or branch number) is an identifier, not a number, and stays left.
    /// </summary>
    public static RptAlignment EffectiveAlignment(RptObject obj, string text)
    {
        if (obj.Alignment != RptAlignment.Default)
        {
            return obj.Alignment;
        }

        // A field the report declares as text stays left whatever it holds ("633", "004").
        if (obj.ValueType is RptValueType.String or RptValueType.PersistentMemo or RptValueType.TransientMemo)
        {
            return RptAlignment.Left;
        }

        if (text.Length > 1 && text[0] == '0' && text[1] is >= '0' and <= '9')
        {
            return RptAlignment.Left;
        }

        // A long run of digits without separators is an identifier (a card number),
        // not an amount.
        if (text.Length >= 8 && text.All(char.IsAsciiDigit))
        {
            return RptAlignment.Left;
        }

        // Amounts keep their currency symbol, sign parentheses or percent sign: "$2,939.85".
        string number = text.Trim().Trim('$', '€', '£', '¥', '(', ')', '%').Trim();
        return number.Length > 0 && decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out _)
            ? RptAlignment.Right
            : RptAlignment.Left;
    }

    /// <summary>
    /// The value of a formula object for the row (and group) it is placed in, or null when the
    /// object is not a formula, its text is unknown, or it cannot be evaluated.
    /// </summary>
    public static string? FormulaValue(
        RptObject obj,
        PlacedObject placed,
        RptDefinition definition,
        DataTable? data,
        CultureInfo? culture = null,
        IReadOnlyDictionary<string, object?>? parameters = null,
        int? pageNumber = null,
        int? pageCount = null,
        FormulaVariables? variables = null)
    {
        if (obj.ReferenceKind != RptReferenceKind.Formula || obj.FieldName is null)
        {
            return null;
        }

        RptFormula? formula = definition.Formulas
            .FirstOrDefault(f => string.Equals(f.Name, obj.FieldName, StringComparison.OrdinalIgnoreCase));
        if (formula is null)
        {
            return null;
        }

        try
        {
            object? value = FormulaEvaluator.Evaluate(formula.Expression, new FormulaContext
            {
                Definition = definition,
                Data = data,
                Row = placed.RowIndex ?? 0,
                Scope = placed.Scope,
                Parameters = parameters,
                PageNumber = pageNumber,
                PageCount = pageCount,
                Culture = culture,
                Variables = variables ?? new FormulaVariables(),
            });
            value ??= FormulaEvaluator.EmptyFormulaValue(formula);
            return value is null ? "" : FormatFor(obj, value, culture);
        }
        catch (FormatException)
        {
            return FormulaEvaluator.EmptyFormulaValue(formula) is { } empty ? FormatFor(obj, empty, culture) : null;
        }
    }

    /// <summary>
    /// The value of a summary object over the rows of its group (or the whole report), or
    /// null when the object is not a summary, its definition is unknown, or there is no data.
    /// </summary>
    public static string? SummaryValue(RptObject obj, IReadOnlyList<int>? scope, RptDefinition definition, DataTable? data, int? rowIndex = null)
    {
        if (obj.ReferenceKind != RptReferenceKind.Summary || data is null)
        {
            return null;
        }

        // A plain summary totals the rows of the group it is placed with, or the whole report.
        bool plain = obj is { IsGroupName: false, ReferenceIndex: int };
        RptSummary? summary = plain
            ? definition.PlainSummaries.ElementAtOrDefault(obj.ReferenceIndex!.Value)
            : definition.Summaries.FirstOrDefault(s => string.Equals(s.Name, obj.FieldName, StringComparison.OrdinalIgnoreCase));
        if (summary is null)
        {
            return null;
        }

        if (!Summarizes(summary.Function))
        {
            return null;
        }

        // A plain total covers its group (or the whole report); a running total, the rows since
        // it last reset up to this one (see SummaryTotals.RunningScope).
        IReadOnlyList<int>? rows = scope;
        if (summary.IsRunning && summary.Reset is not null && rowIndex is int printed)
        {
            rows = SummaryTotals.For(data).RunningScope(summary, printed, scope, definition);
            if (!SummaryTotals.For(data).TryTotal(summary, rows, printed, definition, out object? running))
            {
                return null;
            }

            return running is null ? "" : FormatFor(obj, running);
        }

        int? through = null;
        if (rows is null && !plain)
        {
            if (!summary.IsRunning || rowIndex is not int end)
            {
                return null;
            }

            through = end;
        }
        else if (rows is not null && summary.IsRunning)
        {
            through = rowIndex;
        }

        if (!SummaryTotals.For(data).TryTotal(summary, rows, through, definition, out object? total))
        {
            return null;
        }

        return total is null ? "" : FormatFor(obj, total);
    }

    /// <summary>
    /// A summary's value over some rows: a count, a number, or the latest or earliest value.
    /// Null when there is nothing to average or compare; false when the summarized field is
    /// neither a column nor a formula, or the function is not one the renderer works out.
    /// </summary>
    internal static bool TryAggregate(RptSummary summary, IEnumerable<int> rows, RptDefinition definition, DataTable data, out object? total)
    {
        total = null;
        return Summarizes(summary.Function) && SummaryTotals.For(data).TryTotal(summary, rows, definition, out total);
    }

    private static bool Summarizes(RptAggregate function) =>
        function is RptAggregate.Count or RptAggregate.DistinctCount or RptAggregate.Sum
            or RptAggregate.Average or RptAggregate.Minimum or RptAggregate.Maximum;

    internal static int CompareValues(object a, object b) =>
        a is IComparable comparable && a.GetType() == b.GetType()
            ? comparable.CompareTo(b)
            : string.Compare(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);

    internal static bool ToDecimal(object? value, out decimal number)
    {
        switch (value)
        {
            case null:
                number = 0;
                return false;
            case decimal d:
                number = d;
                return true;
            case int or long or short or byte or sbyte or ushort or uint or ulong:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            case double or float:
                number = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                return true;
            default:
                return decimal.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    NumberStyles.Number,
                    CultureInfo.InvariantCulture,
                    out number);
        }
    }

    /// <summary>The formatted value of a field object for a row, or null when there is none.</summary>
    public static string? ValueOf(RptObject obj, int? rowIndex, DataTable? data, CultureInfo? culture = null, RptDefinition? definition = null)
    {
        // Header and footer objects do not belong to a row; they read the first one.
        int row = rowIndex ?? 0;
        if (data is null || obj.FieldName is null || row >= data.Rows.Count)
        {
            return null;
        }

        // The collection's own lookup ignores case, as Crystal's field names do. Joined tables
        // that share a field name keep the later table's as "Table.Field".
        DataColumn? column = (obj.TableName is { } table ? data.Columns[$"{table}.{obj.FieldName}"] : null) ?? data.Columns[obj.FieldName];
        if (column is null || data.Rows[row].IsNull(column))
        {
            // A report that converts nulls prints a null number as 0, a null text as nothing.
            return column is not null && definition is { ConvertNullsToDefault: true } &&
                FormulaEvaluator.NullDefault(definition, obj.FieldName, column) is { } empty
                ? FormatFor(obj, empty, culture)
                : null;
        }

        // The type the report declares wins: a Date field prints no time even when the data
        // carries one (saved rows can read the bytes after a date as seconds), a DateTime field
        // always does. Only an untyped field goes by its column's values.
        bool hasTime = obj.ValueType switch
        {
            RptValueType.Date => false,
            RptValueType.DateTime => true,
            _ => HasTime(column),
        };
        return FormatFor(obj, data.Rows[row][column], culture, hasTime);
    }

    /// <summary>
    /// Whether a column holds date-times rather than dates: any of its values has a time of
    /// day. Worked out once per column.
    /// </summary>
    private static bool HasTime(DataColumn column)
    {
        const string key = "rpt.hasTime";
        if (column.ExtendedProperties[key] is bool known)
        {
            return known;
        }

        bool hasTime = column.Table!.Rows.Cast<DataRow>().Any(r => r[column] switch
        {
            DateTime d => d.TimeOfDay != TimeSpan.Zero,
            DateTimeOffset o => o.TimeOfDay != TimeSpan.Zero,
            _ => false,
        });
        column.ExtendedProperties[key] = hasTime;
        return hasTime;
    }

    /// <summary>The number format a field uses: its currency one when it holds currency.</summary>
    /// <remarks>An integer field prints no decimals, whatever its format stores.</remarks>
    private static RptNumberFormat? NumberFormatOf(RptObject obj) => obj.ValueType switch
    {
        RptValueType.Currency => obj.CurrencyFormat,
        <= RptValueType.Int32u when obj.NumberFormat is { DecimalPlaces: > 0 } format => format with { DecimalPlaces = 0 },
        _ => obj.NumberFormat,
    };

    /// <summary>
    /// Formats a value as the field prints it: a number by the field's number format, a date
    /// or date-time by its date and time formats when it stores them, anything else (and a
    /// field with none) by <see cref="Format(object?)"/>.
    /// </summary>

    public static string FormatFor(RptObject obj, object? value, CultureInfo? culture = null, bool? hasTime = null)
    {
        // A number prints by the field's currency format when the field holds currency and
        // by its number format otherwise.
        RptNumberFormat? numberFormat = NumberFormatOf(obj);
        if (numberFormat is not null && value is decimal or double or float or int or long or short or byte or sbyte or ushort or uint or ulong)
        {
            return numberFormat.Format(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
        }

        if (obj.DateFormat is null && obj.TimeFormat is null && obj.DateTimeFormat is null)
        {
            return Format(value);
        }

        DateTime? date = value switch
        {
            DateTime d => d,
            DateTimeOffset o => o.DateTime,
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            _ => null,
        };
        return date is DateTime when
            ? RptDateFormatter.Format(when, obj.DateFormat, obj.TimeFormat, obj.DateTimeFormat, culture ?? CultureInfo.CurrentCulture, hasTime)
            : Format(value);
    }

    /// <summary>Formats a value the way a first preview needs: grouped numbers, plain dates.</summary>
    public static string Format(object? value) => value switch
    {
        null or DBNull => "",
        DateTime date => date.TimeOfDay == TimeSpan.Zero
            ? date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture)
            : date.ToString("MM/dd/yyyy HH:mm", CultureInfo.InvariantCulture),
        decimal or double or float => Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("#,##0.00", CultureInfo.InvariantCulture),
        int or long or short => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString("#,##0", CultureInfo.InvariantCulture),
        bool flag => flag ? "Yes" : "No",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}
