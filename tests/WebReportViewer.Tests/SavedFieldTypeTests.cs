using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class SavedFieldTypeTests
{
    private static RptObject Field(string name, RptValueType type) => new()
    {
        Name = name + "1",
        Kind = "field",
        ReferenceKind = RptReferenceKind.Database,
        TableName = "T",
        FieldName = name,
        ValueType = type,
    };

    [Fact]
    public void ApplyFieldTypes_TurnsOneLetterTextBackIntoLetters()
    {
        var table = new DataTable();
        table.Columns.Add("CODE", typeof(string));
        table.Columns.Add("FLAG", typeof(object));
        table.Columns.Add("COUNT", typeof(object));
        table.Rows.Add("ABW", 78, 78);
        table.Rows.Add("AFG", 89, 5);
        table.Rows.Add("AGO", 0, 7);
        table.Rows.Add("AIA", DBNull.Value, 7);
        var definition = new RptDefinition { Objects = [Field("FLAG", RptValueType.String), Field("COUNT", RptValueType.Number)] };

        SavedDataReader.ApplyFieldTypes(table, definition);

        Assert.Equal(["CODE", "FLAG", "COUNT"], table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        Assert.Equal(typeof(string), table.Columns["FLAG"]!.DataType);
        Assert.Equal(["N", "Y", ""], table.Rows.Cast<DataRow>().Take(3).Select(r => (string)r["FLAG"]));
        Assert.True(table.Rows[3].IsNull("FLAG"));
        Assert.Equal(78, table.Rows[0]["COUNT"]); // a number field stays a number
    }

    [Fact]
    public void ApplyFieldTypes_LeavesRealNumbersAlone()
    {
        var table = new DataTable();
        table.Columns.Add("FLAG", typeof(object));
        table.Rows.Add(78);
        table.Rows.Add(1_000_000);
        var definition = new RptDefinition { Objects = [Field("FLAG", RptValueType.String)] };

        SavedDataReader.ApplyFieldTypes(table, definition);

        Assert.Equal(typeof(object), table.Columns["FLAG"]!.DataType);
    }

    [Fact]
    public void ApplyFieldTypes_DropsTheTimeFromDateFields()
    {
        var table = new DataTable();
        DataColumn when = table.Columns.Add("DATEOFDORMANCY", typeof(object));
        when.ExtendedProperties["rpt.hasTime"] = true;
        table.Rows.Add(new DateTime(2018, 2, 1, 0, 0, 5));
        table.Rows.Add(DBNull.Value);
        var definition = new RptDefinition { Objects = [Field("DATEOFDORMANCY", RptValueType.Date)] };

        SavedDataReader.ApplyFieldTypes(table, definition);

        Assert.Equal(new DateTime(2018, 2, 1), table.Rows[0]["DATEOFDORMANCY"]);
        Assert.True(table.Rows[1].IsNull("DATEOFDORMANCY"));
        Assert.False(when.ExtendedProperties.ContainsKey("rpt.hasTime"));
    }
}
