using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

/// <summary>What keeps large reports fast must not change their output.</summary>
public class LargeReportTests
{
    private static RptObject SummaryField(string name) =>
        new() { Name = name + "1", Kind = "field", FieldName = name, ReferenceKind = RptReferenceKind.Summary };

    private static DataTable Amounts(params decimal[] amounts)
    {
        var table = new DataTable();
        table.Columns.Add("AMOUNT", typeof(object));
        foreach (decimal amount in amounts)
        {
            table.Rows.Add(amount);
        }

        return table;
    }

    [Theory]
    [InlineData(RptAggregate.Sum, 0, "1.00")]
    [InlineData(RptAggregate.Sum, 63, "2,080.00")]
    [InlineData(RptAggregate.Sum, 64, "2,145.00")]
    [InlineData(RptAggregate.Sum, 199, "20,100.00")]
    [InlineData(RptAggregate.Maximum, 130, "131.00")]
    [InlineData(RptAggregate.DistinctCount, 150, "151")]
    public void SummaryValue_RunningTotalIsRightAcrossCheckpoints(RptAggregate function, int row, string expected)
    {
        var definition = new RptDefinition
        {
            Summaries = [new RptSummary { Name = "run", Function = function, FieldName = "AMOUNT", IsRunning = true }],
        };
        DataTable table = Amounts(Enumerable.Range(1, 200).Select(n => (decimal)n).ToArray());

        Assert.Equal(expected, RptPdfRenderer.SummaryValue(SummaryField("run"), null, definition, table, rowIndex: row));
    }

    [Fact]
    public void SummaryValue_RunningTotalInAGroupCoversItsRowsUpToThisOne()
    {
        var definition = new RptDefinition
        {
            Summaries = [new RptSummary { Name = "run", Function = RptAggregate.Sum, FieldName = "AMOUNT", IsRunning = true }],
        };
        DataTable table = Amounts(1, 10, 100, 1000);
        RptObject run = SummaryField("run");

        // The group's rows in print order need not be in index order.
        IReadOnlyList<int> group = [3, 0, 2];
        Assert.Equal("101.00", RptPdfRenderer.SummaryValue(run, group, definition, table, rowIndex: 2));
        Assert.Equal("1.00", RptPdfRenderer.SummaryValue(run, group, definition, table, rowIndex: 1));
        Assert.Equal("1,101.00", RptPdfRenderer.SummaryValue(run, group, definition, table, rowIndex: 3));
        Assert.Equal("1,101.00", RptPdfRenderer.SummaryValue(run, group, definition, table));
    }

    [Fact]
    public void SummaryValue_FollowsChangesToTheData()
    {
        var definition = new RptDefinition
        {
            Summaries =
            [
                new RptSummary { Name = "total", Function = RptAggregate.Sum, FieldName = "AMOUNT" },
                new RptSummary { Name = "run", Function = RptAggregate.Sum, FieldName = "AMOUNT", IsRunning = true },
            ],
        };
        DataTable table = Amounts(1, 2, 3);
        Assert.Equal("6.00", RptPdfRenderer.SummaryValue(SummaryField("total"), [0, 1, 2], definition, table));
        Assert.Equal("3.00", RptPdfRenderer.SummaryValue(SummaryField("run"), null, definition, table, rowIndex: 1));

        table.Rows[0]["AMOUNT"] = 10m;
        table.Rows.Add(4m);

        IReadOnlyList<int> all = [0, 1, 2, 3];
        Assert.Equal("19.00", RptPdfRenderer.SummaryValue(SummaryField("total"), all, definition, table));
        Assert.Equal("12.00", RptPdfRenderer.SummaryValue(SummaryField("run"), null, definition, table, rowIndex: 1));
    }

    [Fact]
    public void SummaryValue_TotalsAFormulaOverTheRows()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "income", Expression = "if {Command.AMOUNT} > 0 then {Command.AMOUNT}" },
                new RptFormula { Name = "net", Expression = "{@income} + {@income}" },
            ],
            Summaries =
            [
                new RptSummary { Name = "income", Function = RptAggregate.Sum, FieldName = "@income" },
                new RptSummary { Name = "net", Function = RptAggregate.Sum, FieldName = "@net" },
                new RptSummary { Name = "most", Function = RptAggregate.Maximum, FieldName = "@income" },
                new RptSummary { Name = "average", Function = RptAggregate.Average, FieldName = "AMOUNT" },
            ],
        };
        DataTable table = Amounts(5, -3, 7);

        Assert.Equal("12.00", RptPdfRenderer.SummaryValue(SummaryField("income"), [0, 1, 2], definition, table));
        Assert.Equal("24.00", RptPdfRenderer.SummaryValue(SummaryField("net"), [0, 1, 2], definition, table));
        Assert.Equal("7.00", RptPdfRenderer.SummaryValue(SummaryField("most"), [0, 1, 2], definition, table));
        Assert.Equal("3.00", RptPdfRenderer.SummaryValue(SummaryField("average"), [0, 1, 2], definition, table));
    }

    [Fact]
    public void SummaryValue_StopsAtAFormulaCycle()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "a", Expression = "{@b}" },
                new RptFormula { Name = "b", Expression = "{@a}" },
                new RptFormula { Name = "c", Expression = "{@a} + {Command.AMOUNT}" },
            ],
            Summaries = [new RptSummary { Name = "total", Function = RptAggregate.Count, FieldName = "@a" }],
        };
        DataTable table = Amounts(1, 2);

        Assert.Equal("0", RptPdfRenderer.SummaryValue(SummaryField("total"), [0, 1], definition, table));
    }

    [Fact]
    public void Evaluate_ReevaluatesFormulasWhenTheReportAssignsVariables()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "counter", Expression = "Global NumberVar n; n := n + 1; n" },
                new RptFormula { Name = "twice", Expression = "{@counter} + {@counter}" },
            ],
        };

        // Kept per row, the counter would give 1 + 1.
        Assert.Equal(3m, FormulaEvaluator.Evaluate("{@twice}", new FormulaContext { Definition = definition }));
    }

    [Fact]
    public void RenderPages_StoresAPictureOnEveryPageOnce()
    {
        // A 1x1 24-bit BMP.
        byte[] bmp = new byte[58];
        "BM"u8.CopyTo(bmp);
        BitConverter.GetBytes(58).CopyTo(bmp, 2);
        BitConverter.GetBytes(54).CopyTo(bmp, 10);
        BitConverter.GetBytes(40).CopyTo(bmp, 14);
        BitConverter.GetBytes(1).CopyTo(bmp, 18);
        BitConverter.GetBytes(1).CopyTo(bmp, 22);
        BitConverter.GetBytes((short)1).CopyTo(bmp, 26);
        BitConverter.GetBytes((short)24).CopyTo(bmp, 28);
        bmp[54] = 255;

        var definition = new RptDefinition
        {
            Areas =
            [
                new RptArea { Name = "PageHeaderArea1", Sections = [new RptSection { Name = "PageHeaderSection1", Height = 400 }] },
                new RptArea { Name = "DetailArea1", Sections = [new RptSection { Name = "DetailSection1", Height = 4000 }] },
            ],
            Objects = [new RptObject { Name = "Logo", Kind = "picture", Area = "PageHeaderArea1", Width = 400, Height = 400, ImageData = bmp }],
        };
        DataTable rows = Amounts(1, 2, 3, 4, 5, 6, 7, 8, 9, 10);

        string pdf = PdfText.Of(RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = rows }));

        Assert.True(System.Text.RegularExpressions.Regex.Count(pdf, "/Type /Page ") > 2, pdf);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(pdf, "/Subtype /Image"));
        Assert.Equal(System.Text.RegularExpressions.Regex.Count(pdf, "/Type /Page "), System.Text.RegularExpressions.Regex.Count(pdf, "/Im1 Do"));
    }
}
