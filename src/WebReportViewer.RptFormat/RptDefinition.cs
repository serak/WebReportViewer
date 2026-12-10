using System.Buffers.Binary;
using System.Text;
using System.Globalization;

namespace WebReportViewer.RptFormat;

/// <summary>What has been identified of a report definition so far.</summary>
public sealed class RptDefinition
{
    /// <summary>Report areas (page header, detail, group footer, ...) with their sections.</summary>
    public IReadOnlyList<RptArea> Areas { get; init; } = [];

    /// <summary>Database/formula fields the definition refers to.</summary>
    public IReadOnlyList<string> Fields { get; init; } = [];

    /// <summary>
    /// The declared value type of each database field the report uses, by column name, whether
    /// an object prints it or only a formula reads it.
    /// </summary>
    public IReadOnlyDictionary<string, RptValueType> FieldTypes { get; init; } = new Dictionary<string, RptValueType>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// File › Report Options › Convert Database NULL Values to Default: a null database field
    /// reads as its type's default (0, "", false), in formulas and where it prints.
    /// </summary>
    public bool ConvertNullsToDefault { get; init; }

    /// <summary>Groups the report sorts and breaks on, outermost first.</summary>
    public IReadOnlyList<RptGroup> Groups { get; init; } = [];

    /// <summary>Summaries (aggregates) the report defines, by name.</summary>
    public IReadOnlyList<RptSummary> Summaries { get; init; } = [];

    /// <summary>
    /// The plain (unnamed) summaries, such as "Sum of Orders.Order Amount", in file order: a
    /// field object refers to one by its index. Null entries are records that could not be read.
    /// </summary>
    public IReadOnlyList<RptSummary?> PlainSummaries { get; init; } = [];

    /// <summary>The report's explicit sorts (record 0x0029), such as a Top N group's sort on its total.</summary>
    public IReadOnlyList<RptSortField> SortFields { get; init; } = [];

    /// <summary>Formula fields the report defines, by name.</summary>
    public IReadOnlyList<RptFormula> Formulas { get; init; } = [];

    /// <summary>
    /// The record selection formula (Report › Selection Formulas › Record), or null when the
    /// report has none: only the records it gives true for print and count in totals. Stored
    /// as the formula named "Record Selection".
    /// </summary>
    public string? RecordSelectionFormula =>
        Formulas.FirstOrDefault(f => f.Name == "Record Selection" && f.Expression.Trim().Length > 0)?.Expression;

    /// <summary>
    /// Parameters the report prompts for, with the values it last saved (when the parameter
    /// stream could be read).
    /// </summary>
    public IReadOnlyList<RptParameter> Parameters { get; init; } = [];

    /// <summary>Objects placed on the report (text, field, line, box, ...).</summary>
    public IReadOnlyList<RptObject> Objects { get; init; } = [];

    /// <summary>The paper size and margins the report was saved with.</summary>
    public RptPageSetup PageSetup { get; init; } = RptPageSetup.Default;

    /// <summary>Reads the report definition from an .rpt file.</summary>
    /// <exception cref="InvalidDataException">The file has no readable Contents stream.</exception>
    public static RptDefinition Read(string path)
    {
        using CompoundFile file = CompoundFile.Open(path);
        CompoundFileEntry contents = file.Find("Contents")
            ?? throw new InvalidDataException("The report has no Contents stream.");
        RptDefinition definition = ReadPayload(ContentsCodec.Decode(file.ReadStream(contents))).ResolveImages(file);

        // The current parameter values live in their own stream, joined by global index.
        CompoundFileEntry? parameters = file.Find("ReportParametersStream");
        if (parameters is not null && definition.Parameters.Count > 0)
        {
            byte[] raw = file.ReadStream(parameters);
            definition = definition.WithParameterValues(ReadParameterValues(ContentsCodec.IsEncrypted(raw) ? ContentsCodec.Decode(raw) : raw));
        }

        return definition;
    }

    /// <summary>
    /// Fills in the bytes of picture objects from their "Embedding N/CONTENTS" storages.
    /// Returns the same definition when it has no pictures.
    /// </summary>
    public RptDefinition ResolveImages(CompoundFile file)
    {
        if (!Objects.Any(o => o.EmbeddingIndex is not null))
        {
            return this;
        }

        var resolved = new List<RptObject>(Objects.Count);
        foreach (RptObject obj in Objects)
        {
            CompoundFileEntry? entry = obj.EmbeddingIndex is { } index
                ? file.Find($"Embedding {index}/CONTENTS")
                : null;
            resolved.Add(entry is null ? obj : obj with { ImageData = file.ReadStream(entry) });
        }

        return new RptDefinition
        {
            Areas = Areas,
            Fields = Fields,
            FieldTypes = FieldTypes,
            ConvertNullsToDefault = ConvertNullsToDefault,
            Groups = Groups,
            Summaries = Summaries,
            PlainSummaries = PlainSummaries,
            SortFields = SortFields,
            Formulas = Formulas,
            Parameters = Parameters,
            Objects = resolved,
            PageSetup = PageSetup,
        };
    }

    /// <summary>Returns the definition with the saved values attached to its parameters.</summary>
    private RptDefinition WithParameterValues(IReadOnlyDictionary<int, object?> values)
    {
        return new RptDefinition
        {
            Areas = Areas,
            Fields = Fields,
            FieldTypes = FieldTypes,
            ConvertNullsToDefault = ConvertNullsToDefault,
            Groups = Groups,
            Summaries = Summaries,
            PlainSummaries = PlainSummaries,
            SortFields = SortFields,
            Formulas = Formulas,
            Parameters = Parameters
                .Select(p => values.TryGetValue(p.Index, out object? value) ? p with { Value = value } : p)
                .ToList(),
            Objects = Objects,
            PageSetup = PageSetup,
        };
    }

    /// <summary>
    /// Reads the current parameter values: 0x0031 records holding the global parameter index,
    /// the value type, a count and then the value. Dates are stored as a big-endian Julian day
    /// number, strings as a length byte followed by text.
    /// </summary>
    internal static Dictionary<int, object?> ReadParameterValues(ReadOnlySpan<byte> payload)
    {
        var values = new Dictionary<int, object?>();
        foreach (TslvRecord record in Tslv.Read(payload))
        {
            if (record.Tag != 0x31 || record.Data.Length < 12)
            {
                continue;
            }

            int index = BinaryPrimitives.ReadInt32BigEndian(record.Data);
            // The type and count are little-endian, unlike the index.
            int type = BinaryPrimitives.ReadInt32LittleEndian(record.Data.AsSpan(4));
            int count = BinaryPrimitives.ReadInt32LittleEndian(record.Data.AsSpan(8));
            if (count <= 0 || record.Data.Length < 16)
            {
                continue;
            }

            switch (type)
            {
                case 9:
                    // The 4-byte Julian day number sits after a one-byte length.
                    for (int i = 12; i + 4 <= record.Data.Length; i++)
                    {
                        int day = BinaryPrimitives.ReadInt32BigEndian(record.Data.AsSpan(i));
                        if (day is >= 1_721_000 and <= 2_600_000)
                        {
                            values[index] = JulianDayToDate(day);
                            break;
                        }
                    }

                    break;

                case 0x0B:
                    // A little-endian byte count, then a length byte and the text.
                    int length = BinaryPrimitives.ReadInt32LittleEndian(record.Data.AsSpan(12));
                    if (length > 0 && 16 + length <= record.Data.Length)
                    {
                        ReadOnlySpan<byte> text = record.Data.AsSpan(16, length);
                        values[index] = Encoding.UTF8.GetString(text[text[0] == text.Length ? 1.. : 0..]);
                    }

                    break;
            }
        }

        return values;
    }

    /// <summary>
    /// A stored Julian day number as a date. Crystal's stored day is one less than the
    /// calendar day (verified against the designer's preview).
    /// </summary>
    internal static DateTime JulianDayToDate(int day) => new DateTime(2000, 1, 1).AddDays(day - 2451545 + 1);

    /// <summary>Reads the definition from a decoded Contents payload.</summary>
    public static RptDefinition ReadPayload(ReadOnlySpan<byte> payload)
    {
        List<TslvNode> nodes = Tslv.ReadTree(payload).ToList();
        var areas = new List<(string Name, List<RptSection> Sections, RptAreaKind Kind)>();
        var fields = new List<string>();
        var groups = new List<RptGroup>();
        var summaries = new List<RptSummary>();
        var plainSummaries = new List<RptSummary?>();
        var sortFields = new List<RptSortField>();
        var formulas = new List<RptFormula>();
        var parameters = new List<RptParameter>();
        var objects = new List<ObjectBuilder>();
        ObjectBuilder? currentObject = null;
        var pendingText = new PendingText();
        bool sectionFormatNext = false;
        bool areaFormatNext = false;
        var hiddenAreas = new HashSet<int>();
        var sectionConditions = new List<(int Area, int Section, int Formula)>();
        var areaPaging = new Dictionary<int, (bool Before, bool After, bool KeepTogether)>();

        foreach (TslvNode node in nodes)
        {
            switch (node.Record.Tag)
            {
                case Tags.Area:
                {
                    string areaName = NameOf(node.Record.Data);
                    areas.Add((areaName, [], RptArea.KindOf(areaName)));
                    areaFormatNext = true;
                    currentObject = null;
                    pendingText = default;
                    break;
                }

                case Tags.ReportHeaderBand or Tags.PageHeaderBand or Tags.GroupHeaderBand or Tags.DetailBand
                    or Tags.GroupFooterBand or Tags.ReportFooterBand or Tags.PageFooterBand when areas.Count > 0:
                    // The band record wrapping a section says what kind of area it belongs to,
                    // whatever the area is called (a group area is often named after its field).
                    areas[^1] = areas[^1] with { Kind = BandKind(node.Record.Tag) };
                    break;

                case Tags.SectionFormatHeader:
                    sectionFormatNext = true;
                    areaFormatNext = false;
                    break;

                case Tags.Format when sectionFormatNext:
                {
                    // The format record after a section's 0x009D header is that section's.
                    sectionFormatNext = false;
                    if (areas.Count > 0 && areas[^1].Sections.Count > 0 && SectionSuppressed(node))
                    {
                        List<RptSection> sections = areas[^1].Sections;
                        sections[^1] = sections[^1] with { Suppressed = true };
                    }

                    if (areas.Count > 0 && areas[^1].Sections.Count > 0 && ConditionIndex(node.Record.Data, "Section_Visibility") is int sectionCondition)
                    {
                        sectionConditions.Add((areas.Count - 1, areas[^1].Sections.Count - 1, sectionCondition));
                    }

                    break;
                }

                case Tags.Format when areaFormatNext:
                    // The first format record after an area, before its sections, is the area's.
                    areaFormatNext = false;
                    if (areas.Count > 0 && AreaHidden(node))
                    {
                        hiddenAreas.Add(areas.Count - 1);
                    }

                    if (areas.Count > 0)
                    {
                        areaPaging[areas.Count - 1] = AreaPaging(node);
                    }

                    break;

                case Tags.Field:
                {
                    TslvNode? name = Descendants(node, Tags.FieldName).FirstOrDefault();
                    if (name is not null)
                    {
                        fields.Add(NameOf(name.Record.Data));
                    }

                    break;
                }

                case Tags.ParameterRecord:
                {
                    // The tree splits a record into children only when little data trails them;
                    // when it left this one whole, the name record leads its payload.
                    TslvRecord? nameRecord = Descendants(node, Tags.FieldName).FirstOrDefault()?.Record
                        ?? Tslv.Read(node.Record.Data).Take(1).Where(r => r.Tag == Tags.FieldName).Select(r => (TslvRecord?)r).FirstOrDefault();
                    string? name = nameRecord is { } nameData ? Mutf8(nameData.Data, 0) : null;
                    // Right after the nested name record: the global parameter index as a
                    // big-endian u16 (the key the parameter stream joins values by), three
                    // bytes, then the prompt's length byte and text.
                    int end = nameRecord?.End ?? -1;
                    int index = end >= 0 && end + 2 <= node.Record.Data.Length
                        ? BinaryPrimitives.ReadUInt16BigEndian(node.Record.Data.AsSpan(end))
                        : -1;
                    string? prompt = null;
                    if (end >= 0 && end + 6 <= node.Record.Data.Length)
                    {
                        int length = node.Record.Data[end + 5];
                        if (length > 0 && end + 6 + length <= node.Record.Data.Length)
                        {
                            prompt = Encoding.UTF8.GetString(node.Record.Data, end + 6, length - 1);
                        }
                    }

                    if (name is not null && index >= 0)
                    {
                        parameters.Add(new RptParameter { Name = name, Index = index, Prompt = prompt });
                    }

                    break;
                }

                case Tags.Object:
                {
                    // Fields carry their own position record (0x00BE) after the object.
                    TslvNode? core = Descendants(node, Tags.ObjectCore).FirstOrDefault();
                    if (core is not null)
                    {
                        currentObject = new ObjectBuilder(NameOf(core.Record.Data), node.Record.Offset)
                        {
                            Kind = "field",
                            Area = areas.Count > 0 ? areas[^1].Name : null,
                            Section = CurrentSection(areas),
                        };
                        (currentObject.Width, currentObject.Height) = SizeOf(core.Record.Data);
                        (currentObject.Kind2, currentObject.Table, currentObject.Field, currentObject.Reference) = ReferenceOf(node.Record.Data);
                        if (node.Children.Contains(core))
                        {
                            (currentObject.ReferenceName, currentObject.ReferenceCode, currentObject.ReferenceIndex) = ReferenceCodeOf(node.Record.Data, core.Record.End);
                        }

                        objects.Add(currentObject);
                    }

                    break;
                }

                case Tags.TextObject when currentObject is { Kind: "text", Parts.Count: > 0 }:
                {
                    // Text after a field embedded in the same text object.
                    string more = TextOf(node.Record.Data);
                    currentObject.Parts.Add(new RptTextPart { Text = more });
                    currentObject.Text += more;
                    break;
                }

                case Tags.EmbeddedField when currentObject is { Kind: "text" }:
                {
                    (RptReferenceKind kind, string? table, string? field, _) = ReferenceOf(node.Record.Data);
                    if (kind == RptReferenceKind.None)
                    {
                        break;
                    }

                    if (currentObject.Parts.Count == 0 && !string.IsNullOrEmpty(currentObject.Text))
                    {
                        currentObject.Parts.Add(new RptTextPart { Text = currentObject.Text });
                    }

                    currentObject.Parts.Add(new RptTextPart { ReferenceKind = kind, TableName = table, FieldName = field });
                    break;
                }

                case Tags.TextObject:
                {
                    // A text's core and position records come before its text record, so
                    // they were collected as pending attributes.
                    string text = TextOf(node.Record.Data);
                    currentObject = new ObjectBuilder(string.IsNullOrEmpty(pendingText.Name) ? text : pendingText.Name, node.Record.Offset)
                    {
                        Kind = "text",
                        Text = text,
                        Area = areas.Count > 0 ? areas[^1].Name : null,
                        Section = CurrentSection(areas),
                        Left = pendingText.Left,
                        Top = pendingText.Top,
                        Width = pendingText.Width,
                        Height = pendingText.Height,
                        Alignment = pendingText.Alignment,
                        CanGrow = pendingText.CanGrow,
                        Suppressed = pendingText.Suppressed,
                        SuppressCondition = pendingText.SuppressCondition,
                        HasPosition = pendingText.HasPosition,
                        Border = pendingText.Border,
                        LineStyle = pendingText.LineStyle,
                        LineWidth = pendingText.LineWidth,
                    };
                    objects.Add(currentObject);
                    pendingText = default;
                    break;
                }

                case Tags.PictureObject:
                {
                    // A picture wraps its core one level deeper than other objects; the
                    // image bytes live in an "Embedding N" storage named by a later 0x00BD.
                    TslvNode? core = Descendants(node, Tags.ObjectCore).FirstOrDefault();
                    if (core is not null)
                    {
                        currentObject = new ObjectBuilder(NameOf(core.Record.Data), node.Record.Offset)
                        {
                            Kind = "picture",
                            Area = areas.Count > 0 ? areas[^1].Name : null,
                            Section = CurrentSection(areas),
                        };
                        (currentObject.Width, currentObject.Height) = SizeOf(core.Record.Data);
                        objects.Add(currentObject);
                    }

                    break;
                }

                case Tags.LineObject:
                {
                    // A line or box: its geometry (width and height, one of them zero for a
                    // line) is in a core nested through 0xA9, then a 0xBE position and a
                    // 0xED adornment saying whether it is a box or a line.
                    TslvNode? core = Descendants(node, Tags.ObjectCore).FirstOrDefault();
                    if (core is not null)
                    {
                        currentObject = new ObjectBuilder(NameOf(core.Record.Data), node.Record.Offset)
                        {
                            Kind = "line",
                            Area = areas.Count > 0 ? areas[^1].Name : null,
                            Section = CurrentSection(areas),
                        };
                        (currentObject.Width, currentObject.Height) = SizeOf(core.Record.Data);
                        objects.Add(currentObject);
                    }

                    break;
                }

                case Tags.OleReference when currentObject is { Kind: "picture" } && node.Record.Data.Length >= 4:
                    currentObject.EmbeddingIndex =
                        (node.Record.Data[0] << 24) | (node.Record.Data[1] << 16) | (node.Record.Data[2] << 8) | node.Record.Data[3];
                    // The picture ends here; the next object's position must not land on it.
                    currentObject = null;
                    break;

                case Tags.TextObjectCore:
                {
                    // The core record names the text object (e.g. "Text20") and holds its
                    // size. It precedes the text record it belongs to, and so does every record
                    // in between: none of them is the previous object's any more.
                    currentObject = null;
                    TslvNode? core = Descendants(node, Tags.ObjectCore).FirstOrDefault();
                    if (core is not null)
                    {
                        pendingText.Name = NameOf(core.Record.Data);
                        (pendingText.Width, pendingText.Height) = SizeOf(core.Record.Data);
                    }

                    break;
                }

                case Tags.ObjectPosition when node.Record.Data.Length >= 4:
                {
                    // Two big-endian values, read as (left, top) in twips. A field owns
                    // the record that follows it; for a text it is the position of the next
                    // text object, whose records come before its text record.
                    int at = 0;
                    int left = PositionValue(node.Record.Data, ref at);
                    int top = PositionValue(node.Record.Data, ref at);
                    if (currentObject is not null && currentObject.Kind != "text" && !currentObject.HasPosition)
                    {
                        currentObject.Left = left;
                        currentObject.Top = top;
                        currentObject.HasPosition = true;
                    }
                    else
                    {
                        pendingText.Left = left;
                        pendingText.Top = top;
                        pendingText.HasPosition = true;
                    }

                    break;
                }

                case Tags.Font when currentObject is not null:
                    (currentObject.FontName, currentObject.FontSize, currentObject.FontBold, currentObject.FontItalic) = FontOf(node.Record.Data);
                    break;

                case Tags.DateFormatWrapper or Tags.TimeFormatWrapper or Tags.DateTimeFormatWrapper
                    when currentObject is not null && (currentObject.Kind == "field" || currentObject.Parts.Count > 0):
                {
                    // A field's typed formats follow it: each wrapper holds its value record,
                    // whose tag is one less. A field embedded in a text has them too.
                    byte[]? values = Tslv.Read(node.Record.Data).FirstOrDefault(r => r.Tag == node.Record.Tag - 1).Data;
                    switch (node.Record.Tag)
                    {
                        case Tags.DateFormatWrapper:
                            currentObject.DateFormat = RptDateFormatter.ReadDate(values);
                            break;
                        case Tags.TimeFormatWrapper:
                            currentObject.TimeFormat = RptDateFormatter.ReadTime(values);
                            break;
                        default:
                            currentObject.DateTimeFormat = RptDateFormatter.ReadDateTime(values);
                            break;
                    }

                    break;
                }

                case Tags.NumberFormatWrapper when currentObject is not null && (currentObject.Kind == "field" || currentObject.Parts.Count > 0):
                    currentObject.NumberFormats.Add(RptNumberFormat.Read(
                        Tslv.Read(node.Record.Data).FirstOrDefault(r => r.Tag == Tags.NumberFormatWrapper - 1).Data));
                    break;

                case Tags.ObjectProperties:
                {
                    (RptAlignment alignment, bool canGrow, bool suppressed) = ObjectFormatOf(node.Record.Data);
                    int? suppressCondition = ConditionIndex(node.Record.Data, "Object_Visibility");
                    if (currentObject is not null && currentObject.Kind != "text")
                    {
                        currentObject.Alignment = alignment;
                        currentObject.CanGrow = canGrow;
                        currentObject.Suppressed = suppressed;
                        currentObject.SuppressCondition = suppressCondition;
                    }
                    else
                    {
                        pendingText.Alignment = alignment;
                        pendingText.CanGrow = canGrow;
                        pendingText.Suppressed = suppressed;
                        pendingText.SuppressCondition = suppressCondition;
                    }

                    break;
                }

                case Tags.TextFormat when node.Record.Data.Length > 12 && node.Record.Data[12] is >= 1 and <= 4:
                    // Belongs to the text record that follows, after its properties record.
                    pendingText.Alignment = (RptAlignment)node.Record.Data[12];
                    break;

                case Tags.ObjectAdornment:
                {
                    // The adornment wraps the border record; like the position, it follows
                    // the object a field belongs to but precedes the text it belongs to.
                    (RptBorderShape border, RptLineStyle lineStyle, int lineWidth) = BorderOf(node.Record.Data);
                    if (currentObject is not null && currentObject.Kind != "text")
                    {
                        currentObject.Border = border;
                        currentObject.LineStyle = lineStyle;
                        currentObject.LineWidth = lineWidth;
                    }
                    else
                    {
                        pendingText.Border = border;
                        pendingText.LineStyle = lineStyle;
                        pendingText.LineWidth = lineWidth;
                    }

                    break;
                }
            }

            // Sections follow their area as sibling records (usually wrapped in other
            // records), so they are attached to the most recent area.
            if (areas.Count > 0)
            {
                foreach (TslvNode section in SelfAndDescendants(node, Tags.Section))
                {
                    areas[^1].Sections.Add(SectionOf(section.Record.Data));
                }
            }

            foreach (TslvNode group in SelfAndDescendants(node, Tags.GroupCondition))
            {
                if (GroupOf(group.Record.Data, groups.Count) is { } parsed)
                {
                    groups.Add(parsed);
                }
            }

            foreach (TslvNode summary in SelfAndDescendants(node, Tags.SummaryDefinition))
            {
                if (SummaryOf(summary) is { } parsedSummary)
                {
                    summaries.Add(parsedSummary);
                }
            }

            foreach (TslvNode summary in SelfAndDescendants(node, Tags.PlainSummaryDefinition))
            {
                plainSummaries.Add(SummaryOf(summary, named: false));
            }

            foreach (TslvNode sort in SelfAndDescendants(node, Tags.SortField))
            {
                if (SortFieldOf(sort.Record.Data) is { } parsedSort)
                {
                    sortFields.Add(parsedSort);
                }
            }

            foreach (TslvNode formula in SelfAndDescendants(node, Tags.FormulaDefinition))
            {
                if (FormulaOf(formula) is { } parsedFormula)
                {
                    formulas.Add(parsedFormula);
                }
            }
        }

        (Dictionary<string, RptValueType> fieldTypes, Dictionary<string, RptValueType> formulaTypes) = ResolveValueTypes(nodes, objects);
        formulas = formulas.Select(f => formulaTypes.TryGetValue(f.Name, out RptValueType type) ? f with { ValueType = type } : f).ToList();

        // Conditional formulas are referenced by their position among all formula records.
        List<TslvNode> formulaBases = nodes.SelectMany(n => SelfAndDescendants(n, Tags.FormulaBase)).ToList();
        string? Condition(int? index, string name)
        {
            if (index is not int at || at < 0 || at >= formulaBases.Count || FormulaOfBase(formulaBases[at]) is not { } formula)
            {
                return null;
            }

            // The reference names the formula it points at; a mismatch means a wrong index.
            return string.Equals(formula.Name, name, StringComparison.Ordinal) && formula.Expression.Trim().Length > 0
                ? formula.Expression
                : null;
        }

        foreach ((int area, int section, int formula) in sectionConditions)
        {
            List<RptSection> sections = areas[area].Sections;
            sections[section] = sections[section] with { SuppressFormula = Condition(formula, "Section_Visibility") };
        }

        return new RptDefinition
        {
            PageSetup = PageSetupOf(nodes),
            ConvertNullsToDefault = ConvertsNulls(nodes),
            Areas = areas.Select((a, i) => new RptArea
            {
                Name = a.Name,
                Sections = a.Sections,
                Kind = a.Kind,
                Hidden = hiddenAreas.Contains(i),
                NewPageBefore = areaPaging.GetValueOrDefault(i).Before,
                NewPageAfter = areaPaging.GetValueOrDefault(i).After,
                KeepTogether = areaPaging.GetValueOrDefault(i).KeepTogether,
            }).ToList(),
            Fields = fields,
            FieldTypes = fieldTypes,
            Groups = groups,
            Summaries = summaries,
            PlainSummaries = plainSummaries,
            SortFields = sortFields,
            Formulas = formulas,
            Parameters = parameters,
            Objects = objects.Select(o => new RptObject { Name = o.Name, Kind = o.Kind, Text = o.Text, TextParts = o.Parts.Count > 0 ? o.Parts : null, Offset = o.Offset, Left = o.Left, Top = o.Top, Width = o.Width, Height = o.Height, Area = o.Area, Section = o.Section, ReferenceKind = o.ReferenceCode == 2 ? RptReferenceKind.Summary : o.Kind2, ReferenceIndex = o.ReferenceCode switch { 2 => o.ReferenceIndex, 4 => GroupLevelOf(o.ReferenceName), _ => null }, IsGroupName = o.ReferenceCode == 4, Reference = o.Reference, TableName = o.Table, FieldName = o.Field, FontName = o.FontName, FontSize = o.FontSize, FontBold = o.FontBold, FontItalic = o.FontItalic, Alignment = o.Alignment, CanGrow = o.CanGrow, Suppressed = o.Suppressed, EmbeddingIndex = o.EmbeddingIndex, Border = o.Border, LineStyle = o.LineStyle, LineWidth = o.LineWidth, DateFormat = o.DateFormat, TimeFormat = o.TimeFormat, DateTimeFormat = o.DateTimeFormat, ValueType = o.ValueType, CurrencyFormat = o.NumberFormats.ElementAtOrDefault(0), NumberFormat = o.NumberFormats.ElementAtOrDefault(1), SuppressFormula = Condition(o.SuppressCondition, "Object_Visibility") }).ToList(),
        };
    }

    /// <summary>
    /// The reference after a field object's core record: the referenced name as a
    /// length-prefixed string, then a kind code, a filler byte and a little-endian index.
    /// </summary>
    private static (string? Name, int Code, int Index) ReferenceCodeOf(byte[] data, int at)
    {
        string? name = Mutf8(data, at, out int consumed);
        int end = at + consumed;
        return consumed > 0 && end + 4 <= data.Length
            ? (name, data[end], data[end + 2] | (data[end + 3] << 8))
            : (null, -1, 0);
    }

    /// <summary>The level of the group a group name names ("Group #2 Name" is level 1), or null.</summary>
    private static int? GroupLevelOf(string? reference)
    {
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(reference ?? "", @"^Group #(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out int number) && number > 0 ? number - 1 : null;
    }

    /// <summary>
    /// Gives each field object the type of the value it prints, from the definition it
    /// refers to: a database field (0x0073) by its column name, a formula (0x0077) by name,
    /// a summary (0x007F) or running total (0x0080) by its index among them. Each holds a
    /// 0x0071 named-value record whose name is followed by the type code.
    /// </summary>
    private static (Dictionary<string, RptValueType> Fields, Dictionary<string, RptValueType> Formulas) ResolveValueTypes(List<TslvNode> nodes, List<ObjectBuilder> objects)
    {
        List<(string Name, RptValueType? Type)> Typed(int outer, int inner) => nodes
            .SelectMany(n => SelfAndDescendants(n, outer))
            .Select(n => n.Children.FirstOrDefault(c => c.Record.Tag == inner))
            .Where(b => b is not null)
            .Select(b => NamedValueOf(b!))
            .ToList();

        var columns = new Dictionary<string, RptValueType?>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, RptValueType? type) in Typed(Tags.Field, Tags.Field - 1))
        {
            columns.TryAdd(name, type);
        }

        List<(string Name, RptValueType? Type)> formulas = Typed(Tags.FormulaDefinition, Tags.FormulaBase);
        List<(string Name, RptValueType? Type)> summaries = Typed(Tags.PlainSummaryDefinition, Tags.SummaryBase);
        List<(string Name, RptValueType? Type)> runningTotals = Typed(Tags.SummaryDefinition, Tags.SummaryBase);

        foreach (ObjectBuilder obj in objects)
        {
            string name = obj.ReferenceName ?? "";
            obj.ValueType = obj.ReferenceCode switch
            {
                0 => columns.GetValueOrDefault(name[(name.LastIndexOf('.') + 1)..]),
                1 => formulas.FirstOrDefault(f => "@" + f.Name == name).Type,
                2 => summaries.ElementAtOrDefault(obj.ReferenceIndex).Type,
                9 => runningTotals.ElementAtOrDefault(obj.ReferenceIndex).Type,
                _ => null,
            };
        }

        var fieldTypes = new Dictionary<string, RptValueType>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, RptValueType? type) in columns)
        {
            if (type is RptValueType known)
            {
                fieldTypes[name] = known;
            }
        }

        var formulaTypes = new Dictionary<string, RptValueType>(StringComparer.OrdinalIgnoreCase);
        foreach ((string name, RptValueType? type) in formulas)
        {
            if (type is RptValueType known && name.Length > 0)
            {
                formulaTypes.TryAdd(name.TrimStart('@'), known);
            }
        }

        return (fieldTypes, formulaTypes);
    }

    /// <summary>
    /// The name and value type of a definition's 0x0071 record: a length-prefixed name, then
    /// the type code. The record is a child of the base, or the base's first record when the
    /// tree left the base undivided.
    /// </summary>
    private static (string Name, RptValueType? Type) NamedValueOf(TslvNode baseNode)
    {
        byte[]? data = baseNode.Children.FirstOrDefault(c => c.Record.Tag == Tags.FieldName)?.Record.Data;
        if (data is null)
        {
            try
            {
                data = Tslv.Read(baseNode.Record.Data).Take(1).Where(r => r.Tag == Tags.FieldName).Select(r => r.Data).FirstOrDefault();
            }
            catch (Exception e) when (e is FormatException or ArgumentException or IndexOutOfRangeException)
            {
                data = null;
            }
        }

        if (data is null)
        {
            return ("", null);
        }

        string name = Mutf8(data, 0, out int consumed) ?? "";
        int code = consumed > 0 && consumed < data.Length ? data[consumed] : -1;
        return (name, code is >= 0 and <= 15 ? (RptValueType)code : null);
    }

    /// <summary>
    /// The page: the paper rectangle (0x018E, width then height as big-endian twips, already
    /// turned for landscape) and the margins (0x0066: three narrowing enums, then left, right,
    /// top and bottom as big-endian twips, where int.MinValue means the quarter-inch default).
    /// A report that stores no rectangle takes the paper from its printer settings (0x0007, see
    /// <see cref="DevmodePaper"/>).
    /// </summary>
    private static RptPageSetup PageSetupOf(List<TslvNode> nodes)
    {
        RptPageSetup page = RptPageSetup.Default;
        TslvNode? devmode = nodes.SelectMany(n => SelfAndDescendants(n, Tags.PageDevmode)).FirstOrDefault(n => n.Record.Schema == 0x0700);
        if (devmode is not null && DevmodePaper(devmode.Record.Data) is (int devmodeWidth, int devmodeHeight))
        {
            page = page with { Width = devmodeWidth, Height = devmodeHeight };
        }

        TslvNode? paper = nodes.SelectMany(n => SelfAndDescendants(n, Tags.PaperRect)).FirstOrDefault(n => n.Record.Schema == 0x0700);
        if (paper is { Record.Data: { Length: >= 8 } rect })
        {
            int width = BinaryPrimitives.ReadInt32BigEndian(rect);
            int height = BinaryPrimitives.ReadInt32BigEndian(rect.AsSpan(4));
            if (width is > 0 and <= 1_000_000 && height is > 0 and <= 1_000_000)
            {
                page = page with { Width = width, Height = height };
            }
        }

        TslvNode? setup = nodes.SelectMany(n => SelfAndDescendants(n, Tags.PageSetup)).FirstOrDefault(n => n.Record.Schema == 0x0700);
        if (setup is { Record.Data: { } data })
        {
            int at = 0;
            for (int i = 0; i < 3 && at < data.Length; i++)
            {
                at += (data[at] & 0x80) != 0 ? 2 : 1; // a narrowing 16-bit value
            }

            if (at + 16 <= data.Length)
            {
                int Margin(int index, int limit)
                {
                    int value = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at + 4 * index));
                    return value == int.MinValue || value < 0 || value >= limit ? RptPageSetup.DefaultMargin : value;
                }

                page = page with
                {
                    MarginLeft = Margin(0, page.Width / 2),
                    MarginRight = Margin(1, page.Width / 2),
                    MarginTop = Margin(2, page.Height / 2),
                    MarginBottom = Margin(3, page.Height / 2),
                };
            }
        }

        return page;
    }

    /// <summary>
    /// Whether the report options (0x0160: a 16-bit value, a narrowing value, then "Convert
    /// Database NULL Values to Default" as a 16-bit value) convert null database fields.
    /// </summary>
    private static bool ConvertsNulls(List<TslvNode> nodes)
    {
        byte[]? data = nodes.SelectMany(n => SelfAndDescendants(n, Tags.ReportOptions)).FirstOrDefault(n => n.Record.Schema == 0x0700)?.Record.Data;
        if (data is null || data.Length < 3)
        {
            return false;
        }

        int at = 2 + ((data[2] & 0x80) != 0 ? 2 : 1);
        return at + 2 <= data.Length && (data[at] | data[at + 1]) != 0;
    }

    /// <summary>
    /// The paper of the report's printer settings (0x0007, the fields of a Windows DEVMODE in
    /// big-endian): a u32 of which fields are set, the orientation (1 portrait, 2 landscape), the
    /// paper size (a DMPAPER code), then, when their bits are set, the paper length and width in
    /// tenths of a millimetre. Width and height in twips as printed, or null when the size is
    /// not known.
    /// </summary>
    internal static (int Width, int Height)? DevmodePaper(byte[] data)
    {
        if (data.Length < 8)
        {
            return null;
        }

        uint fields = BinaryPrimitives.ReadUInt32BigEndian(data);
        int orientation = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        int size = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        (int Short, int Long)? paper = size switch
        {
            1 or 2 or 18 => (12240, 15840),   // Letter, Letter Small, Note
            3 or 4 or 17 => (15840, 24480),   // Tabloid, Ledger, 11x17
            5 => (12240, 20160),              // Legal
            6 => (7920, 12240),               // Statement
            7 => (10440, 15120),              // Executive
            8 => (16838, 23811),              // A3
            9 or 10 => (11906, 16838),        // A4, A4 Small
            11 => (8391, 11906),              // A5
            12 => (14173, 20069),             // B4
            13 => (10319, 14571),             // B5
            14 => (12240, 18720),             // Folio
            15 => (12701, 15309),             // Quarto
            16 => (14400, 20160),             // 10x14
            _ => null,
        };

        // A custom size: the length and width, in tenths of a millimetre, follow when set.
        if (paper is null && (fields & 0x0C) == 0x0C && data.Length >= 12)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8)) * 1440 / 254;
            int width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(10)) * 1440 / 254;
            if (length > 0 && width > 0)
            {
                paper = (Math.Min(width, length), Math.Max(width, length));
            }
        }

        if (paper is not (int shortSide, int longSide))
        {
            return null;
        }

        return orientation == 2 ? (longSide, shortSide) : (shortSide, longSide);
    }

    /// <summary>
    /// A group record (0x00E5): a length-prefixed MUTF-8 "Table.FieldName", then six bytes
    /// whose fourth and fifth are the date interval and the sort direction. Cross-tab and
    /// chart axes use the same tag, so only records that name "@Group #" are report groups.
    /// </summary>
    private static RptGroup? GroupOf(byte[] data, int level)
    {
        if (data.Length < 8 || !ContainsAscii(data, "@Group #"))
        {
            return null;
        }

        int length = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
        if (length <= 1 || 4 + length > data.Length)
        {
            return null;
        }

        string tableField = Encoding.UTF8.GetString(data, 4, length - 1);
        int consumed = 4 + length;
        int dot = tableField.IndexOf('.');
        string table = dot > 0 ? tableField[..dot] : "";
        string field = dot >= 0 ? tableField[(dot + 1)..] : tableField;
        if (field.Length == 0)
        {
            return null;
        }

        int sort = consumed + 4 < data.Length ? data[consumed + 4] : 0;

        // After the six bytes: a length-prefixed name ("Others"), a byte, and how many groups
        // a Top or Bottom N keeps as a big-endian u16 (0 keeps them all).
        int topN = 0;
        if (Mutf8(data, consumed + 6, out int othersLength) is not null && consumed + 6 + othersLength + 3 <= data.Length)
        {
            topN = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(consumed + 6 + othersLength + 1));
        }

        return new RptGroup
        {
            Level = level,
            TableName = table,
            FieldName = field,
            SortOrder = sort is >= 0 and <= 3 ? (RptGroupSortOrder)sort : RptGroupSortOrder.Ascending,
            TopN = topN,
        };
    }

    /// <summary>
    /// A sort (0x0029): the sorted field's name as a length-prefixed string ("Command.POSTINGDATE",
    /// "Sum of Orders.Order Amount"), then its kind (0 database field, 1 formula, 2 plain
    /// summary), its index as a big-endian u16, and 1 when the sort is descending.
    /// </summary>
    private static RptSortField? SortFieldOf(byte[] data)
    {
        string? name = Mutf8(data, 0, out int consumed);
        if (name is null || consumed + 4 > data.Length)
        {
            return null;
        }

        return new RptSortField
        {
            Name = name,
            Kind = data[consumed] switch
            {
                0 => RptSortKind.Field,
                1 => RptSortKind.Formula,
                2 => RptSortKind.Summary,
                _ => RptSortKind.Other,
            },
            Index = (data[consumed + 1] << 8) | data[consumed + 2],
            Descending = data[consumed + 3] != 0,
        };
    }

    private static bool ContainsAscii(byte[] data, string value)
    {
        for (int i = 0; i + value.Length <= data.Length; i++)
        {
            int j = 0;
            while (j < value.Length && data[i + j] == value[j])
            {
                j++;
            }

            if (j == value.Length)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A summary definition (0x0080): a 0x007E base holding a 0x0071 name record, then -
    /// right after it - the aggregate code (int16 LE), its N (int16 BE) and the summarized
    /// "Table.Column" as MUTF-8.
    /// </summary>
    /// <remarks>
    /// A plain summary (0x007F, <paramref name="named"/> false) has the same base with an empty
    /// name. Which group it totals is not stored with it: it totals the group whose header or
    /// footer it is placed in, as Crystal allows nowhere else.
    /// </remarks>
    private static RptSummary? SummaryOf(TslvNode node, bool named = true)
    {
        TslvNode? baseNode = node.Children.FirstOrDefault(c => c.Record.Tag == Tags.SummaryBase);
        TslvNode? nameNode = baseNode?.Children.FirstOrDefault(c => c.Record.Tag == Tags.FieldName);
        if (nameNode is null)
        {
            return null;
        }

        string? name = Mutf8(nameNode.Record.Data, 0);
        if (named ? string.IsNullOrEmpty(name) : name is null)
        {
            return null;
        }

        byte[] data = baseNode!.Record.Data;
        int after = nameNode.Record.End;
        RptAggregate function = RptAggregate.Sum;
        string table = "";
        string field = "";
        if (after + 4 <= data.Length)
        {
            int code = data[after] | (data[after + 1] << 8);
            int n = (data[after + 2] << 8) | data[after + 3];
            function = AggregateOf(code, n);
            string? summarized = Mutf8(data, after + 4, out _);
            if (!string.IsNullOrEmpty(summarized))
            {
                int dot = summarized.IndexOf('.');
                table = dot > 0 ? summarized[..dot] : "";
                field = dot >= 0 ? summarized[(dot + 1)..] : summarized;
            }
        }

        // Only running totals carry a name ({#name}); plain summaries are unnamed and are
        // skipped above. Checked against Crystal's RunningTotalFields on both corpora: all 101
        // named records are running totals. The byte after the summarized field, once read
        // as the running flag, is 1 exactly when that field is a formula.
        var summary = new RptSummary { Name = name, Function = function, TableName = table, FieldName = field, IsRunning = named };
        return named && RunningConditions(node.Record.Data, baseNode.Record.End) is { } conditions
            ? summary with { Reset = conditions.Reset, Evaluate = conditions.Evaluate }
            : summary;
    }

    /// <summary>
    /// A running total's two conditions, right after its 0x007E base: when it starts again, then
    /// which rows it takes. Each is a narrowing kind (0 none, 1 on change of a field, 2 on change
    /// of a group, 3 a formula), then for kinds 1 and 3 a field reference (MUTF-8 "Table.Field"
    /// or "@formula", a narrowing kind and a 16-bit index) and for kind 2 the group's number,
    /// counted from 1 for the outermost, as a big-endian u16.
    /// </summary>
    private static (RptTotalCondition Reset, RptTotalCondition Evaluate)? RunningConditions(byte[] data, int at)
    {
        RptTotalCondition? Read()
        {
            if (at >= data.Length)
            {
                return null;
            }

            int kind = (data[at] & 0x80) != 0 && at + 1 < data.Length ? ((data[at] & 0x7F) << 8) | data[at + 1] : data[at];
            at += (data[at] & 0x80) != 0 ? 2 : 1;
            switch (kind)
            {
                case 0:
                    return RptTotalCondition.None;
                case 1 or 3:
                    string? reference = Mutf8(data, at, out int consumed);
                    if (reference is null || consumed <= 0 || at + consumed + 3 > data.Length)
                    {
                        return null;
                    }

                    at += consumed;
                    at += (data[at] & 0x80) != 0 ? 3 : 2; // the reference's kind, then its index
                    return new RptTotalCondition(kind == 1 ? RptTotalConditionKind.OnChangeOfField : RptTotalConditionKind.OnFormula) { Field = reference };
                case 2:
                    if (at + 2 > data.Length)
                    {
                        return null;
                    }

                    int group = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at));
                    at += 2;
                    return new RptTotalCondition(RptTotalConditionKind.OnChangeOfGroup) { Group = group - 1 };
                default:
                    return null;
            }
        }

        return Read() is { } reset && Read() is { } evaluate ? (reset, evaluate) : null;
    }

    /// <summary>
    /// A formula definition (0x0077): a 0x0076 base holding the 0x0071 name, then a
    /// big-endian dependency count, that many length-prefixed dependency strings (each
    /// followed by three filler bytes), and the formula text as MUTF-8.
    /// </summary>
    private static RptFormula? FormulaOf(TslvNode node)
    {
        TslvNode? baseNode = node.Children.FirstOrDefault(c => c.Record.Tag == Tags.FormulaBase);
        return baseNode is null ? null : FormulaOfBase(baseNode);
    }

    /// <summary>A formula from its 0x0076 base record: the name, then the text.</summary>
    private static RptFormula? FormulaOfBase(TslvNode baseNode)
    {
        // The tree splits a record into children only when little data trails them; a long
        // formula text after the name record leaves the base undivided, so read it directly.
        TslvRecord? nameRecord = baseNode.Children.FirstOrDefault(c => c.Record.Tag == Tags.FieldName)?.Record
            ?? Tslv.Read(baseNode.Record.Data).Take(1).Where(r => r.Tag == Tags.FieldName).Select(r => (TslvRecord?)r).FirstOrDefault();
        if (nameRecord is not { } nameData)
        {
            return null;
        }

        string? name = Mutf8(nameData.Data, 0);
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        byte[] data = baseNode.Record.Data;
        int offset = nameData.End;
        if (offset + 2 > data.Length)
        {
            return new RptFormula { Name = name, Expression = "" };
        }

        int dependencies = (data[offset] << 8) | data[offset + 1];
        offset += 2;
        for (int i = 0; i < dependencies; i++)
        {
            _ = Mutf8(data, offset, out int consumed);
            if (consumed <= 0)
            {
                break;
            }

            offset += consumed + 3;
        }

        int textLength = 0;
        string expression = offset < data.Length ? Mutf8(data, offset, out textLength) ?? "" : "";
        return new RptFormula
        {
            Name = name,
            Expression = expression,
            NullsAsDefault = expression.Length > 0 && NullTreatment(data, offset + textLength) == 1,
        };
    }

    /// <summary>
    /// A formula's null treatment, after its text: the formula's kind and the format property it
    /// conditions (narrowing values), seven 16-bit words, the syntax (narrowing), then the null
    /// treatment (narrowing: 0 exception for nulls, 1 default values for nulls). Null when the
    /// record ends before it.
    /// </summary>
    private static int? NullTreatment(byte[] data, int at)
    {
        int? Narrowing()
        {
            if (at >= data.Length)
            {
                return null;
            }

            bool wide = (data[at] & 0x80) != 0;
            if (wide && at + 1 >= data.Length)
            {
                return null;
            }

            int value = wide ? ((data[at] & 0x7F) << 8) | data[at + 1] : data[at];
            at += wide ? 2 : 1;
            return value;
        }

        if (Narrowing() is null || Narrowing() is null)
        {
            return null;
        }

        at += 14;
        return Narrowing() is null ? null : Narrowing();
    }

    /// <summary>
    /// A Crystal string: a 32-bit big-endian length that includes the null terminator, then
    /// the bytes. MUTF-8 differs from UTF-8 only for embedded nulls and 4-byte sequences,
    /// which names do not use, so plain UTF-8 decoding is enough here.
    /// </summary>
    private static string? Mutf8(byte[] data, int offset) => Mutf8(data, offset, out _);

    /// <summary>As above, also reporting how many bytes the string occupied.</summary>
    private static string? Mutf8(byte[] data, int offset, out int consumed)
    {
        consumed = 0;
        if (offset + 4 > data.Length)
        {
            return null;
        }

        int length = (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
        if (length <= 0)
        {
            return null;
        }

        consumed = 4 + length;
        if (length == 1)
        {
            return "";
        }

        if (offset + 4 + length > data.Length)
        {
            consumed = 0;
            return null;
        }

        return Encoding.UTF8.GetString(data, offset + 4, length - 1);
    }

    /// <summary>The aggregate code and N, as the Crystal runtime numbers them.</summary>
    private static RptAggregate AggregateOf(int code, int n) => code switch
    {
        1 => RptAggregate.Average,
        4 => RptAggregate.Maximum,
        5 => RptAggregate.Minimum,
        6 => RptAggregate.Count,
        9 => RptAggregate.DistinctCount,
        15 when n == 1 => RptAggregate.Maximum,
        16 when n == 1 => RptAggregate.Minimum,
        _ => RptAggregate.Sum,
    };

    /// <summary>The index of the latest section in the latest area, or null before any.</summary>
    private static int? CurrentSection(List<(string Name, List<RptSection> Sections, RptAreaKind Kind)> areas) =>
        areas.Count > 0 && areas[^1].Sections.Count > 0 ? areas[^1].Sections.Count - 1 : null;

    /// <summary>
    /// True when a section format record (0x00FF, its values in the obfuscated 0x00FE record
    /// it starts with) says Suppress: its fourth 16-bit value is 0 then, 1 otherwise. Matched
    /// against Crystal's SectionFormat.EnableSuppress on the corpus.
    /// </summary>
    private static bool SectionSuppressed(TslvNode format)
    {
        byte[]? data = FormatValues(format);
        return data is { Length: >= 8 } && data[6] == 0 && data[7] == 0;
    }

    /// <summary>
    /// True when an area's format record says Hide (drill-down OK): its fifth 16-bit value is
    /// 0 then, 1 otherwise. Matched against Crystal's AreaFormat.EnableHideForDrillDown on both
    /// corpora (1,124 areas, 15 hidden).
    /// </summary>
    private static bool AreaHidden(TslvNode format)
    {
        byte[]? data = FormatValues(format);
        return data is { Length: >= 10 } && data[8] == 0 && data[9] == 0;
    }

    /// <summary>
    /// An area's paging options, 16-bit little-endian values of its format record: New Page
    /// Before at offset 10, New Page After at 12, Keep Together at 14 (nonzero when set).
    /// Checked against Crystal's AreaFormat on all 1,829 areas of the test corpus.
    /// </summary>
    private static (bool Before, bool After, bool KeepTogether) AreaPaging(TslvNode format)
    {
        byte[]? data = FormatValues(format);
        bool Flag(int at) => data is not null && data.Length >= at + 2 && (data[at] | data[at + 1]) != 0;
        return (Flag(10), Flag(12), Flag(14));
    }

    /// <summary>
    /// The formula a format record binds to one of its conditional properties, as an index
    /// among the report's formula records (0x0076, in file order). The record lists one
    /// reference per property: a string with a 32-bit big-endian length that counts its NUL
    /// (the property's reserved formula name, "@Section_Visibility" for Suppress), a kind
    /// byte (1 for a formula) and a 16-bit big-endian index. An unbound property's reference
    /// is an empty name and the index 0xFFFF.
    /// </summary>
    internal static int? ConditionIndex(byte[] data, string name)
    {
        byte[] wanted = Encoding.ASCII.GetBytes("@" + name + "\0");
        int at = data.AsSpan().IndexOf(wanted);
        if (at < 4 || at + wanted.Length + 3 > data.Length)
        {
            return null;
        }

        int length = (data[at - 4] << 24) | (data[at - 3] << 16) | (data[at - 2] << 8) | data[at - 1];
        int end = at + wanted.Length;
        int index = (data[end + 1] << 8) | data[end + 2];
        return length == wanted.Length && data[end] == 1 && index != 0xFFFF ? index : null;
    }

    /// <summary>The values of a format record (0x00FF): its 0x00FE record, decoded.</summary>
    private static byte[]? FormatValues(TslvNode format)
    {
        return format.Children.FirstOrDefault(c => c.Record.Tag == Tags.FormatInner)?.Record.Data
            ?? Tslv.Read(format.Record.Data).FirstOrDefault(r => r.Tag == Tags.FormatInner).Data;
    }

    /// <summary>
    /// A section record: a 2-byte prefix, the section height as big-endian int16 (twips),
    /// then flags and the name.
    /// </summary>
    private static RptSection SectionOf(byte[] data)
    {
        int height = data.Length >= 4 ? (data[2] << 8) | data[3] : 0;
        return new RptSection { Name = NameOf(data), Height = height };
    }

    /// <summary>
    /// The reference an object prints: after the nested core, the payload carries it as
    /// length-prefixed ASCII. "Table.Field" is a database field; a leading '?' is a
    /// parameter, '@' a formula, '#' a summary.
    /// </summary>
    private static (RptReferenceKind Kind, string? Table, string? Field, string? Raw) ReferenceOf(byte[] data)
    {
        // Read the strings by their u32 length (which counts a closing NUL) where the payload
        // has them: scanning for printable text instead would take a length byte that happens
        // to be printable as part of the name, and 35 ('#'), 63 ('?') or 64 ('@') would then
        // turn a database field into a summary, parameter or formula.
        List<string> strings = LengthPrefixedStrings(data);
        string best = "";
        foreach (string run in strings.Count > 0 ? strings : AsciiRuns(data))
        {
            bool reference = run.Contains('.') || run.StartsWith('?') || run.StartsWith('@') || run.StartsWith('#');
            if (reference && run.Length > best.Length)
            {
                best = run;
            }
        }

        if (best.Length == 0)
        {
            // Older reports name the special field an object prints ("Page Number").
            string? special = AsciiRuns(data).FirstOrDefault(SpecialFields.Contains);
            return special is null
                ? (RptReferenceKind.None, null, null, null)
                : (RptReferenceKind.Special, null, special, special);
        }

        if (best[0] is '?' or '@' or '#')
        {
            RptReferenceKind kind = best[0] switch
            {
                '?' => RptReferenceKind.Parameter,
                '@' => RptReferenceKind.Formula,
                _ => RptReferenceKind.Summary,
            };
            return (kind, null, best[1..], best);
        }

        int split = best.LastIndexOf('.');
        return (RptReferenceKind.Database, best[..split], best[(split + 1)..], best);
    }

    /// <summary>Crystal's special fields, by the names reports store them under.</summary>
    private static readonly HashSet<string> SpecialFields = new(StringComparer.Ordinal)
    {
        "Page Number", "Total Page Count", "Page N of M", "Record Number", "Group Number",
        "Print Date", "Print Time", "Data Date", "Data Time", "Modification Date",
        "Modification Time", "Report Title", "Report Comments", "File Path and Name",
        "File Author", "File Creation Date", "Record Selection Formula", "Group Selection Formula",
    };

    /// <summary>
    /// The printable strings stored as a big-endian u32 length that counts a closing NUL, the
    /// text, then the NUL, that read as a reference (they hold '.', or start with '?', '@' or '#').
    /// </summary>
    private static List<string> LengthPrefixedStrings(byte[] data)
    {
        var strings = new List<string>();
        for (int i = 0; i + 6 <= data.Length; i++)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i));
            int end = i + 4 + length - 1; // where the NUL is
            if (length < 2 || end >= data.Length || data[end] != 0)
            {
                continue;
            }

            ReadOnlySpan<byte> text = data.AsSpan(i + 4, length - 1);
            if (text.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0)
            {
                continue;
            }

            string value = Encoding.ASCII.GetString(text);
            if (value.Contains('.') || value[0] is '?' or '@' or '#')
            {
                strings.Add(value);
                i = end;
            }
        }

        return strings;
    }

    private static IEnumerable<string> AsciiRuns(byte[] data)
    {
        var run = new StringBuilder();
        int start = -1;
        for (int i = 0; i <= data.Length; i++)
        {
            bool printable = i < data.Length && data[i] is >= 0x20 and <= 0x7E;
            if (printable)
            {
                if (run.Length == 0)
                {
                    start = i;
                }

                run.Append((char)data[i]);
            }
            else if (run.Length > 0)
            {
                _ = start;
                yield return run.ToString();
                run.Clear();
            }
        }
    }

    /// <summary>
    /// The object size: the first two 32-bit big-endian values of the object core
    /// (0x009E) payload, in twips.
    /// </summary>
    /// <summary>
    /// One value of a position record: 16 bits big-endian, or, when its top bit is set, 32 bits
    /// big-endian without that bit (a position past 32,767 twips, on a wide page).
    /// </summary>
    private static int PositionValue(byte[] data, ref int at)
    {
        if (at + 2 > data.Length)
        {
            return 0;
        }

        if ((data[at] & 0x80) != 0 && at + 4 <= data.Length)
        {
            int wide = ((data[at] & 0x7F) << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];
            at += 4;
            return wide;
        }

        int value = (data[at] << 8) | data[at + 1];
        at += 2;
        return value;
    }

    private static (int Width, int Height) SizeOf(byte[] data)
    {
        if (data.Length < 8)
        {
            return (0, 0);
        }

        int width = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
        int height = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
        return (width, height);
    }

    /// <summary>
    /// A font record: a 4-byte prefix, a NUL-terminated UTF-8 name, then (from the end of the
    /// name) charset flags (4 bytes), the size in points (1 byte), a byte, the italic flag
    /// (1 byte), four bytes, the weight (16-bit BE: 400 regular, 700 bold) and the size in
    /// twips (32-bit BE).
    /// </summary>
    private static (string? Name, double Size, bool Bold, bool Italic) FontOf(byte[] data)
    {
        int start = 4;
        int end = start;
        while (end < data.Length && data[end] != 0)
        {
            end++;
        }

        if (end == start)
        {
            return (null, 0, false, false);
        }

        string name = Encoding.UTF8.GetString(data, start, end - start);
        int consumed = end + 1; // name plus terminator, from the start of the record data
        double size = consumed + 4 < data.Length ? data[consumed + 4] : 0;
        if (consumed + 16 < data.Length)
        {
            int twips = (data[consumed + 13] << 24) | (data[consumed + 14] << 16) | (data[consumed + 15] << 8) | data[consumed + 16];
            double precise = twips / 20.0;
            if (precise > 0 && Math.Abs(precise - size) < 1)
            {
                size = precise;
            }
        }

        bool italic = consumed + 6 < data.Length && data[consumed + 6] != 0;
        int weight = consumed + 12 < data.Length ? (data[consumed + 11] << 8) | data[consumed + 12] : 400;
        return (name, size, weight >= 600, italic);
    }

    /// <summary>
    /// The alignment, Can Grow and Suppress settings in an object-properties record: its 0x00FC
    /// child.
    /// </summary>
    private static (RptAlignment Alignment, bool CanGrow, bool Suppressed) ObjectFormatOf(byte[] data)
    {
        // The 0x00FC object format: visible (16 bits, 0 when the Suppress box is ticked), the
        // horizontal and vertical alignments (narrowing 16-bit values), keep together, split
        // adornment, then can grow (16 bits each).
        byte[]? inner = Tslv.Read(data).FirstOrDefault(r => r.Tag == Tags.ObjectPropertiesInner).Data;
        if (inner is null || inner.Length < 3)
        {
            return (RptAlignment.Default, false, false);
        }

        bool suppressed = (inner[0] | inner[1]) == 0;

        RptAlignment alignment = inner[2] is >= 1 and <= 4 ? (RptAlignment)inner[2] : RptAlignment.Default;
        int at = 2;
        for (int i = 0; i < 2 && at < inner.Length; i++)
        {
            at += (inner[at] & 0x80) != 0 ? 2 : 1;
        }

        at += 4;
        bool canGrow = at + 2 <= inner.Length && (inner[at] | inner[at + 1]) != 0;
        return (alignment, canGrow, suppressed);
    }

    /// <summary>The border shape in an adornment record: its 0x00EC child, data[25] (1 box, 2 line).</summary>
    private static (RptBorderShape Shape, RptLineStyle Style, int Width) BorderOf(byte[] data)
    {
        // The 0x00EC border: the left, right, top and bottom line styles (narrowing 16-bit
        // values), the tight-fit flags and drop shadow (16 bits each), the border and
        // background colours, the line width in twips (32 bits each), the fill style
        // (narrowing), a 16-bit word, then the shape (narrowing: 1 box, 2 line).
        byte[]? border = Tslv.Read(data).FirstOrDefault(r => r.Tag == Tags.ObjectBorder).Data;
        if (border is null)
        {
            return (RptBorderShape.None, RptLineStyle.None, 0);
        }

        int at = 0;
        int Narrowing()
        {
            if (at >= border.Length)
            {
                return 0;
            }

            int value = (border[at] & 0x80) != 0 && at + 1 < border.Length ? ((border[at] & 0x7F) << 8) | border[at + 1] : border[at];
            at += (border[at] & 0x80) != 0 ? 2 : 1;
            return value;
        }

        int[] styles = [Narrowing(), Narrowing(), Narrowing(), Narrowing()];
        at += 6 + 8;
        int width = at + 4 <= border.Length ? Math.Max(0, BinaryPrimitives.ReadInt32BigEndian(border.AsSpan(at))) : 0;
        at += 4;
        Narrowing();
        at += 2;
        RptBorderShape shape = Narrowing() switch
        {
            1 => RptBorderShape.Box,
            2 => RptBorderShape.Line,
            _ => RptBorderShape.None,
        };

        // A line draws with its one visible edge; a box or border with the first it has.
        int style = styles[2] != 0 ? styles[2] : styles.FirstOrDefault(s => s != 0);
        return (shape, style is >= 1 and <= 4 ? (RptLineStyle)style : RptLineStyle.None, width);
    }

    private sealed class ObjectBuilder(string name, int offset)
    {
        public string Name { get; set; } = name;

        public string Kind { get; set; } = "field";

        public string? Text { get; set; }

        public List<RptTextPart> Parts { get; } = [];

        public int Offset { get; } = offset;

        public string? Area { get; set; }

        public int? Section { get; set; }

        public int Left { get; set; }

        public int Top { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public string? Table { get; set; }

        public string? Field { get; set; }

        public RptReferenceKind Kind2 { get; set; }

        public string? Reference { get; set; }

        public string? FontName { get; set; }

        public double FontSize { get; set; }
        public bool FontBold { get; set; }

        public bool FontItalic { get; set; }

        public RptAlignment Alignment { get; set; }

        public bool CanGrow { get; set; }

        /// <summary>Whether the object's Suppress box is ticked.</summary>
        public bool Suppressed { get; set; }

        /// <summary>The index of the object's conditional Suppress formula among the formula records.</summary>
        public int? SuppressCondition { get; set; }

        public int? EmbeddingIndex { get; set; }

        public RptBorderShape Border { get; set; }

        public RptLineStyle LineStyle { get; set; }

        public int LineWidth { get; set; }

        public RptDateFormat? DateFormat { get; set; }

        public RptTimeFormat? TimeFormat { get; set; }

        public RptDateTimeFormat? DateTimeFormat { get; set; }

        public List<RptNumberFormat?> NumberFormats { get; } = [];

        /// <summary>The kind code after the object's reference name (0 database, 1 formula, 2 summary, 9 running total), or -1.</summary>
        public int ReferenceCode { get; set; } = -1;

        public int ReferenceIndex { get; set; }

        public string? ReferenceName { get; set; }

        public RptValueType? ValueType { get; set; }

        public bool HasPosition { get; set; }
    }

    /// <summary>
    /// Attributes of a text object that are stored before its text record: the core (name and
    /// size), the position and the alignment.
    /// </summary>
    private struct PendingText
    {
        public string? Name;
        public int Left;
        public int Top;
        public int Width;
        public int Height;
        public RptAlignment Alignment;
        public bool CanGrow;
        public bool Suppressed;
        public int? SuppressCondition;
        public RptBorderShape Border;
        public RptLineStyle LineStyle;
        public int LineWidth;
        public bool HasPosition;
    }

    private static IEnumerable<TslvNode> SelfAndDescendants(TslvNode node, int tag)
    {
        if (node.Record.Tag == tag)
        {
            yield return node;
        }

        foreach (TslvNode descendant in Descendants(node, tag))
        {
            yield return descendant;
        }
    }

    private static IEnumerable<TslvNode> Descendants(TslvNode node, int tag)
    {
        foreach (TslvNode child in node.Children)
        {
            if (child.Record.Tag == tag)
            {
                yield return child;
            }

            foreach (TslvNode deeper in Descendants(child, tag))
            {
                yield return deeper;
            }
        }
    }

    /// <summary>
    /// A text object's literal text: a MUTF-8 string with its length (including the
    /// terminator) as a 32-bit big-endian prefix, or the longest ASCII run when the payload is
    /// not one. Decoding the prefix matters: a printable length byte would otherwise be read
    /// as part of the text, and non-ASCII text has no ASCII run at all.
    /// </summary>
    private static string TextOf(byte[] data) => Mutf8(data, 0) ?? NameOf(data);

    private static RptAreaKind BandKind(int tag) => tag switch
    {
        Tags.ReportHeaderBand => RptAreaKind.ReportHeader,
        Tags.PageHeaderBand => RptAreaKind.PageHeader,
        Tags.GroupHeaderBand => RptAreaKind.GroupHeader,
        Tags.DetailBand => RptAreaKind.Detail,
        Tags.GroupFooterBand => RptAreaKind.GroupFooter,
        Tags.ReportFooterBand => RptAreaKind.ReportFooter,
        Tags.PageFooterBand => RptAreaKind.PageFooter,
        _ => RptAreaKind.Unknown,
    };

    /// <summary>
    /// The name stored in a record. Names are length-prefixed strings (a big-endian length
    /// that counts the terminating NUL) between binary fields, so the first such string is
    /// the name; a record without one falls back to its longest printable ASCII run.
    /// </summary>
    internal static string NameOf(byte[] data)
    {
        bool emptyName = false;
        for (int i = 0; i + 5 <= data.Length; i++)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(i));
            if (length is < 1 or > 1024 || i + 4 + length > data.Length || data[i + 4 + length - 1] != 0)
            {
                continue;
            }

            if (length == 1)
            {
                emptyName = true;
                continue;
            }

            ReadOnlySpan<byte> text = data.AsSpan(i + 4, length - 1);
            if (!text.ContainsAnyExceptInRange((byte)0x20, (byte)0x7E))
            {
                return Encoding.ASCII.GetString(text);
            }
        }

        if (emptyName)
        {
            return "";
        }

        int bestStart = 0, bestLength = 0;
        int start = -1;
        for (int i = 0; i <= data.Length; i++)
        {
            bool printable = i < data.Length && data[i] is >= 0x20 and <= 0x7E;
            if (printable)
            {
                if (start < 0)
                {
                    start = i;
                }
            }
            else if (start >= 0)
            {
                if (i - start > bestLength)
                {
                    bestStart = start;
                    bestLength = i - start;
                }

                start = -1;
            }
        }

        return Encoding.ASCII.GetString(data, bestStart, bestLength);
    }

    /// <summary>Tags identified so far.</summary>
    public static class Tags
    {
        /// <summary>Area record; data holds the area name (e.g. "DetailArea1").</summary>
        public const int Area = 0x008A;

        /// <summary>Section record; data holds the section name (e.g. "DetailSection1").</summary>
        public const int Section = 0x008C;

        /// <summary>Precedes a section's format record.</summary>
        public const int SectionFormatHeader = 0x009D;

        /// <summary>An area or section format record; its values are in a 0x00FE child.</summary>
        public const int Format = 0x00FF;

        /// <summary>The values of a format record.</summary>
        public const int FormatInner = 0x00FE;

        /// <summary>Wraps a field's date format (0x00F2).</summary>
        public const int DateFormatWrapper = 0x00F3;

        /// <summary>Wraps a field's date-time format (0x00F4).</summary>
        public const int DateTimeFormatWrapper = 0x00F5;

        /// <summary>Wraps a field's time format (0x00F6).</summary>
        public const int TimeFormatWrapper = 0x00F7;

        /// <summary>Wraps a field's number format (0x00F8); each field has a currency and a number one.</summary>
        public const int NumberFormatWrapper = 0x00F9;

        /// <summary>A plain summary's definition; nests 0x007E → 0x0071 (running totals are 0x0080).</summary>
        public const int PlainSummaryDefinition = 0x007F;

        /// <summary>Band records, each wrapping a section and naming the kind of its area.</summary>
        public const int ReportHeaderBand = 0x008D;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int ReportFooterBand = 0x008F;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int PageHeaderBand = 0x0091;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int PageFooterBand = 0x0093;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int DetailBand = 0x0095;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int GroupHeaderBand = 0x0097;

        /// <inheritdoc cref="ReportHeaderBand"/>
        public const int GroupFooterBand = 0x0099;

        /// <summary>Field entry, wrapping field metadata.</summary>
        public const int Field = 0x0073;

        /// <summary>Field name record; data holds the field name.</summary>
        public const int FieldName = 0x0071;

        /// <summary>Report object, wrapping the object core.</summary>
        public const int Object = 0x009F;

        /// <summary>Object core; data holds the object name (e.g. "POSTINGDATE1").</summary>
        public const int ObjectCore = 0x009E;

        /// <summary>Object position: two big-endian 16-bit values, read as (left, top) twips.</summary>
        public const int ObjectPosition = 0x00BE;

        /// <summary>Text object; data holds the literal text.</summary>
        public const int TextObject = 0x00C2;

        /// <summary>A field embedded in a text object, after the text before it.</summary>
        public const int EmbeddedField = 0x00C4;

        /// <summary>
        /// Text format, just before a text record: data[12] is the text's horizontal alignment
        /// (1 left, 2 center, 3 right, 4 justified). Fields keep theirs in 0x00FC instead.
        /// </summary>
        public const int TextFormat = 0x00C0;

        /// <summary>Text object core wrapper; holds the named 0x009E record.</summary>
        public const int TextObjectCore = 0x00A5;

        /// <summary>Page setup: the report kind and style, then the four margins.</summary>
        public const int PageSetup = 0x0066;

        /// <summary>Printer settings (a DEVMODE): orientation and paper size.</summary>
        public const int PageDevmode = 0x0007;

        /// <summary>Report options: the null conversions and other report-wide settings.</summary>
        public const int ReportOptions = 0x0160;

        /// <summary>Paper rectangle: the page width and height in twips.</summary>
        public const int PaperRect = 0x018E;

        /// <summary>Font record: name, size in points and twips, weight and style flags.</summary>
        public const int Font = 0x0008;

        /// <summary>Object properties wrapper; its 0x00FC child holds alignment.</summary>
        public const int ObjectProperties = 0x00FD;

        /// <summary>The child of <see cref="ObjectProperties"/>; data[2] is the alignment code.</summary>
        public const int ObjectPropertiesInner = 0x00FC;

        /// <summary>Group condition record; shared with cross-tab and chart axes.</summary>
        public const int GroupCondition = 0x00E5;

        /// <summary>An explicit sort: a record sort, or a group sort on a summary (Top N).</summary>
        public const int SortField = 0x0029;

        /// <summary>Summary or running-total definition; nests 0x007E → 0x0071.</summary>
        public const int SummaryDefinition = 0x0080;

        /// <summary>Summary definition base: the name record and the aggregate info.</summary>
        public const int SummaryBase = 0x007E;

        /// <summary>Formula field definition; nests 0x0076 → 0x0071.</summary>
        public const int FormulaDefinition = 0x0077;

        /// <summary>Formula base: the name record, dependencies and the formula text.</summary>
        public const int FormulaBase = 0x0076;

        /// <summary>DataSourceManager record with the saved-row directory.</summary>
        public const int SavedRecordsInfo = 0x002D;

        /// <summary>Batch header nested in <see cref="SavedRecordsInfo"/>.</summary>
        public const int SavedBatch = 0x006D;

        /// <summary>Picture object wrapper; its core is nested one level deeper.</summary>
        public const int PictureObject = 0x00AF;

        /// <summary>Line or box object: a nested core with width and height, then position and adornment.</summary>
        public const int LineObject = 0x00AA;

        /// <summary>OLE reference after a picture: 32-bit BE index of its "Embedding N" storage.</summary>
        public const int OleReference = 0x00BD;

        /// <summary>Parameter record: a named parameter, its global index and value list.</summary>
        public const int ParameterRecord = 0x007A;

        /// <summary>Object adornment wrapper; its 0x00EC child holds the border.</summary>
        public const int ObjectAdornment = 0x00ED;

        /// <summary>Object border: styles and colors, with the shape type in byte 25.</summary>
        public const int ObjectBorder = 0x00EC;
    }
}

/// <summary>A report area (page header, detail, group footer, ...).</summary>
public sealed record RptArea
{
    /// <summary>The area name, e.g. "DetailArea1".</summary>
    public required string Name { get; init; }

    private readonly RptAreaKind? _kind;

    /// <summary>
    /// What the area prints as: page header, details, group footer and so on. Unless set, the
    /// kind its name gives it (see <see cref="KindOf"/>).
    /// </summary>
    public RptAreaKind Kind { get => _kind ?? KindOf(Name); init => _kind = value; }

    /// <summary>
    /// Whether the area is hidden (Crystal's "Hide (Drill-Down OK)"): it does not print, though
    /// its rows still count in totals.
    /// </summary>
    public bool Hidden { get; init; }

    /// <summary>Whether each instance of the area starts a new page (unless at the top of one).</summary>
    public bool NewPageBefore { get; init; }

    /// <summary>Whether a new page starts after each instance of the area.</summary>
    public bool NewPageAfter { get; init; }

    /// <summary>Whether the area's sections are kept on one page.</summary>
    public bool KeepTogether { get; init; }

    /// <summary>
    /// The kind an area's name gives it, for an area no band record types: the standard
    /// names (e.g. "PageHeaderArea1"), or the generic "Area1" to "Area5", which number the
    /// fixed bands in print order.
    /// </summary>
    public static RptAreaKind KindOf(string name)
    {
        foreach ((string prefix, RptAreaKind kind) in new[]
        {
            ("ReportHeader", RptAreaKind.ReportHeader), ("ReportFooter", RptAreaKind.ReportFooter),
            ("PageHeader", RptAreaKind.PageHeader), ("PageFooter", RptAreaKind.PageFooter),
            ("GroupHeader", RptAreaKind.GroupHeader), ("GroupFooter", RptAreaKind.GroupFooter),
            ("Detail", RptAreaKind.Detail),
        })
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return kind;
            }
        }

        return name switch
        {
            "Area1" => RptAreaKind.ReportHeader,
            "Area2" => RptAreaKind.PageHeader,
            "Area3" => RptAreaKind.Detail,
            "Area4" => RptAreaKind.ReportFooter,
            "Area5" => RptAreaKind.PageFooter,
            _ => RptAreaKind.Unknown,
        };
    }

    /// <summary>The sections in this area.</summary>
    public IReadOnlyList<RptSection> Sections { get; init; } = [];
}

/// <summary>A section of an area.</summary>
public sealed record RptSection
{
    /// <summary>The section name, e.g. "DetailSection1".</summary>
    public required string Name { get; init; }

    /// <summary>The section height in twips.</summary>
    public int Height { get; init; }

    /// <summary>True when the section is suppressed: it prints nothing and takes no space.</summary>
    public bool Suppressed { get; init; }

    /// <summary>
    /// The section's conditional Suppress formula ("x+2" next to Suppress), or null: where it
    /// gives true for a record or group, the section prints nothing and takes no space there.
    /// </summary>
    public string? SuppressFormula { get; init; }
}

/// <summary>An object placed on the report.</summary>
public sealed record RptObject
{
    /// <summary>The object name (e.g. "POSTINGDATE1", "Text20"), or the text for unnamed text objects.</summary>
    public required string Name { get; init; }

    /// <summary>"field" for field objects, "text" for static text.</summary>
    public string Kind { get; init; } = "field";

    /// <summary>The literal text of a text object.</summary>
    public string? Text { get; init; }

    /// <summary>
    /// A text object's text and the fields embedded in it, in order ("Date: " then
    /// {Print Date}); null when it holds text only.
    /// </summary>
    public IReadOnlyList<RptTextPart>? TextParts { get; init; }

    /// <summary>Where the object's records start in the decoded payload.</summary>
    public int Offset { get; init; }

    /// <summary>Horizontal position in twips (1/1440 inch), from the 0x00BE record.</summary>
    public int Left { get; init; }

    /// <summary>Vertical position in twips, from the 0x00BE record.</summary>
    public int Top { get; init; }

    /// <summary>Width in twips, from the object core.</summary>
    public int Width { get; init; }

    /// <summary>Height in twips, from the object core.</summary>
    public int Height { get; init; }

    /// <summary>The area the object was defined in, e.g. "DetailArea1".</summary>
    public string? Area { get; init; }

    /// <summary>The index of the object's section within its area, or null when not known.</summary>
    public int? Section { get; init; }

    /// <summary>The database table the object reads, e.g. "Command".</summary>
    public string? TableName { get; init; }

    /// <summary>The field, parameter, formula or summary the object prints, without its prefix.</summary>
    public string? FieldName { get; init; }

    /// <summary>What kind of thing <see cref="FieldName"/> names.</summary>
    public RptReferenceKind ReferenceKind { get; init; }

    /// <summary>
    /// For a plain summary, its index in <see cref="RptDefinition.PlainSummaries"/>; for a
    /// group name, its group's level (0 for the outermost); otherwise null.
    /// </summary>
    public int? ReferenceIndex { get; init; }

    /// <summary>Whether the object prints the name of a group (see <see cref="ReferenceIndex"/>).</summary>
    public bool IsGroupName { get; init; }

    /// <summary>The reference as stored, e.g. "Command.POSTINGDATE", "?accountNumber", "@bAmount".</summary>
    public string? Reference { get; init; }

    /// <summary>The font name, e.g. "Cambria".</summary>
    public string? FontName { get; init; }

    /// <summary>The font size in points, or 0 when the object does not set one.</summary>
    public double FontSize { get; init; }

    /// <summary>True when the object's text is bold.</summary>
    public bool FontBold { get; init; }

    /// <summary>True when the object's text is italic.</summary>
    public bool FontItalic { get; init; }

    /// <summary>The horizontal alignment, or <see cref="RptAlignment.Default"/> when unset.</summary>
    public RptAlignment Alignment { get; init; }

    /// <summary>
    /// Whether the object grows to fit its content ("Can Grow"): its text wraps at the box
    /// width and the section stretches to hold every line.
    /// </summary>
    public bool CanGrow { get; init; }

    /// <summary>
    /// Whether the object's Suppress box is ticked: it does not print, unless it has a
    /// <see cref="SuppressFormula"/>, which decides instead.
    /// </summary>
    public bool Suppressed { get; init; }

    /// <summary>
    /// The object's conditional Suppress formula, or null: where it gives true for a record or
    /// group, the object does not print (its section keeps its height).
    /// </summary>
    public string? SuppressFormula { get; init; }

    /// <summary>For a picture, index N of the "Embedding N" OLE storage holding its bytes.</summary>
    public int? EmbeddingIndex { get; init; }

    /// <summary>For a picture, its bytes (BMP, JPEG, ...) when they could be resolved.</summary>
    public byte[]? ImageData { get; init; }

    /// <summary>The border the object draws around its box, when it has one.</summary>
    public RptBorderShape Border { get; init; }

    /// <summary>How a line, box or border is drawn: solid, dashed, dotted, double.</summary>
    public RptLineStyle LineStyle { get; init; }

    /// <summary>The pen width of a line, box or border in twips; 0 is a hairline.</summary>
    public int LineWidth { get; init; }

    /// <summary>A field's date format (record 0x00F2), or null when it stores none.</summary>
    public RptDateFormat? DateFormat { get; init; }

    /// <summary>A field's time format (record 0x00F6), or null when it stores none.</summary>
    public RptTimeFormat? TimeFormat { get; init; }

    /// <summary>A field's date-time format (record 0x00F4), or null when it stores none.</summary>
    public RptDateTimeFormat? DateTimeFormat { get; init; }

    /// <summary>The type of value the field prints, or null when it is not known.</summary>
    public RptValueType? ValueType { get; init; }

    /// <summary>A field's format for numbers other than currency, or null when it stores none.</summary>
    public RptNumberFormat? NumberFormat { get; init; }

    /// <summary>A field's format for currency values, or null when it stores none.</summary>
    public RptNumberFormat? CurrencyFormat { get; init; }
}

/// <summary>How a line is drawn, with Crystal's codes.</summary>
public enum RptLineStyle
{
    /// <summary>Not drawn.</summary>
    None = 0,

    /// <summary>A solid line.</summary>
    Single = 1,

    /// <summary>Two solid lines.</summary>
    Double = 2,

    /// <summary>A dashed line.</summary>
    Dash = 3,

    /// <summary>A dotted line.</summary>
    Dot = 4,
}

/// <summary>The shape of an object's border.</summary>
public enum RptBorderShape
{
    /// <summary>No border.</summary>
    None,

    /// <summary>A box around the object.</summary>
    Box,

    /// <summary>A line along the object's box.</summary>
    Line,
}

/// <summary>Horizontal alignment of an object's text within its box.</summary>
public enum RptAlignment
{
    /// <summary>Unset: the engine's default (numbers right, text left).</summary>
    Default = 0,

    /// <summary>Left aligned.</summary>
    Left = 1,

    /// <summary>Centered.</summary>
    Center = 2,

    /// <summary>Right aligned.</summary>
    Right = 3,

    /// <summary>Justified.</summary>
    Justify = 4,
}

/// <summary>A report group: the field records are grouped on and their order within it.</summary>
public sealed record RptGroup
{
    /// <summary>0 for the outermost group.</summary>
    public int Level { get; init; }

    /// <summary>The table alias, e.g. "Command"; empty when the group is on a formula.</summary>
    public string TableName { get; init; } = "";

    /// <summary>The field the group breaks on, e.g. "ACCOUNTPRODUCT_ACCPRODID".</summary>
    public required string FieldName { get; init; }

    /// <summary>How records are ordered to form the groups.</summary>
    public RptGroupSortOrder SortOrder { get; init; }

    /// <summary>
    /// For a Top or Bottom N group, how many groups print, ordered by the total its summary
    /// sort names (see <see cref="RptDefinition.SortFields"/>); 0 prints every group.
    /// </summary>
    public int TopN { get; init; }
}

/// <summary>What a sort orders by.</summary>
public enum RptSortKind
{
    /// <summary>A database field.</summary>
    Field,

    /// <summary>A formula.</summary>
    Formula,

    /// <summary>A plain summary: groups are ordered by their totals.</summary>
    Summary,

    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>One of a report's explicit sorts.</summary>
public sealed record RptSortField
{
    /// <summary>The sorted field as Crystal names it, e.g. "Sum of Orders.Order Amount".</summary>
    public required string Name { get; init; }

    /// <summary>What the sort orders by.</summary>
    public RptSortKind Kind { get; init; }

    /// <summary>The field's index among its kind: for a summary, in <see cref="RptDefinition.PlainSummaries"/>.</summary>
    public int Index { get; init; }

    /// <summary>Largest first (a Top N); otherwise smallest first (a Bottom N).</summary>
    public bool Descending { get; init; }
}

/// <summary>A formula field: its name and Crystal expression text.</summary>
public sealed record RptFormula
{
    /// <summary>The formula's name, as objects reference it after '@' (e.g. "bAmount").</summary>
    public required string Name { get; init; }

    /// <summary>The Crystal formula text (e.g. "if({Command.AMOUNTCREDIT}&lt;&gt;0) ...").</summary>
    public string Expression { get; init; } = "";

    /// <summary>The type the formula's value has, as the report declares it; null when not read.</summary>
    public RptValueType? ValueType { get; init; }

    /// <summary>
    /// True when the formula uses "Default Values for Nulls": a null field reads as its type's
    /// default (0, "", false) instead of making the formula's value null.
    /// </summary>
    public bool NullsAsDefault { get; init; }
}

/// <summary>A parameter the report prompts for, with its last saved value.</summary>
public sealed record RptParameter
{
    /// <summary>The parameter's name, as objects reference it after '?' (e.g. "dateFrom").</summary>
    public required string Name { get; init; }

    /// <summary>The global index that joins the parameter to its saved value.</summary>
    public int Index { get; init; }

    /// <summary>The prompt text the designer shows, when the file stores one.</summary>
    public string? Prompt { get; init; }

    /// <summary>The saved value (a string, a date, ...), or null when none was stored.</summary>
    public object? Value { get; init; }
}

/// <summary>An aggregate the report defines, e.g. the sum behind "#totalDebit".</summary>
public sealed record RptSummary
{
    /// <summary>The summary's name, without the '#' (e.g. "totalDebit").</summary>
    public required string Name { get; init; }

    /// <summary>The aggregate function.</summary>
    public RptAggregate Function { get; init; }

    /// <summary>The table alias of the summarized field, e.g. "Command".</summary>
    public string TableName { get; init; } = "";

    /// <summary>The summarized field, e.g. "AMOUNTDEBIT".</summary>
    public string FieldName { get; init; } = "";

    /// <summary>
    /// True for a running total: it aggregates over the rows printed so far (from the start,
    /// or from the start of the group) instead of all rows of its scope.
    /// </summary>
    public bool IsRunning { get; init; }

    /// <summary>
    /// A running total's reset condition: when it starts again from nothing. Null when it was
    /// not read; then the total covers the group it is placed in.
    /// </summary>
    public RptTotalCondition? Reset { get; init; }

    /// <summary>A running total's evaluate condition: which rows it takes. Null when not read.</summary>
    public RptTotalCondition? Evaluate { get; init; }
}

/// <summary>A running total's reset or evaluate condition (Running Total Expert).</summary>
/// <param name="Kind">What the condition watches.</param>
public sealed record RptTotalCondition(RptTotalConditionKind Kind)
{
    /// <summary>No condition: never reset, or take every row.</summary>
    public static RptTotalCondition None { get; } = new(RptTotalConditionKind.None);

    /// <summary>The field whose change it watches ("Table.Field"), or the formula ("@name").</summary>
    public string? Field { get; init; }

    /// <summary>The group whose change it watches, as a level (0 the outermost).</summary>
    public int? Group { get; init; }
}

/// <summary>What a running total's condition watches.</summary>
public enum RptTotalConditionKind
{
    /// <summary>Nothing: never reset; take every row.</summary>
    None,

    /// <summary>A change in a field's value.</summary>
    OnChangeOfField,

    /// <summary>A change of group.</summary>
    OnChangeOfGroup,

    /// <summary>A formula that gives true.</summary>
    OnFormula,
}

/// <summary>The aggregate functions a summary can use.</summary>
public enum RptAggregate{
    /// <summary>The total of the values.</summary>
    Sum,

    /// <summary>The arithmetic mean.</summary>
    Average,

    /// <summary>How many values there are.</summary>
    Count,

    /// <summary>How many distinct values there are.</summary>
    DistinctCount,

    /// <summary>The smallest value.</summary>
    Minimum,

    /// <summary>The largest value.</summary>
    Maximum,
}

/// <summary>The order of records within a group.</summary>
public enum RptGroupSortOrder
{
    /// <summary>Ascending by the group field.</summary>
    Ascending,

    /// <summary>Descending by the group field.</summary>
    Descending,

    /// <summary>The order the data source returns them in.</summary>
    OriginalOrder,

    /// <summary>The direction is given by a formula.</summary>
    Specified,
}

/// <summary>A piece of a text object: literal text, or a field embedded in it.</summary>
public sealed record RptTextPart
{
    /// <summary>The literal text; empty for a field.</summary>
    public string Text { get; init; } = "";

    /// <summary>What the embedded field refers to; <see cref="RptReferenceKind.None"/> for text.</summary>
    public RptReferenceKind ReferenceKind { get; init; }

    /// <summary>The table of an embedded database field.</summary>
    public string? TableName { get; init; }

    /// <summary>The embedded field's name, without its ?, @ or # prefix.</summary>
    public string? FieldName { get; init; }
}

/// <summary>What a report object reads.</summary>
public enum RptReferenceKind{
    /// <summary>No reference was found.</summary>
    None,

    /// <summary>A database field ("Table.Field").</summary>
    Database,

    /// <summary>A parameter ("?name").</summary>
    Parameter,

    /// <summary>A formula ("@name").</summary>
    Formula,

    /// <summary>A summary or running total ("#name").</summary>
    Summary,

    /// <summary>A special field such as "Page Number", named in <see cref="RptObject.FieldName"/>.</summary>
    Special,
}

/// <summary>The paper size and margins of a report, in twips.</summary>
/// <param name="Width">Page width, as printed (landscape pages are wider than tall).</param>
/// <param name="Height">Page height.</param>
/// <param name="MarginLeft">Left margin.</param>
/// <param name="MarginRight">Right margin.</param>
/// <param name="MarginTop">Top margin.</param>
/// <param name="MarginBottom">Bottom margin.</param>
public sealed record RptPageSetup(int Width, int Height, int MarginLeft, int MarginRight, int MarginTop, int MarginBottom)
{
    /// <summary>Crystal's margin when the report keeps the default: a quarter inch.</summary>
    public const int DefaultMargin = 360;

    /// <summary>Letter with quarter-inch margins, for a report that stores no page setup.</summary>
    public static RptPageSetup Default { get; } = new(12240, 15840, DefaultMargin, DefaultMargin, DefaultMargin, DefaultMargin);
}

/// <summary>What an area prints as.</summary>
public enum RptAreaKind
{
    /// <summary>Not known: the area prints nowhere.</summary>
    Unknown,

    /// <summary>Once, at the start of the report.</summary>
    ReportHeader,

    /// <summary>At the top of every page.</summary>
    PageHeader,

    /// <summary>Before each group.</summary>
    GroupHeader,

    /// <summary>Once per record.</summary>
    Detail,

    /// <summary>After each group.</summary>
    GroupFooter,

    /// <summary>Once, at the end of the report.</summary>
    ReportFooter,

    /// <summary>At the bottom of every page.</summary>
    PageFooter,
}
