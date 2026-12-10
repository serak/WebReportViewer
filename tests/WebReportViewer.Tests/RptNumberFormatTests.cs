using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptNumberFormatTests
{
    /// <summary>A length-prefixed string as the format records hold it: BE32 length with the NUL.</summary>
    private static byte[] Lp(string text)
    {
        byte[] bytes = [.. System.Text.Encoding.ASCII.GetBytes(text), 0];
        return [0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    /// <summary>A 0x00F8 record as Crystal writes it, with the settings this test cares about.</summary>
    private static byte[] Record(int negative, bool thousands, int decimals, int rounding, int symbol, bool onePerPage, int position, string currency = "$") =>
    [
        0, 0, (byte)negative, 0, (byte)(thousands ? 1 : 0), 0, 1, 0, (byte)decimals, (byte)rounding, (byte)symbol,
        0, (byte)(onePerPage ? 1 : 0), (byte)position,
        .. Lp(","), .. Lp("."), .. Lp(currency), 0, 0, 0, 0, 0, 0, .. Lp("<Default Format>"),
    ];

    [Fact]
    public void Read_DecodesCrystalsDefaultCurrencyFormat()
    {
        RptNumberFormat format = Assert.IsType<RptNumberFormat>(RptNumberFormat.Read(Record(3, true, 2, 9, 2, false, 1)));

        Assert.Equal(RptNegativeFormat.Bracketed, format.Negative);
        Assert.Equal(RptCurrencySymbolFormat.Floating, format.SymbolFormat);
        Assert.Equal(RptCurrencyPosition.LeadingOutside, format.SymbolPosition);
        Assert.Equal("$1,234.50", format.Format(1234.5m));
        Assert.Equal("$(14.50)", format.Format(-14.5m));
    }

    [Fact]
    public void Format_RoundsSignsAndPlacesTheSymbol()
    {
        Assert.Equal("1234.50-", RptNumberFormat.Read(Record(2, false, 2, 9, 0, false, 0))!.Format(-1234.5m));
        Assert.Equal("12.50%", RptNumberFormat.Read(Record(1, true, 2, 9, 2, false, 3, "%"))!.Format(12.5m));
        Assert.Equal("-$3", RptNumberFormat.Read(Record(1, true, 0, 11, 2, false, 0))!.Format(-2.5m));
        Assert.Equal("1,240.00", RptNumberFormat.Read(Record(1, true, 2, 12, 0, false, 0))!.Format(1235m));
        // A value that rounds to zero loses its sign.
        Assert.Equal("0.00", RptNumberFormat.Read(Record(1, true, 2, 9, 0, false, 0))!.Format(-0.001m));
    }

    [Fact]
    public void Format_DropsTheLeadingZeroAndSuppressesZeroWhenAsked()
    {
        var format = new RptNumberFormat { LeadingZero = false, SuppressIfZero = true };

        Assert.Equal(".50", format.Format(0.5m));
        Assert.Equal("", format.Format(0m));
    }

    [Fact]
    public void FormatFor_UsesTheCurrencyFormatForCurrencyAndNoDecimalsForIntegers()
    {
        var currency = new RptNumberFormat { SymbolFormat = RptCurrencySymbolFormat.Floating, Negative = RptNegativeFormat.Bracketed };
        // Stored with two decimals, as Crystal sometimes does for an integer running total.
        var number = new RptNumberFormat();

        var amount = new RptObject { Name = "Amount1", ValueType = RptValueType.Currency, CurrencyFormat = currency, NumberFormat = number };
        var count = new RptObject { Name = "Count1", ValueType = RptValueType.Int32s, CurrencyFormat = currency, NumberFormat = number };

        Assert.Equal("($14.50)", RptPdfRenderer.FormatFor(amount, -14.5m));
        Assert.Equal("1,500", RptPdfRenderer.FormatFor(count, 1500));
        Assert.Equal("text", RptPdfRenderer.FormatFor(amount, "text"));
        Assert.Equal("2.50", RptPdfRenderer.FormatFor(count with { ValueType = RptValueType.Number }, 2.5m));
    }
}
