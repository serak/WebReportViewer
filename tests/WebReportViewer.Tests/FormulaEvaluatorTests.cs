using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class FormulaEvaluatorTests
{
    private static FormulaContext Context(
        DataTable? data = null,
        int row = 0,
        IReadOnlyList<int>? scope = null,
        RptDefinition? definition = null) =>
        new() { Data = data, Row = row, Scope = scope, Definition = definition };

    private static DataTable Table(string column, params object?[] values)
    {
        var table = new DataTable();
        table.Columns.Add(column, typeof(object));
        foreach (object? value in values)
        {
            table.Rows.Add(value ?? DBNull.Value);
        }

        return table;
    }

    [Fact]
    public void Evaluate_UsesArithmeticPrecedence()
    {
        Assert.Equal(7m, FormulaEvaluator.Evaluate("1 + 2 * 3", Context()));
        Assert.Equal(-3m, FormulaEvaluator.Evaluate("-(1 + 2)", Context()));
        Assert.Equal(2.5m, FormulaEvaluator.Evaluate("5 / 2", Context()));
    }

    [Fact]
    public void Evaluate_IfThenElse()
    {
        Assert.Equal("yes", FormulaEvaluator.Evaluate("if 2 > 1 then \"yes\" else \"no\"", Context()));
        Assert.Equal("no", FormulaEvaluator.Evaluate("if(2 < 1) then \"yes\" else \"no\"", Context()));
        // Without an else, a false condition gives the branch type's default, as in Crystal.
        Assert.Equal("", FormulaEvaluator.Evaluate("if 1 > 2 then \"yes\"", Context()));
    }

    [Fact]
    public void Evaluate_AndOrNotIn()
    {
        Assert.Equal("hit", FormulaEvaluator.Evaluate("if 3 in [1, 3, 5] and not false then \"hit\" else \"miss\"", Context()));
        Assert.Equal("miss", FormulaEvaluator.Evaluate("if 4 in [1, 3, 5] or 1 = 2 then \"hit\" else \"miss\"", Context()));
    }

    [Fact]
    public void Evaluate_StringFunctionsAndConcatenation()
    {
        Assert.Equal("ABC-23", FormulaEvaluator.Evaluate("Left(\"ABC123\", 3) & \"-\" & Right(\"ABC123\", 2)", Context()));
        Assert.Equal("BCD", FormulaEvaluator.Evaluate("Mid(\"ABCDE\", 2, 3)", Context()));
        Assert.Equal("abc", FormulaEvaluator.Evaluate("LowerCase(\"ABC\")", Context()));
    }

    [Fact]
    public void Evaluate_ReadsFieldsAndNulls()
    {
        DataTable data = Table("X", null, "set");
        Assert.Equal("null", FormulaEvaluator.Evaluate("if IsNull({Command.X}) then \"null\" else \"set\"", Context(data)));
        Assert.Equal("set", FormulaEvaluator.Evaluate("if IsNull({Command.X}) then \"null\" else \"set\"", Context(data, row: 1)));
    }

    [Fact]
    public void Evaluate_ResolvesOtherFormulas()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "double", Expression = "{Command.AMOUNT} * 2" },
                new RptFormula { Name = "quad", Expression = "{@double} * 2" },
            ],
        };
        DataTable data = Table("AMOUNT", 21);

        Assert.Equal(42m, FormulaEvaluator.Evaluate("{@double}", Context(data, definition: definition)));
        Assert.Equal(84m, FormulaEvaluator.Evaluate("{@quad}", Context(data, definition: definition)));
    }

    [Fact]
    public void Evaluate_IfWithoutElseGivesTheDefaultOfTheFieldsType()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "income", Expression = "if {Command.AMOUNT} > 0 then {Command.AMOUNT}" },
                new RptFormula { Name = "expense", Expression = "if {Command.AMOUNT} < 0 then {Command.AMOUNT}" },
                new RptFormula { Name = "net", Expression = "{@income} + {@expense}" },
                new RptFormula { Name = "name", Expression = "if {Command.AMOUNT} > 100 then {Command.NAME}" },
            ],
        };
        var data = new DataTable();
        data.Columns.Add("AMOUNT", typeof(object));
        data.Columns.Add("NAME", typeof(object));
        data.Rows.Add(-5m, "Ann");

        Assert.Equal(0m, FormulaEvaluator.Evaluate("{@income}", Context(data, definition: definition)));
        Assert.Equal(-5m, FormulaEvaluator.Evaluate("{@net}", Context(data, definition: definition)));
        Assert.Equal("", FormulaEvaluator.Evaluate("{@name}", Context(data, definition: definition)));
        Assert.Equal(0m, FormulaEvaluator.Evaluate("if {Command.AMOUNT} > 0 then {Command.AMOUNT} * 2", Context(data, definition: definition)));
        Assert.Equal("", FormulaEvaluator.Evaluate("if {Command.AMOUNT} > 0 then ToText({Command.AMOUNT})", Context(data, definition: definition)));
    }

    [Fact]
    public void Evaluate_StopsAtAReferenceCycle()
    {
        var definition = new RptDefinition
        {
            Formulas =
            [
                new RptFormula { Name = "a", Expression = "{@b}" },
                new RptFormula { Name = "b", Expression = "{@a}" },
            ],
        };

        Assert.Null(FormulaEvaluator.Evaluate("{@a}", Context(definition: definition)));
    }

    [Fact]
    public void Evaluate_AggregatesOverTheScope()
    {
        DataTable data = Table("AMOUNT", 5, 9, 3);
        FormulaContext context = Context(data, scope: [0, 2]);

        Assert.Equal(5m, FormulaEvaluator.Evaluate("maximum({Command.AMOUNT})", context));
        Assert.Equal(8m, FormulaEvaluator.Evaluate("sum({Command.AMOUNT})", context));
        Assert.Equal(3m, FormulaEvaluator.Evaluate("minimum({Command.AMOUNT})", context));
    }

    [Fact]
    public void Evaluate_SkipsComments()
    {
        Assert.Equal(2m, FormulaEvaluator.Evaluate("// a note\n1 + 1", Context()));
        Assert.Equal(1m, FormulaEvaluator.Evaluate("/* block */ 1", Context()));
    }

    [Fact]
    public void Evaluate_SelectCase()
    {
        DataTable data = Table("KIND", "B");
        const string expression = "select {Command.KIND} case \"A\": 1 case \"B\": 2 default: 3";

        Assert.Equal(2m, FormulaEvaluator.Evaluate(expression, Context(data)));
    }

    [Fact]
    public void Evaluate_DateFunctions()
    {
        Assert.Equal(2014, FormulaEvaluator.Evaluate("Year(DateValue(\"2014-11-24\"))", Context()));
        Assert.Equal(11, FormulaEvaluator.Evaluate("Month(DateValue(\"2014-11-24\"))", Context()));
    }

    [Fact]
    public void Evaluate_RejectsUnsupportedSyntax()
    {
        Assert.Throws<FormatException>(() => FormulaEvaluator.Evaluate("1 +", Context()));
        Assert.Throws<FormatException>(() => FormulaEvaluator.Evaluate("unknown({Command.X})", Context()));
    }

    [Fact]
    public void Evaluate_RunsStatementsWithLocalVariablesAndLoops()
    {
        const string formula = """
            Local NumberVar total := 0;
            Local NumberVar i;
            For i := 1 To 10 Step 2 Do (total := total + i);
            While total < 100 Do total := total * 2;
            total
            """;

        Assert.Equal(100m, FormulaEvaluator.Evaluate(formula, Context()));
        Assert.Equal("-", FormulaEvaluator.Evaluate("Local StringVar code := \"\"; If Length(code) = 0 Then \"-\" Else code;", Context()));
    }

    [Fact]
    public void Evaluate_KeepsGlobalVariablesAcrossEvaluationsOfOneRun()
    {
        var variables = new FormulaVariables();
        const string count = "WhilePrintingRecords; Global NumberVar seen; seen := seen + 1";

        FormulaEvaluator.Evaluate(count, new FormulaContext { Variables = variables });
        Assert.Equal(2m, FormulaEvaluator.Evaluate(count, new FormulaContext { Variables = variables }));
        Assert.Equal(2m, FormulaEvaluator.Evaluate("NumberVar seen; seen", new FormulaContext { Variables = variables }));
    }

    [Fact]
    public void Evaluate_OnlyTakesTheChosenBranch()
    {
        // The untaken branch calls an unknown function; evaluating it would fail.
        Assert.Equal(1m, FormulaEvaluator.Evaluate("if true then 1 else NoSuchFunction(2)", Context()));
    }

    [Fact]
    public void Evaluate_ReadsTheRightOperandEvenWhenTheLeftIsNull()
    {
        DataTable data = Table("X", null, null);
        Assert.Null(FormulaEvaluator.Evaluate("{Command.X} - {Command.X} * 2", Context(data)));
        Assert.Null(FormulaEvaluator.Evaluate("\r\n", Context()));
    }

    [Fact]
    public void Evaluate_SelectsByRangesAndLists()
    {
        DataTable data = Table("AMOUNT", 20000m);
        const string formula = """
            Select {Orders.Amount}
               Case 15000. To 1000000.: "Apply 7% discount."
               Case 1, 2, 3: "small"
               Default: "none"
            """;

        Assert.Equal("Apply 7% discount.", FormulaEvaluator.Evaluate(formula, Context(data)));
        Assert.Equal(true, FormulaEvaluator.Evaluate("5 in 1 to 10 and not (10 in 1 to_ 10)", Context()));
        Assert.Equal(true, FormulaEvaluator.Evaluate("\"Savings Plus\" like [\"Special*\", \"Savings*\"]", Context()));
        Assert.Equal(true, FormulaEvaluator.Evaluate("'Pink' in \"Hot Pink\"", Context()));
    }

    [Fact]
    public void Evaluate_FormatsAndConvertsLikeCrystal()
    {
        FormulaContext context = new() { Culture = System.Globalization.CultureInfo.InvariantCulture };

        Assert.Equal("1,234.50", FormulaEvaluator.Evaluate("ToText(1234.5)", context));
        Assert.Equal("1,235", FormulaEvaluator.Evaluate("ToText(1234.5, 0)", context));
        Assert.Equal("Page 3.00", FormulaEvaluator.Evaluate("\"Page \" & 3", context));
        Assert.Equal("2014, November 24", FormulaEvaluator.Evaluate("ToText(Date(2014, 11, 24), \"yyyy, MMMM dd\")", context));
        Assert.Equal("Active Outdoors", FormulaEvaluator.Evaluate("ProperCase(\"aCTIVE outdoors\")", context));
        Assert.Equal(30m, FormulaEvaluator.Evaluate("DateDiff(\"d\", Date(2014, 11, 1), Date(2014, 12, 1))", context));
        Assert.Equal(13m, FormulaEvaluator.Evaluate("Round(12.5) + Truncate(0.99) + 2 ^ 0 - 1", context));
        Assert.Equal(65280m, FormulaEvaluator.Evaluate("Color(0, 255, 0)", context));
    }

    [Fact]
    public void Evaluate_ReadsThePrintState()
    {
        DataTable data = Table("AMOUNT", 1, 2, 3);
        FormulaContext context = new() { Data = data, Row = 2, PageNumber = 4, PageCount = 9 };

        Assert.Equal(true, FormulaEvaluator.Evaluate("PageNumber = 4 and TotalPageCount = 9 and RecordNumber = 3 and OnLastRecord", context));
        Assert.Equal(2, FormulaEvaluator.Evaluate("Previous({Command.AMOUNT})", context));
        Assert.Equal(new DateTime(2014, 11, 24), FormulaEvaluator.Evaluate("maximum({Command.D})", new FormulaContext { Data = Table("D", new DateTime(2014, 1, 1), new DateTime(2014, 11, 24)) }));
    }

    [Fact]
    public void FormulaValue_FormatsTheResultForTheRenderer()
    {
        var definition = new RptDefinition
        {
            Formulas = [new RptFormula { Name = "double", Expression = "{Command.AMOUNT} * 2" }],
        };
        DataTable data = Table("AMOUNT", 21);
        var obj = new RptObject { Name = "double1", Kind = "field", FieldName = "double", ReferenceKind = RptReferenceKind.Formula };

        string? text = RptPdfRenderer.FormulaValue(obj, new PlacedObject(obj, 0, 0), definition, data);

        Assert.Equal("42.00", text);
    }
}
