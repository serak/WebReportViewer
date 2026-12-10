using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>The type of value a field holds, with Crystal's FieldValueType codes.</summary>
public enum RptValueType
{
    /// <summary>A signed byte.</summary>
    Int8s = 0,
    /// <summary>An unsigned byte.</summary>
    Int8u = 1,
    /// <summary>A signed 16-bit integer.</summary>
    Int16s = 2,
    /// <summary>An unsigned 16-bit integer.</summary>
    Int16u = 3,
    /// <summary>A signed 32-bit integer.</summary>
    Int32s = 4,
    /// <summary>An unsigned 32-bit integer.</summary>
    Int32u = 5,
    /// <summary>A number other than currency.</summary>
    Number = 6,
    /// <summary>A currency amount.</summary>
    Currency = 7,
    /// <summary>True or false.</summary>
    Boolean = 8,
    /// <summary>A date.</summary>
    Date = 9,
    /// <summary>A time of day.</summary>
    Time = 10,
    /// <summary>Text.</summary>
    String = 11,
    /// <summary>A memo read on demand.</summary>
    TransientMemo = 12,
    /// <summary>A memo stored with the data.</summary>
    PersistentMemo = 13,
    /// <summary>Binary data.</summary>
    Blob = 14,
    /// <summary>A date and time.</summary>
    DateTime = 15,
}

/// <summary>How a negative number shows its sign.</summary>
public enum RptNegativeFormat
{
    /// <summary>No sign at all.</summary>
    NotNegative = 0,

    /// <summary>-123.00</summary>
    LeadingMinus = 1,

    /// <summary>123.00-</summary>
    TrailingMinus = 2,

    /// <summary>(123.00)</summary>
    Bracketed = 3,
}

/// <summary>Whether a number shows its currency symbol, and how.</summary>
public enum RptCurrencySymbolFormat
{
    /// <summary>No currency symbol.</summary>
    NoSymbol = 0,

    /// <summary>At the left edge of the field, apart from the number.</summary>
    Fixed = 1,

    /// <summary>Next to the number.</summary>
    Floating = 2,
}

/// <summary>Where the currency symbol goes, relative to the number and its negative sign.</summary>
public enum RptCurrencyPosition
{
    /// <summary>-$1.00 or ($1.00)</summary>
    LeadingInside = 0,

    /// <summary>$-1.00 or $(1.00)</summary>
    LeadingOutside = 1,

    /// <summary>-1.00$ or (1.00$)</summary>
    TrailingInside = 2,

    /// <summary>1.00-$ or (1.00)$</summary>
    TrailingOutside = 3,
}

/// <summary>
/// A field's number format (record 0x00F8, wrapped in 0x00F9). Each field object stores two:
/// the first is used when the field holds currency, the second for any other number.
/// </summary>
public sealed record RptNumberFormat
{
    /// <summary>Whether a zero prints nothing.</summary>
    public bool SuppressIfZero { get; init; }

    /// <summary>How a negative number shows its sign.</summary>
    public RptNegativeFormat Negative { get; init; } = RptNegativeFormat.LeadingMinus;

    /// <summary>Whether thousands are separated.</summary>
    public bool ThousandsSeparator { get; init; } = true;

    /// <summary>Whether a number below one keeps its "0" before the decimal symbol.</summary>
    public bool LeadingZero { get; init; } = true;

    /// <summary>How many decimals print.</summary>
    public int DecimalPlaces { get; init; } = 2;

    /// <summary>The digit rounded to: decimals = 11 − value (9 is hundredths, 11 units); 0 rounds nothing.</summary>
    public int Rounding { get; init; } = 9;

    /// <summary>Whether and how the currency symbol shows.</summary>
    public RptCurrencySymbolFormat SymbolFormat { get; init; }

    /// <summary>Whether the currency symbol prints only on a field's first value on each page.</summary>
    public bool OneSymbolPerPage { get; init; }

    /// <summary>Where the currency symbol goes.</summary>
    public RptCurrencyPosition SymbolPosition { get; init; }

    /// <summary>The thousands separator.</summary>
    public string ThousandsSymbol { get; init; } = ",";

    /// <summary>The decimal symbol.</summary>
    public string DecimalSymbol { get; init; } = ".";

    /// <summary>The currency symbol.</summary>
    public string CurrencySymbol { get; init; } = "$";

    /// <summary>
    /// Reads the record: the suppress-if-zero word, the negative format, the thousands and
    /// leading-zero words, the decimal places (big-endian u16), the rounding, the symbol
    /// format, the one-symbol-per-page word and the symbol position, then the thousands,
    /// decimal and currency symbols as length-prefixed strings. Null when it is too short.
    /// </summary>
    public static RptNumberFormat? Read(byte[]? data)
    {
        if (data is null || data.Length < 14 + 12)
        {
            return null;
        }

        int at = 14;
        string? thousands = String(data, ref at), point = String(data, ref at), currency = String(data, ref at);
        if (thousands is null || point is null || currency is null)
        {
            return null;
        }

        return new RptNumberFormat
        {
            SuppressIfZero = data[1] != 0,
            Negative = data[2] <= 3 ? (RptNegativeFormat)data[2] : RptNegativeFormat.LeadingMinus,
            ThousandsSeparator = data[4] != 0,
            LeadingZero = data[6] != 0,
            DecimalPlaces = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(7)), (ushort)20),
            Rounding = data[9],
            SymbolFormat = data[10] <= 2 ? (RptCurrencySymbolFormat)data[10] : RptCurrencySymbolFormat.NoSymbol,
            OneSymbolPerPage = data[12] != 0,
            SymbolPosition = data[13] <= 3 ? (RptCurrencyPosition)data[13] : RptCurrencyPosition.LeadingInside,
            ThousandsSymbol = thousands,
            DecimalSymbol = point,
            CurrencySymbol = currency,
        };
    }

    private static string? String(byte[] data, ref int at)
    {
        if (at + 4 > data.Length)
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(at));
        if (length < 0 || at + 4 + length > data.Length)
        {
            return null;
        }

        string text = length > 1 ? Encoding.UTF8.GetString(data, at + 4, length - 1) : "";
        at += 4 + length;
        return text;
    }

    /// <summary>Formats a number the way the field prints it: "$1,234.50", "(12.00)", "7.5%".</summary>
    public string Format(decimal value)
    {
        if (Rounding != 0)
        {
            value = RoundTo(value, 11 - Rounding);
        }

        if (SuppressIfZero && value == 0)
        {
            return "";
        }

        decimal shown = RoundTo(Math.Abs(value), DecimalPlaces);
        bool negative = value < 0 && shown != 0 && Negative != RptNegativeFormat.NotNegative;

        string digits = shown.ToString("F" + DecimalPlaces.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        int dot = digits.IndexOf('.');
        string whole = dot >= 0 ? digits[..dot] : digits;
        string fraction = dot >= 0 ? digits[(dot + 1)..] : "";
        if (ThousandsSeparator && whole.Length > 3)
        {
            var grouped = new StringBuilder();
            for (int i = 0; i < whole.Length; i++)
            {
                if (i > 0 && (whole.Length - i) % 3 == 0)
                {
                    grouped.Append(ThousandsSymbol);
                }

                grouped.Append(whole[i]);
            }

            whole = grouped.ToString();
        }

        if (!LeadingZero && whole == "0" && fraction.Length > 0)
        {
            whole = "";
        }

        string number = fraction.Length > 0 ? whole + DecimalSymbol + fraction : whole;
        string symbol = SymbolFormat == RptCurrencySymbolFormat.NoSymbol ? "" : CurrencySymbol;

        string Signed(string text) => !negative ? text : Negative switch
        {
            RptNegativeFormat.TrailingMinus => text + "-",
            RptNegativeFormat.Bracketed => "(" + text + ")",
            _ => "-" + text,
        };

        return SymbolPosition switch
        {
            RptCurrencyPosition.LeadingOutside => symbol + Signed(number),
            RptCurrencyPosition.TrailingInside => Signed(number + symbol),
            RptCurrencyPosition.TrailingOutside => Signed(number) + symbol,
            _ => Signed(symbol + number),
        };
    }

    /// <summary>Rounds half away from zero to a number of decimals, or to tens, hundreds... when negative.</summary>
    private static decimal RoundTo(decimal value, int decimals)
    {
        if (decimals >= 0)
        {
            return Math.Round(value, Math.Min(decimals, 28), MidpointRounding.AwayFromZero);
        }

        decimal scale = 1;
        for (int i = 0; i < -decimals && i < 28; i++)
        {
            scale *= 10;
        }

        return Math.Round(value / scale, MidpointRounding.AwayFromZero) * scale;
    }
}
