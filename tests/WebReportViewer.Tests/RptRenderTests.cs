using System.Data;
using System.Text;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptRenderTests
{
    private static RptDefinition Definition() => new()
    {
        Areas =
        [
            new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] },
        ],
        Objects =
        [
            new RptObject
            {
                Name = "POSTINGDATE1", Kind = "field", FieldName = "POSTINGDATE",
                ReferenceKind = RptReferenceKind.Database, Area = "DetailArea1",
                Left = 240, Top = 120, Width = 1200, Height = 211,
            },
        ],
    };

    [Fact]
    public void PlacePages_GrowsAnAreaForCanGrowContentAndPushesObjectsBelowIt()
    {
        RptObject memo = new() { Name = "Memo", Kind = "field", Area = "DetailArea1", Top = 0, Height = 200, Width = 1000, CanGrow = true };
        RptObject below = new() { Name = "Below", Kind = "field", Area = "DetailArea1", Top = 250, Height = 100, Width = 1000 };
        RptObject header = new() { Name = "Title", Kind = "text", Area = "PageHeaderArea1", Top = 0, Height = 200, Width = 1000, CanGrow = true };
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "PageHeaderArea1", Sections = [new RptSection { Name = "PageHeaderSection1", Height = 300 }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] },
            ],
            Objects = [header, memo, below],
        };

        PlacedPage page = RptPageLayout.PlacePages(definition, detailRows: 2, measure: _ => 600)[0];

        // The page header keeps its height; each detail row grows by 400 twips.
        int top = RptPageSetup.DefaultMargin;
        PlacedObject title = Assert.Single(page.Objects, o => o.Object == header);
        Assert.Null(title.GrownHeight);
        PlacedObject[] memos = page.Objects.Where(o => o.Object == memo).ToArray();
        PlacedObject[] belows = page.Objects.Where(o => o.Object == below).ToArray();
        Assert.Equal([top + 300, top + 300 + 750], memos.Select(o => o.Y));
        Assert.All(memos, o => Assert.Equal(600, o.Height));
        Assert.Equal([top + 300 + 650, top + 300 + 750 + 650], belows.Select(o => o.Y));
    }

    [Fact]
    public void PlacePages_StacksSectionsAndLeavesOutSuppressedOnes()
    {
        // An object's Top is relative to its own section; a suppressed section prints nothing
        // and takes no space, so the section after it moves up.
        RptObject first = new() { Name = "First", Kind = "text", Area = "PageHeaderArea1", Section = 0, Top = 10, Height = 100, Width = 500 };
        RptObject hidden = new() { Name = "Hidden", Kind = "text", Area = "PageHeaderArea1", Section = 1, Top = 0, Height = 100, Width = 500 };
        RptObject last = new() { Name = "Last", Kind = "text", Area = "PageHeaderArea1", Section = 2, Top = 20, Height = 100, Width = 500 };
        RptObject detail = new() { Name = "Detail", Kind = "text", Area = "DetailArea1", Top = 0, Height = 100, Width = 500 };
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea
                {
                    Name = "PageHeaderArea1",
                    Sections =
                    [
                        new RptSection { Name = "PageHeaderSection1", Height = 300 },
                        new RptSection { Name = "PageHeaderSection2", Height = 200, Suppressed = true },
                        new RptSection { Name = "PageHeaderSection3", Height = 400 },
                    ],
                },
                new RptArea { Name = "ReportHeaderArea1", Sections = [new RptSection { Name = "ReportHeaderSection1", Height = 220, Suppressed = true }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 250 }] },
            ],
            Objects = [first, hidden, last, detail],
        };

        PlacedPage page = RptPageLayout.PlacePages(definition)[0];

        int top = RptPageSetup.DefaultMargin;
        Assert.DoesNotContain(page.Objects, o => o.Object == hidden);
        Assert.Equal(top + 10, Assert.Single(page.Objects, o => o.Object == first).Y);
        Assert.Equal(top + 300 + 20, Assert.Single(page.Objects, o => o.Object == last).Y);
        // The suppressed report header takes no space: the detail follows the page header.
        Assert.Equal(top + 700, Assert.Single(page.Objects, o => o.Object == detail).Y);
    }

    [Fact]
    public void PlacePages_LeavesOutHiddenAreas()
    {
        RptObject title = new() { Name = "Title", Kind = "text", Area = "ReportHeaderArea1", Height = 100, Width = 500 };
        RptObject detail = new() { Name = "Detail", Kind = "text", Area = "DetailArea1", Height = 100, Width = 500 };
        RptObject total = new() { Name = "Total", Kind = "text", Area = "ReportFooterArea1", Height = 100, Width = 500 };
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "ReportHeaderArea1", Sections = [new RptSection { Name = "ReportHeaderSection1", Height = 300 }] },
                new RptArea { Name = "DetailArea1", Hidden = true, Sections = [new RptSection { Name = "DetailSection1", Height = 250 }] },
                new RptArea { Name = "ReportFooterArea1", Sections = [new RptSection { Name = "ReportFooterSection1", Height = 200 }] },
            ],
            Objects = [title, detail, total],
        };

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, detailRows: 500);

        // Five hundred hidden detail rows take no room: the footer follows the header.
        PlacedPage page = Assert.Single(pages);
        Assert.DoesNotContain(page.Objects, o => o.Object == detail);
        Assert.Equal(RptPageSetup.DefaultMargin + 300, Assert.Single(page.Objects, o => o.Object == total).Y);
    }

    [Fact]
    public void RenderPages_WrapsCanGrowTextWithCrystalsLinePitch()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "ReportHeaderArea1", Sections = [new RptSection { Name = "ReportHeaderSection1", Height = 300 }] }],
            Objects =
            [
                new RptObject
                {
                    Name = "Text1", Kind = "text", Text = "one two three four five six", Area = "ReportHeaderArea1",
                    Left = 0, Top = 0, Width = 1000, Height = 230, FontName = "Arial", FontSize = 10, CanGrow = true,
                },
            ],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        double[] baselines = System.Text.RegularExpressions.Regex.Matches(pdf, @"Tf ([0-9.]+) ([0-9.]+) Td")
            .Select(m => double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();
        Assert.True(baselines.Length > 1);
        // Arial 10 steps wrapped lines by 16 screen pixels: 240 twips.
        Assert.All(baselines.Zip(baselines.Skip(1)), pair => Assert.Equal(240 / 20.0, pair.First - pair.Second, 2));
    }

    [Theory]
    [InlineData(RptLineStyle.Dot, 0, "q 0 w [1 3] 0 d")]
    [InlineData(RptLineStyle.Dash, 0, "q 0 w [11 5] 0 d")]
    [InlineData(RptLineStyle.Single, 40, "q 2 w [] 0 d")]
    public void RenderPages_DrawsLinesWithCrystalsPen(RptLineStyle style, int width, string pen)
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "ReportFooterArea1", Sections = [new RptSection { Name = "ReportFooterSection1", Height = 600 }] }],
            Objects =
            [
                new RptObject
                {
                    Name = "Line3", Kind = "line", Area = "ReportFooterArea1", Left = 6000, Top = 360, Width = 1575,
                    Border = RptBorderShape.Line, LineStyle = style, LineWidth = width,
                },
            ],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        Assert.Contains(pen, pdf);
        // The pen's top edge is on the line's position: a 2 pt line is centred 1 pt below it.
        double y = (15840 - 360 - 360) / 20.0 - width / 40.0;
        Assert.Contains(FormattableString.Invariant($"318 {y:0.##} m 396.75 {y:0.##} l S"), pdf);
    }

    [Fact]
    public void PlacePages_UsesTheReportsMarginsAndPaper()
    {
        RptDefinition definition = Definition();
        definition = new RptDefinition
        {
            Areas = definition.Areas,
            Objects = definition.Objects,
            PageSetup = new RptPageSetup(15840, 12240, MarginLeft: 720, MarginRight: 360, MarginTop: 1080, MarginBottom: 1440),
        };

        PlacedPage first = RptPageLayout.PlacePages(definition, detailRows: 100)[0];

        Assert.All(first.Objects, p => Assert.Equal(720 + 240, p.X));
        Assert.Equal(1080 + 120, first.Objects.Min(p => p.Y));
        Assert.All(first.Objects, p => Assert.True(p.Y < 12240 - 1440));
        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));
        Assert.Contains("/MediaBox [0 0 792 612]", pdf);
    }

    [Fact]
    public void Layout_RepeatsTheDetailAreaForEachRow()
    {
        IReadOnlyList<PlacedObject> placed = RptPageLayout.PlaceFirstPage(Definition(), detailRows: 3);

        Assert.Equal(3, placed.Count);
        Assert.Equal([480, 880, 1280], placed.Select(p => p.Y).ToArray());
        Assert.Equal([0, 1, 2], placed.Select(p => p.RowIndex!.Value).ToArray());
        Assert.All(placed, p => Assert.Equal(RptPageSetup.DefaultMargin + 240, p.X));
    }

    [Fact]
    public void Layout_StopsAtThePageBottom()
    {
        IReadOnlyList<PlacedObject> placed = RptPageLayout.PlaceFirstPage(Definition(), detailRows: 100);

        Assert.InRange(placed.Count, 1, 40);
        Assert.All(placed, p => Assert.True(p.Y < RptPageSetup.Default.Height - RptPageSetup.DefaultMargin));
    }

    [Fact]
    public void Format_ProducesTheStatementStyle()
    {
        Assert.Equal("1,500.00", RptPdfRenderer.Format(1500m));
        Assert.Equal("31,228.91", RptPdfRenderer.Format(31228.91));
        Assert.Equal("11/24/2014", RptPdfRenderer.Format(new DateTime(2014, 11, 24)));
        Assert.Equal("Yes", RptPdfRenderer.Format(true));
        Assert.Equal("", RptPdfRenderer.Format(null));
    }

    [Fact]
    public void RenderPages_WrapsTextIntoTheObjectWidth()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 1200 }] }],
            Objects =
            [
                new RptObject
                {
                    Name = "Narration", Kind = "text", Text = "one two three four five six",
                    Area = "DetailArea1", Top = 0, Width = 600, Height = 1000,
                },
            ],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        // 600 twips = 30 pt wide at the default 8 pt font: "one two" fits, "one two three" does not.
        Assert.Contains("(one two) Tj", pdf);
        Assert.Contains("(six) Tj", pdf);
        Assert.DoesNotContain("(one two three) Tj", pdf);
    }

    [Fact]
    public void RenderPages_LeavesOutWrappedLinesThatDoNotFitTheBox()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] }],
            Objects =
            [
                new RptObject { Name = "Text1", Kind = "text", Text = "Sub Total:", Area = "DetailArea1", Width = 500, Height = 300 },
                new RptObject { Name = "Text2", Kind = "text", Text = "Order Date", Area = "DetailArea1", Left = 600, Width = 500, Height = 150 },
            ],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        // As in Crystal, a text taller than a line wraps at its width, and a line prints only
        // when its baseline is inside the box. A box shorter than a line does not wrap: its
        // line is cut at the edge.
        Assert.Contains("(Sub) Tj", pdf);
        Assert.DoesNotContain("Total:", pdf);
        Assert.Contains("(Order D", pdf);
    }

    [Theory]
    // Measured from Crystal's own PDF export: glyph size (pt), ascent and line height (twips).
    [InlineData("Arial", 10, false, 8.95, 178, 221)]
    [InlineData("Arial", 10, true, 8.75, 185, 230)]
    [InlineData("Arial", 16, true, 14.3, 295, 367)]
    public void CrystalFontMetrics_MatchCrystal(string face, double points, bool bold, double glyphSize, int ascent, int lineHeight)
    {
        CrystalFont font = CrystalFontMetrics.Resolve(face, points, bold, italic: false);

        Assert.Equal(glyphSize, font.GlyphSize, 3);
        Assert.Equal(ascent, font.Ascent);
        Assert.Equal(lineHeight, font.LineHeight);
    }

    [Fact]
    public void CrystalFontMetrics_MeasuresWithTheGlyphSize()
    {
        CrystalFont font = CrystalFontMetrics.Resolve("Arial", 10, bold: false, italic: false);

        // "Order Amount" is 6280 units wide in Arial; Crystal draws it 55.85 pt wide.
        Assert.Equal(6280 * 8.95 / 1000, font.Width("Order Amount"), 3);
        Assert.Equal(font.Width("?"), font.Width("中")); // not in WinAnsi: measured as '?'
    }

    [Fact]
    public void RenderPages_PlacesTextLikeCrystal()
    {
        var heading = new RptObject
        {
            Name = "Text4", Kind = "text", Text = "Order Amount", Area = "DetailArea1",
            Left = 7686, Top = 0, Width = 1255, Height = 221, FontName = "Arial", FontSize = 10,
            Alignment = RptAlignment.Right,
        };
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 221 }] }],
            Objects = [heading],
        };
        PlacedObject placed = Assert.Single(RptPageLayout.PlaceFirstPage(definition));

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        var match = System.Text.RegularExpressions.Regex.Match(pdf, @"/F1 ([0-9.]+) Tf ([0-9.]+) ([0-9.]+) Td \(Order Amount\) Tj");
        Assert.True(match.Success, pdf);
        Assert.Equal("8.95", match.Groups[1].Value);
        // Right-aligned on whole twips, ending at the box's right edge.
        double right = (placed.X + heading.Width) / 20.0;
        Assert.Equal(Math.Round((right - 6280 * 8.95 / 1000) * 20) / 20, double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), 3);
        // The baseline is the 600-dpi ascent (178 twips) below the object's top.
        double baseline = (RptPageSetup.Default.Height - placed.Y - 178) / 20.0;
        Assert.Equal(baseline, double.Parse(match.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture), 3);
    }

    [Fact]
    public void RenderPages_PrintsFieldsBlankWhenTheDataHasNoRows()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 240 }] }],
            Objects =
            [
                new RptObject
                {
                    Name = "AMOUNT1", Kind = "field", ReferenceKind = RptReferenceKind.Database, TableName = "Command",
                    FieldName = "AMOUNT", Area = "DetailArea1", Width = 1200, Height = 221,
                },
            ],
        };
        var empty = new DataTable();
        empty.Columns.Add("AMOUNT", typeof(object));

        string preview = PdfText.Of(RptPdfRenderer.RenderPages(definition));
        string blank = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = empty }));

        // Without data the field shows where it goes; with data that has no rows it is blank.
        Assert.Contains("([AMOUNT]) Tj", preview);
        Assert.DoesNotContain("[AMOUNT]", blank);
    }

    [Fact]
    public void RenderPages_KeepsTextParametersLeft()
    {
        var branch = new RptObject
        {
            Name = "branchCode1", Kind = "field", ReferenceKind = RptReferenceKind.Parameter, FieldName = "branchCode",
            Area = "DetailArea1", Left = 1870, Width = 1635, Height = 221,
        };
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 240 }] }],
            Objects = [branch],
            Parameters = [new RptParameter { Name = "branchCode", Value = "1041" }],
        };
        PlacedObject placed = Assert.Single(RptPageLayout.PlaceFirstPage(definition));

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        // A string parameter holding digits stays at the box's left edge, like Crystal's.
        var match = System.Text.RegularExpressions.Regex.Match(pdf, @"([0-9.]+) [0-9.]+ Td \(1041\) Tj");
        Assert.True(match.Success, pdf);
        Assert.Equal(placed.X / 20.0, double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 3);
    }

    [Fact]
    public void RenderPages_PrintsTheGivenPrintDate()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 240 }] }],
            Objects = [new RptObject { Name = "PrintDate1", Kind = "field", ReferenceKind = RptReferenceKind.Special, FieldName = "Print Date", Area = "DetailArea1", Width = 2000, Height = 221 }],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions
        {
            PrintTime = new DateTime(2024, 6, 30, 15, 0, 0),
            Culture = System.Globalization.CultureInfo.InvariantCulture,
        }));

        Assert.Contains("(06/30/2024) Tj", pdf);
    }

    [Fact]
    public void RenderPages_PrintsFieldsEmbeddedInText()
    {
        var label = new RptObject
        {
            Name = "Text1", Kind = "text", Text = "Branch Code: ", Area = "DetailArea1", Width = 3000, Height = 221,
            TextParts =
            [
                new RptTextPart { Text = "Branch Code: " },
                new RptTextPart { ReferenceKind = RptReferenceKind.Parameter, FieldName = "branchCode" },
                new RptTextPart { Text = " only" },
            ],
        };
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 240 }] }],
            Objects = [label],
            Parameters = [new RptParameter { Name = "branchCode", Value = "1013" }],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        Assert.Contains("(Branch Code: 1013 only) Tj", pdf);
    }

    [Fact]
    public void RenderPages_WritesNonAsciiTextInWinAnsi()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 221 }] }],
            Objects = [new RptObject { Name = "Text1", Kind = "text", Text = "Café €5", Area = "DetailArea1", Width = 2000, Height = 221 }],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        Assert.Contains(@"(Caf\351 \2005) Tj", pdf);
    }

    [Theory]
    [InlineData("$2,939.85", RptAlignment.Right)]
    [InlineData("(1,250.00)", RptAlignment.Right)]
    [InlineData("12.5%", RptAlignment.Right)]
    [InlineData("Order Amount", RptAlignment.Left)]
    [InlineData("$", RptAlignment.Left)]
    public void EffectiveAlignment_RightAlignsAmountsWithSymbols(string text, RptAlignment expected)
    {
        var obj = new RptObject { Name = "F", Kind = "field" };

        Assert.Equal(expected, RptPdfRenderer.EffectiveAlignment(obj, text));
    }

    [Fact]
    public void RenderPages_UsesTheSuppliedParameterOverTheSavedValue()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] }],
            Parameters = [new RptParameter { Name = "dateFrom", Index = 1, Value = new DateTime(2015, 11, 1) }],
            Objects =
            [
                new RptObject
                {
                    Name = "dateFrom1", Kind = "field", FieldName = "dateFrom",
                    ReferenceKind = RptReferenceKind.Parameter, Area = "DetailArea1",
                    Top = 120, Width = 1200, Height = 211,
                },
            ],
        };

        string saved = PdfText.Of(RptPdfRenderer.RenderPages(definition));
        Assert.Contains("(11/01/2015) Tj", saved);

        string supplied = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions
        {
            Parameters = new Dictionary<string, object?> { ["dateFrom"] = new DateTime(2014, 11, 17) },
        }));
        Assert.Contains("(11/17/2014) Tj", supplied);
    }

    [Fact]
    public void EffectiveAlignment_KeepsIdentifiersLeftAndRightAlignsNumbers()
    {
        var obj = new RptObject { Name = "X" };

        Assert.Equal(RptAlignment.Right, RptPdfRenderer.EffectiveAlignment(obj, "1,500.00"));
        Assert.Equal(RptAlignment.Right, RptPdfRenderer.EffectiveAlignment(obj, "0.00"));
        Assert.Equal(RptAlignment.Left, RptPdfRenderer.EffectiveAlignment(obj, "01304265045900"));
        Assert.Equal(RptAlignment.Left, RptPdfRenderer.EffectiveAlignment(obj, "00001066"));
        Assert.Equal(RptAlignment.Left, RptPdfRenderer.EffectiveAlignment(obj, "11/24/2014"));
        // An explicit alignment always wins.
        Assert.Equal(RptAlignment.Center, RptPdfRenderer.EffectiveAlignment(new RptObject { Name = "Y", Alignment = RptAlignment.Center }, "123"));
    }

    [Fact]
    public void ValueOf_MatchesColumnsCaseInsensitivelyAndChecksTheRow()
    {
        var table = new DataTable();
        table.Columns.Add("PostingDate", typeof(string));
        table.Rows.Add("11/24/2014");
        var obj = new RptObject { Name = "X", FieldName = "POSTINGDATE" };

        Assert.Equal("11/24/2014", RptPdfRenderer.ValueOf(obj, 0, table));
        // Header objects have no row and read the first one; out-of-range rows print nothing.
        Assert.Equal("11/24/2014", RptPdfRenderer.ValueOf(obj, null, table));
        Assert.Null(RptPdfRenderer.ValueOf(obj, 5, table));
    }

    [Fact]
    public void RenderFirstPage_ProducesAPdfWithTheText()
    {
        var table = new DataTable();
        table.Columns.Add("POSTINGDATE", typeof(string));
        table.Rows.Add("11/24/2014");

        byte[] pdf = RptPdfRenderer.RenderFirstPage(Definition(), new RptRenderOptions { Data = table });
        string text = PdfText.Of(pdf);

        Assert.StartsWith("%PDF-", text);
        Assert.Contains("(11/24/2014) Tj", text);
    }

    [Fact]
    public void RenderFirstPage_WithoutDataPrintsTheFieldName()
    {
        byte[] pdf = RptPdfRenderer.RenderFirstPage(Definition());
        string text = PdfText.Of(pdf);

        Assert.Contains("([POSTINGDATE]) Tj", text);
    }

    [Fact]
    public void PlacePages_ContinuesDetailRowsOnLaterPages()
    {
        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(Definition(), detailRows: 100);

        Assert.Equal(3, pages.Count);
        // Every row is printed exactly once, in order, across the pages.
        Assert.Equal(Enumerable.Range(0, 100), pages.SelectMany(p => p.Objects).Select(o => o.RowIndex!.Value));
        Assert.All(pages, p => Assert.All(p.Objects, o => Assert.True(o.Y < RptPageSetup.Default.Height - RptPageSetup.DefaultMargin)));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void PlacePages_StartsANewPageWhereTheAreaSays(bool before, bool after)
    {
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 300 }], NewPageBefore = before, NewPageAfter = after },
                new RptArea { Name = "ReportFooterArea1", Sections = [new RptSection { Name = "ReportFooterSection1", Height = 300 }] },
            ],
            Objects =
            [
                new RptObject { Name = "Row", Kind = "text", Text = "row", Area = "DetailArea1", Width = 1000, Height = 221 },
                new RptObject { Name = "End", Kind = "text", Text = "end", Area = "ReportFooterArea1", Width = 1000, Height = 221 },
            ],
        };

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, detailRows: 3);

        // One row a page; the footer follows the last row (before) or gets its own page (after),
        // and no page is left empty.
        Assert.Equal(after ? 4 : 3, pages.Count);
        Assert.All(pages.Take(3), p => Assert.Contains(p.Objects, o => o.Object.Name == "Row"));
        Assert.Contains(pages[^1].Objects, o => o.Object.Name == "End");
    }

    [Fact]
    public void PlacePages_RepeatsThePageHeaderAndKeepsTheFooterAtTheBottom()
    {
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "PageHeaderArea1", Sections = [new RptSection { Name = "PageHeaderSection1", Height = 200 }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] },
                new RptArea { Name = "PageFooterArea1", Sections = [new RptSection { Name = "PageFooterSection1", Height = 100 }] },
            ],
            Objects =
            [
                new RptObject { Name = "Title", Kind = "text", Text = "Title", Area = "PageHeaderArea1", Left = 100, Top = 10, Width = 1000, Height = 200 },
                new RptObject { Name = "Footer", Kind = "text", Text = "Footer", Area = "PageFooterArea1", Left = 100, Top = 5, Width = 1000, Height = 100 },
                new RptObject { Name = "POSTINGDATE1", Kind = "field", FieldName = "POSTINGDATE", Area = "DetailArea1", Left = 240, Top = 120, Width = 1200, Height = 211 },
            ],
        };

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, detailRows: 100);

        Assert.Equal(3, pages.Count);
        Assert.All(pages, p =>
        {
            Assert.Contains(p.Objects, o => o.Object.Name == "Title");
            PlacedObject footer = Assert.Single(p.Objects, o => o.Object.Name == "Footer");
            Assert.Equal(RptPageSetup.Default.Height - RptPageSetup.DefaultMargin - 100 + 5, footer.Y);
        });
    }

    [Fact]
    public void RenderPages_WritesOnePdfPagePerLaidOutPage()
    {
        var table = new DataTable();
        table.Columns.Add("POSTINGDATE", typeof(string));
        for (int i = 0; i < 100; i++)
        {
            table.Rows.Add("row " + i);
        }

        byte[] pdf = RptPdfRenderer.RenderPages(Definition(), new RptRenderOptions { Data = table });
        string text = PdfText.Of(pdf);

        int expected = RptPageLayout.PlacePages(Definition(), detailRows: 100).Count;
        Assert.Equal(expected, Count(text, "/Type /Page "));
        Assert.Contains("/Count " + expected, text);
    }

    [Fact]
    public void PlacePages_GroupsRowsAndRepeatsGroupAreas()
    {
        var definition = new RptDefinition
        {
            Groups = [new RptGroup { Level = 0, FieldName = "CATEGORY" }],
            Areas =
            [
                new RptArea { Name = "GroupHeaderArea1", Sections = [new RptSection { Name = "GroupHeaderSection1", Height = 100 }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] },
                new RptArea { Name = "GroupFooterArea1", Sections = [new RptSection { Name = "GroupFooterSection1", Height = 100 }] },
            ],
            Objects =
            [
                new RptObject { Name = "GroupValue", Kind = "field", FieldName = "CATEGORY", Area = "GroupHeaderArea1", Top = 10, Width = 1000, Height = 100 },
                new RptObject { Name = "POSTINGDATE1", Kind = "field", FieldName = "POSTINGDATE", Area = "DetailArea1", Top = 120, Width = 1200, Height = 211 },
                new RptObject { Name = "GroupEnd", Kind = "text", Text = "End", Area = "GroupFooterArea1", Top = 10, Width = 1000, Height = 100 },
            ],
        };
        var table = new DataTable();
        table.Columns.Add("CATEGORY", typeof(string));
        table.Columns.Add("POSTINGDATE", typeof(string));
        table.Rows.Add("B", "b1");
        table.Rows.Add("A", "a1");
        table.Rows.Add("B", "b2");
        table.Rows.Add("A", "a2");

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, detailRows: 4, data: table);
        List<PlacedObject> objects = pages.SelectMany(p => p.Objects).ToList();

        // Ascending by category: group A (rows 1 and 3) first, then B (rows 0 and 2).
        Assert.Equal([1, 3, 0, 2], objects.Where(o => o.Object.Name == "POSTINGDATE1").Select(o => o.RowIndex!.Value));
        // Each group's header prints its first row and its footer follows the last.
        Assert.Equal([1, 0], objects.Where(o => o.Object.Name == "GroupValue").Select(o => o.RowIndex!.Value));
        List<PlacedObject> footers = objects.Where(o => o.Object.Name == "GroupEnd").ToList();
        Assert.Equal(2, footers.Count);
        // The footer knows which rows its group covers, for summaries.
        Assert.Equal([1, 3], footers[0].Scope);
        Assert.Equal([0, 2], footers[1].Scope);
    }

    [Fact]
    public void SummaryValue_RunningTotalsAccumulateToTheCurrentRow()
    {
        var definition = new RptDefinition
        {
            Summaries = [new RptSummary { Name = "nBalance", Function = RptAggregate.Sum, FieldName = "AMOUNT", IsRunning = true }],
        };
        var table = new DataTable();
        table.Columns.Add("AMOUNT", typeof(decimal));
        table.Rows.Add(10m);
        table.Rows.Add(20m);
        table.Rows.Add(30m);
        var obj = new RptObject { Name = "n1", Kind = "field", FieldName = "nBalance", ReferenceKind = RptReferenceKind.Summary };

        Assert.Equal("10.00", RptPdfRenderer.SummaryValue(obj, null, definition, table, rowIndex: 0));
        Assert.Equal("30.00", RptPdfRenderer.SummaryValue(obj, null, definition, table, rowIndex: 1));
        Assert.Equal("60.00", RptPdfRenderer.SummaryValue(obj, null, definition, table, rowIndex: 2));
    }

    [Fact]
    public void SummaryValue_AggregatesTheScopeRows()
    {
        var definition = new RptDefinition
        {
            Summaries =
            [
                new RptSummary { Name = "totalDebit", Function = RptAggregate.Sum, FieldName = "AMOUNTDEBIT" },
                new RptSummary { Name = "rowCount", Function = RptAggregate.Count, FieldName = "AMOUNTDEBIT" },
            ],
        };
        var table = new DataTable();
        table.Columns.Add("AMOUNTDEBIT", typeof(string));
        table.Rows.Add("10");
        table.Rows.Add("20.50");
        table.Rows.Add(DBNull.Value);
        table.Rows.Add("5");

        var sum = new RptObject { Name = "totalDebit1", Kind = "field", FieldName = "totalDebit", ReferenceKind = RptReferenceKind.Summary };
        var count = new RptObject { Name = "count1", Kind = "field", FieldName = "rowCount", ReferenceKind = RptReferenceKind.Summary };

        Assert.Equal("35.50", RptPdfRenderer.SummaryValue(sum, [0, 1, 2, 3], definition, table));
        Assert.Equal("30.50", RptPdfRenderer.SummaryValue(sum, [0, 1], definition, table));
        Assert.Equal("3", RptPdfRenderer.SummaryValue(count, [0, 1, 2, 3], definition, table));
        Assert.Null(RptPdfRenderer.SummaryValue(sum, null, definition, table));
    }

    [Fact]
    public void RenderPages_PrefersSuppliedColumnsThenEvaluatesTheFormula()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] }],
            Formulas = [new RptFormula { Name = "double", Expression = "{Command.AMOUNT} * 2" }],
            Objects =
            [
                new RptObject
                {
                    Name = "double1", Kind = "field", FieldName = "double", ReferenceKind = RptReferenceKind.Formula,
                    Area = "DetailArea1", Top = 120, Width = 1200, Height = 211,
                },
            ],
        };

        // A supplied column with the formula's name wins (e.g. a precomputed value).
        var supplied = new DataTable();
        supplied.Columns.Add("double", typeof(string));
        supplied.Rows.Add("999.00");
        string first = PdfText.Of(
            RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = supplied }));
        Assert.Contains("(999.00) Tj", first);

        // Without it, the formula text is evaluated.
        var amount = new DataTable();
        amount.Columns.Add("AMOUNT", typeof(string));
        amount.Rows.Add("21");
        string second = PdfText.Of(
            RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = amount }));
        Assert.Contains("(42.00) Tj", second);
    }

    [Fact]
    public void RenderPages_EmbedsPictureObjects()
    {
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 800 }] }],
            Objects =
            [
                new RptObject
                {
                    Name = "Picture1", Kind = "picture", Area = "DetailArea1",
                    Left = 100, Top = 100, Width = 400, Height = 400, ImageData = TinyBmp(),
                },
            ],
        };

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition));

        Assert.Contains("/Subtype /Image /Width 2 /Height 2", pdf);
        Assert.Contains("/Im1 Do", pdf);
    }

    [Fact]
    public void BmpImage_DecodesTopDownRgb()
    {
        Assert.True(BmpImage.TryDecode(TinyBmp(), out int width, out int height, out byte[] rgb));

        Assert.Equal(2, width);
        Assert.Equal(2, height);
        // File rows are bottom-up: the first stored row is the bottom one (blue, green),
        // the second is the top (red, white).
        Assert.Equal(new byte[] { 255, 0, 0, 255, 255, 255, 0, 0, 255, 0, 255, 0 }, rgb);
    }

    /// <summary>A 2x2 24-bit uncompressed BMP: top row red, white; bottom row blue, green.</summary>
    private static byte[] TinyBmp()
    {
        const int width = 2;
        const int height = 2;
        const int stride = 8;
        var bmp = new byte[54 + stride * height];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.GetBytes(bmp.Length).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(width).CopyTo(bmp, 18);
        BitConverter.GetBytes(height).CopyTo(bmp, 22);
        bmp[26] = 1;
        bmp[28] = 24;
        // Stored bottom-up, BGR order, rows padded to 4 bytes.
        byte[] pixels =
        [
            255, 0, 0, 0, 255, 0, 0, 0, // bottom: blue, green
            0, 0, 255, 255, 255, 255, 0, 0, // top: red, white
        ];
        pixels.CopyTo(bmp, 54);
        return bmp;
    }

    private static int Count(string text, string value)
    {
        int count = 0;
        for (int i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [Fact]
    public void PlacePages_GivesPageHeadersTheFirstRecordAndFootersTheLast()
    {
        RptObject header = new() { Name = "GroupNameREGION1", Kind = "field", Area = "PageHeaderArea1", Height = 200, Width = 1000, IsGroupName = true, ReferenceIndex = 0 };
        RptObject detail = new() { Name = "ID1", Kind = "field", Area = "DetailArea1", Height = 200, Width = 1000, FieldName = "ID", ReferenceKind = RptReferenceKind.Database };
        RptObject footer = new() { Name = "ID2", Kind = "field", Area = "PageFooterArea1", Height = 200, Width = 1000, FieldName = "ID", ReferenceKind = RptReferenceKind.Database };
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "PageHeaderArea1", Sections = [new RptSection { Name = "PageHeaderSection1", Height = 300 }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 4000 }] },
                new RptArea { Name = "PageFooterArea1", Sections = [new RptSection { Name = "PageFooterSection1", Height = 300 }] },
            ],
            Groups = [new RptGroup { Level = 0, TableName = "T", FieldName = "REGION" }],
            Objects = [header, detail, footer],
        };
        var data = new DataTable();
        data.Columns.Add("REGION", typeof(string));
        data.Columns.Add("ID", typeof(int));
        foreach ((string region, int id) in new[] { ("East", 1), ("East", 2), ("East", 3), ("West", 4), ("West", 5), ("West", 6) })
        {
            data.Rows.Add(region, id);
        }

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition, detailRows: data.Rows.Count, data: data);

        // A few 4000-twip rows fit on a page; each page header names the group its first row
        // is in, and each footer prints its last row. (When a page ends with the next group's
        // header, that header's row is the last one printed, as in Crystal.)
        Assert.True(pages.Count >= 2);
        foreach (PlacedPage page in pages)
        {
            int[] rows = page.Objects.Where(o => o.Object == detail).Select(o => o.RowIndex!.Value).ToArray();
            Assert.Equal(rows[0], Assert.Single(page.Objects, o => o.Object == header).RowIndex);
            Assert.Equal(rows[^1], Assert.Single(page.Objects, o => o.Object == footer).RowIndex);
        }

        PlacedPage second = pages[1];
        int firstOnSecond = second.Objects.First(o => o.Object == detail).RowIndex!.Value;
        PlacedObject secondHeader = Assert.Single(second.Objects, o => o.Object == header);
        Assert.Equal(
            (string)data.Rows[firstOnSecond]["REGION"],
            RptPdfRenderer.GroupNameValue(header, 0, secondHeader, definition, new RptRenderOptions { Data = data }));
    }

    // ---- Conditional Suppress and record selection ----

    private static DataTable Postings(params string[] dates)
    {
        var table = new DataTable();
        table.Columns.Add("POSTINGDATE", typeof(string));
        foreach (string date in dates)
        {
            table.Rows.Add(date);
        }

        return table;
    }

    [Fact]
    public void RenderPages_SuppressesASectionWhereItsFormulaIsTrue()
    {
        // The checkbox is ticked, but a Suppress formula decides on its own, as in Crystal.
        var definition = new RptDefinition
        {
            Areas = [new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400, Suppressed = true, SuppressFormula = "{Command.POSTINGDATE} = \"hide\"" }] }],
            Objects = Definition().Objects,
        };

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = Postings("keep 1", "hide", "keep 2") }));

        Assert.Contains("keep 1", text);
        Assert.Contains("keep 2", text);
        Assert.DoesNotContain("hide", text);
    }

    [Fact]
    public void RenderPages_SuppressesAnObjectWhereItsFormulaIsTrue()
    {
        var definition = new RptDefinition
        {
            Areas = Definition().Areas,
            Objects = [Definition().Objects[0] with { SuppressFormula = "{Command.POSTINGDATE} startswith \"secret\"" }],
        };

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = Postings("open", "secret") }));

        Assert.Contains("open", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public void RenderPages_PrintsOnlyTheRowsTheRecordSelectionKeeps()
    {
        var definition = new RptDefinition
        {
            Areas = Definition().Areas,
            Objects = Definition().Objects,
            Formulas = [new RptFormula { Name = "Record Selection", Expression = "{Command.POSTINGDATE} <> \"drop\"" }],
        };

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = Postings("first", "drop", "last") }));

        Assert.Contains("first", text);
        Assert.Contains("last", text);
        Assert.DoesNotContain("drop", text);
    }

    [Fact]
    public void RenderPages_ReadsAJoinedFieldByItsTable()
    {
        var definition = new RptDefinition
        {
            Areas = Definition().Areas,
            Objects = [Definition().Objects[0] with { TableName = "Command_1" }],
        };
        DataTable data = Postings("from Command");
        data.Columns.Add("Command_1.POSTINGDATE", typeof(string));
        data.Rows[0]["Command_1.POSTINGDATE"] = "from Command_1";

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data }));

        Assert.Contains("from Command_1", text);
    }

    [Theory]
    [InlineData("Section_Visibility", 3)]
    [InlineData("Object_Visibility", null)]
    public void ConditionIndex_ReadsTheFormulaANamedSlotPointsAt(string name, int? expected)
    {
        // Two slots: "@Section_Visibility" -> formula 3, "@Font_Color" empty (0xFFFF).
        byte[] Slot(string slot, ushort index)
        {
            byte[] text = Encoding.ASCII.GetBytes("@" + slot + "\0");
            return [0, 0, 0, (byte)text.Length, .. text, 1, (byte)(index >> 8), (byte)index];
        }

        byte[] data = [9, 9, .. Slot("Section_Visibility", 3), .. Slot("Font_Color", 0xFFFF)];

        Assert.Equal(expected, RptDefinition.ConditionIndex(data, name));
        Assert.Null(RptDefinition.ConditionIndex(data, "Font_Color"));
    }
}
