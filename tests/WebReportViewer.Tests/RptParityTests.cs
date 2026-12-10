using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

/// <summary>Behaviours found by comparing native output with Crystal's on real reports.</summary>
public class RptParityTests
{
    [Theory]
    [InlineData(0x0003, 1, 9, 0, 0, 11906, 16838)]      // A4 portrait
    [InlineData(0x0003, 2, 1, 0, 0, 15840, 12240)]      // Letter landscape
    [InlineData(0x000F, 1, 256, 2970, 2100, 11905, 16837)] // custom size, in tenths of a mm
    public void DevmodePaper_ReadsTheSizeAndOrientation(int fields, int orientation, int size, int length, int width, int expectedWidth, int expectedHeight)
    {
        byte[] data =
        [
            (byte)(fields >> 24), (byte)(fields >> 16), (byte)(fields >> 8), (byte)fields,
            (byte)(orientation >> 8), (byte)orientation,
            (byte)(size >> 8), (byte)size,
            (byte)(length >> 8), (byte)length,
            (byte)(width >> 8), (byte)width,
        ];

        Assert.Equal((expectedWidth, expectedHeight), RptDefinition.DevmodePaper(data));
    }

    [Fact]
    public void DevmodePaper_IsUnknownForAnUnlistedSize() =>
        Assert.Null(RptDefinition.DevmodePaper([0, 0, 0, 3, 0, 1, 0x01, 0x00]));

    [Fact]
    public void RenderPages_LeavesOutAnObjectWhoseSuppressBoxIsTicked()
    {
        var definition = new RptDefinition
        {
            Areas = [Detail()],
            Objects =
            [
                Field("SHOWN", left: 240),
                Field("HIDDEN", left: 3000) with { Suppressed = true },
            ],
        };
        var data = new DataTable();
        data.Columns.Add("SHOWN", typeof(string));
        data.Columns.Add("HIDDEN", typeof(string));
        data.Rows.Add("visible", "secret");

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data }));

        Assert.Contains("visible", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public void RenderPages_EvaluatesASuppressedFormulaFieldForTheVariablesItSets()
    {
        // The suppressed field sets the variable; the visible one, placed earlier, prints it.
        var definition = new RptDefinition
        {
            Areas = [Detail()],
            Formulas =
            [
                new RptFormula { Name = "show", Expression = "WhilePrintingRecords; StringVar label; label" },
                new RptFormula { Name = "set", Expression = "WhilePrintingRecords; StringVar label := {Command.NAME}; \"never printed\"" },
            ],
            Objects =
            [
                Field("show", left: 240) with { ReferenceKind = RptReferenceKind.Formula },
                Field("set", left: 3000) with { ReferenceKind = RptReferenceKind.Formula, Suppressed = true },
            ],
        };
        var data = new DataTable();
        data.Columns.Add("NAME", typeof(string));
        data.Rows.Add("from the hidden field");

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data }));

        Assert.Contains("from the hidden field", text);
        Assert.DoesNotContain("never printed", text);
    }

    [Fact]
    public void PlacePages_BreaksAfterAnAreaWhoseSectionsAreAllSuppressed()
    {
        // An empty report header that only starts a new page, as Crystal reports use them.
        RptObject detail = new() { Name = "Detail", Kind = "text", Area = "DetailArea1", Height = 100, Width = 500 };
        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "ReportHeaderArea1", NewPageAfter = true, Sections = [new RptSection { Name = "ReportHeaderSection1", Height = 300, Suppressed = true }] },
                Detail(),
            ],
            Objects = [detail],
        };

        IReadOnlyList<PlacedPage> pages = RptPageLayout.PlacePages(definition);

        Assert.Equal(2, pages.Count);
        Assert.DoesNotContain(pages[0].Objects, o => o.Object == detail);
        Assert.Contains(pages[1].Objects, o => o.Object == detail);
    }

    [Fact]
    public void Evaluate_ReadsANullFieldAsItsDefaultWhenTheReportConvertsNulls()
    {
        var data = new DataTable();
        data.Columns.Add("RATE", typeof(decimal));
        data.Columns.Add("FLAG", typeof(string));
        data.Rows.Add(DBNull.Value, DBNull.Value);
        var types = new Dictionary<string, RptValueType> { ["RATE"] = RptValueType.Number, ["FLAG"] = RptValueType.String };

        object? Run(bool convert, string expression) => FormulaEvaluator.Evaluate(expression, new FormulaContext
        {
            Definition = new RptDefinition { ConvertNullsToDefault = convert, FieldTypes = types },
            Data = data,
            Row = 0,
        });

        Assert.Equal(1m, Run(true, "{Command.RATE} + 1"));
        Assert.Equal("", Run(true, "{Command.FLAG}"));
        Assert.Null(Run(false, "{Command.RATE} + 1"));
    }

    [Fact]
    public void RenderPages_PrintsANullNumberAsZeroWhenTheReportConvertsNulls()
    {
        var data = new DataTable();
        data.Columns.Add("RATE", typeof(decimal));
        data.Rows.Add(DBNull.Value);
        RptDefinition Report(bool convert) => new()
        {
            Areas = [Detail()],
            Objects = [Field("RATE", left: 240) with { ValueType = RptValueType.Number }],
            FieldTypes = new Dictionary<string, RptValueType> { ["RATE"] = RptValueType.Number },
            ConvertNullsToDefault = convert,
        };

        Assert.Contains("(0.00) Tj", PdfText.Of(RptPdfRenderer.RenderPages(Report(true), new RptRenderOptions { Data = data })));
        Assert.DoesNotContain("(0.00) Tj", PdfText.Of(RptPdfRenderer.RenderPages(Report(false), new RptRenderOptions { Data = data })));
    }

    [Theory]
    [InlineData(RptValueType.Number, 0)]
    [InlineData(RptValueType.String, "")]
    [InlineData(RptValueType.Boolean, false)]
    public void EmptyFormulaValue_IsTheTypesDefaultForAFormulaWithNoBody(RptValueType type, object expected)
    {
        // Only a comment: Crystal prints the type's default (0.00 for a number), not nothing.
        var formula = new RptFormula { Name = "factor", Expression = "//IF(DateValue({?Date}) > 0)\n// THEN 1", ValueType = type };

        object? value = FormulaEvaluator.EmptyFormulaValue(formula);

        Assert.Equal(expected is int i ? i : expected, value is decimal d ? (int)d : value);
    }

    [Fact]
    public void EmptyFormulaValue_IsNullForAFormulaWithABody() =>
        Assert.Null(FormulaEvaluator.EmptyFormulaValue(new RptFormula { Name = "rate", Expression = "if {Command.FLAG} = 'N' then {Command.RATE}", ValueType = RptValueType.Number }));

    [Fact]
    public void RenderPages_EvaluatesAFormulaNamedLikeADatabaseField()
    {
        // @sourceBranch is not the SOURCEBRANCH column, though their names match.
        var definition = new RptDefinition
        {
            Areas = [Detail()],
            Formulas = [new RptFormula { Name = "sourceBranch", Expression = "\"from the formula\"" }],
            Objects = [Field("sourceBranch", left: 240) with { ReferenceKind = RptReferenceKind.Formula }],
            FieldTypes = new Dictionary<string, RptValueType>(StringComparer.OrdinalIgnoreCase) { ["SOURCEBRANCH"] = RptValueType.String },
        };
        var data = new DataTable();
        data.Columns.Add("SOURCEBRANCH", typeof(string));
        data.Rows.Add("from the column");

        string text = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data }));

        Assert.Contains("from the formula", text);
        Assert.DoesNotContain("from the column", text);
    }

    [Fact]
    public void SummaryValue_RunsATotalFromTheStartOfItsResetGroup()
    {
        var data = new DataTable();
        data.Columns.Add("Region", typeof(string));
        data.Columns.Add("Amount", typeof(decimal));
        data.Rows.Add("East", 10m);
        data.Rows.Add("East", 15.5m);
        data.Rows.Add("West", 100m);
        data.Rows.Add("West", 1m);
        RptDefinition Report(RptTotalCondition reset) => new()
        {
            Groups = [new RptGroup { Level = 0, FieldName = "Region" }],
            Summaries = [new RptSummary { Name = "running", Function = RptAggregate.Sum, FieldName = "Amount", IsRunning = true, Reset = reset }],
        };
        var total = new RptObject { Name = "running1", Kind = "field", FieldName = "running", ReferenceKind = RptReferenceKind.Summary };

        RptDefinition byGroup = Report(new RptTotalCondition(RptTotalConditionKind.OnChangeOfGroup) { Group = 0 });
        Assert.Equal("100.00", RptPdfRenderer.SummaryValue(total, [2, 3], byGroup, data, rowIndex: 2));
        Assert.Equal("101.00", RptPdfRenderer.SummaryValue(total, [2, 3], byGroup, data, rowIndex: 3));

        // Never reset: from the first row of the report, whatever group it prints in.
        RptDefinition never = Report(RptTotalCondition.None);
        Assert.Equal("125.50", RptPdfRenderer.SummaryValue(total, [2, 3], never, data, rowIndex: 2));
    }

    [Fact]
    public void RenderPages_DoesNotSelectSavedRowsAgain()
    {
        // Crystal selected the saved rows when it saved them, with parameter values (here a
        // range) the native engine may not be able to read back.
        var definition = new RptDefinition
        {
            Areas = [Detail()],
            Objects = [Field("NAME", left: 240)],
            Formulas = [new RptFormula { Name = "Record Selection", Expression = "{Command.NAME} = \"never\"" }],
        };
        var data = new DataTable();
        data.Columns.Add("NAME", typeof(string));
        data.Rows.Add("saved row");

        Assert.Contains("saved row", PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data, DataIsSelected = true })));
        Assert.DoesNotContain("saved row", PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = data })));
    }

    private static RptArea Detail() => new() { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 400 }] };

    private static RptObject Field(string name, int left) => new()
    {
        Name = name + "1", Kind = "field", FieldName = name, ReferenceKind = RptReferenceKind.Database,
        Area = "DetailArea1", Left = left, Top = 120, Width = 2400, Height = 211,
    };
}
