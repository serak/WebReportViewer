using System.Data;
using System.Globalization;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptGroupSummaryTests
{
    private static DataTable Orders()
    {
        var table = new DataTable();
        table.Columns.Add("Region", typeof(string));
        table.Columns.Add("Amount", typeof(decimal));
        table.Columns.Add("Shipped", typeof(DateTime));
        table.Rows.Add("East", 10m, new DateTime(2001, 6, 1));
        table.Rows.Add("East", 15.5m, new DateTime(2001, 6, 5));
        table.Rows.Add("West", 100m, new DateTime(2001, 5, 30));
        return table;
    }

    private static readonly RptDefinition Definition = new()
    {
        Groups = [new RptGroup { Level = 0, TableName = "Orders", FieldName = "Region" }],
        PlainSummaries =
        [
            new RptSummary { Name = "", Function = RptAggregate.Sum, TableName = "Orders", FieldName = "Amount" },
            new RptSummary { Name = "", Function = RptAggregate.Maximum, TableName = "Orders", FieldName = "Shipped" },
        ],
    };

    /// <summary>A summary object as the reader makes it: the summarized field's name, the summary's index.</summary>
    private static RptObject Summary(int index) => new()
    {
        Name = "Sumof" + index,
        ReferenceKind = RptReferenceKind.Summary,
        FieldName = "Amount",
        ReferenceIndex = index,
        ValueType = RptValueType.Currency,
        CurrencyFormat = new RptNumberFormat { SymbolFormat = RptCurrencySymbolFormat.Floating },
    };

    [Fact]
    public void SummaryValue_TotalsAPlainSummaryOverItsGroupOrTheWholeReport()
    {
        DataTable data = Orders();

        Assert.Equal("$25.50", RptPdfRenderer.SummaryValue(Summary(0), [0, 1], Definition, data, rowIndex: 1));
        // In a report header or footer it totals every row.
        Assert.Equal("$125.50", RptPdfRenderer.SummaryValue(Summary(0), null, Definition, data));
    }

    [Fact]
    public void SummaryValue_TakesTheLatestDateForAMaximum()
    {
        RptObject latest = Summary(1) with { ValueType = RptValueType.Date };

        Assert.Equal("06/05/2001", RptPdfRenderer.SummaryValue(latest, null, Definition, Orders()));
    }

    [Fact]
    public void GroupNameValue_PrintsTheGroupFieldOfThePlacedRow()
    {
        var name = new RptObject { Name = "Field5", IsGroupName = true, ReferenceIndex = 0 };
        var options = new RptRenderOptions { Data = Orders() };

        Assert.Equal("West", RptPdfRenderer.GroupNameValue(name, 0, new PlacedObject(name, 0, 0, RowIndex: 2), Definition, options));
        Assert.Null(RptPdfRenderer.GroupNameValue(name, 1, new PlacedObject(name, 0, 0, RowIndex: 2), Definition, options));
    }

    [Fact]
    public void TopN_KeepsTheGroupsWithTheLargestOrSmallestTotals()
    {
        DataTable data = Orders();
        data.Rows.Add("North", 30m, new DateTime(2001, 6, 2));
        // Groups as the layout forms them, by region: East (25.50), North (30), West (100).
        List<List<int>> buckets = [[0, 1], [3], [2]];
        RptGroup group = Definition.Groups[0] with { TopN = 2 };

        RptDefinition top = Definition.With(sort: new RptSortField { Name = "Sum of Orders.Amount", Kind = RptSortKind.Summary, Index = 0, Descending = true });
        RptDefinition bottom = Definition.With(sort: new RptSortField { Name = "Sum of Orders.Amount", Kind = RptSortKind.Summary, Index = 0 });

        Assert.Equal([[2], [3]], RptPageLayout.TopN(top, data, group, buckets));
        Assert.Equal([[0, 1], [3]], RptPageLayout.TopN(bottom, data, group, buckets));
        // A group without N keeps every group in its order.
        Assert.Equal(buckets, RptPageLayout.TopN(top, data, group with { TopN = 0 }, buckets));
    }

    [Fact]
    public void SpecialValue_PrintsThePrintDateAndTime()
    {
        var options = new RptRenderOptions { PrintTime = new DateTime(2026, 12, 8, 14, 5, 9), Culture = CultureInfo.InvariantCulture };
        var date = new RptObject { Name = "PrintDate1", ReferenceKind = RptReferenceKind.Special, FieldName = "Print Date" };
        var time = new RptObject
        {
            Name = "PrintTime1",
            ReferenceKind = RptReferenceKind.Special,
            FieldName = "Print Time",
            TimeFormat = new RptTimeFormat { TwentyFourHour = true },
        };

        Assert.Equal("12/08/2026", RptPdfRenderer.SpecialValue(date, date.FieldName, new PlacedObject(date, 0, 0), options, null, null));
        Assert.Equal("14:05:09", RptPdfRenderer.SpecialValue(time, time.FieldName, new PlacedObject(time, 0, 0), options, null, null));
    }
}

internal static class RptDefinitionTestExtensions
{
    /// <summary>A copy of the definition with one sort.</summary>
    public static RptDefinition With(this RptDefinition definition, RptSortField sort) => new()
    {
        Groups = definition.Groups,
        PlainSummaries = definition.PlainSummaries,
        SortFields = [sort],
    };
}
