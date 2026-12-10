using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>The order of a custom date's elements.</summary>
public enum RptDateOrder
{
    /// <summary>Year, month, day (2024/03/05).</summary>
    YearMonthDay = 0,

    /// <summary>Day, month, year (05/03/2024).</summary>
    DayMonthYear = 1,

    /// <summary>Month, day, year (03/05/2024).</summary>
    MonthDayYear = 2,
}

/// <summary>How a date shows its year.</summary>
public enum RptYearFormat
{
    /// <summary>Two digits (24).</summary>
    Short = 0,

    /// <summary>Four digits (2024).</summary>
    Long = 1,

    /// <summary>Not shown.</summary>
    None = 2,
}

/// <summary>How a date shows its month.</summary>
public enum RptMonthFormat
{
    /// <summary>A number without a leading zero (3).</summary>
    Numeric = 0,

    /// <summary>A number with a leading zero (03).</summary>
    LeadingZero = 1,

    /// <summary>The abbreviated name (Mar).</summary>
    Short = 2,

    /// <summary>The full name (March).</summary>
    Long = 3,

    /// <summary>Not shown.</summary>
    None = 4,
}

/// <summary>How a date shows its day of the month.</summary>
public enum RptDayFormat
{
    /// <summary>A number without a leading zero (5).</summary>
    Numeric = 0,

    /// <summary>A number with a leading zero (05).</summary>
    LeadingZero = 1,

    /// <summary>Not shown.</summary>
    None = 2,
}

/// <summary>How a date shows the day of the week.</summary>
public enum RptDayOfWeekFormat
{
    /// <summary>The abbreviated name (Tue).</summary>
    Short = 0,

    /// <summary>The full name (Tuesday).</summary>
    Long = 1,

    /// <summary>Not shown.</summary>
    None = 2,
}

/// <summary>Whether a date follows the host's Windows date pattern or its own elements.</summary>
public enum RptDateSystemDefault
{
    /// <summary>The host's Windows long-date pattern.</summary>
    WindowsLongDate = 0,

    /// <summary>The host's Windows short-date pattern.</summary>
    WindowsShortDate = 1,

    /// <summary>The format's own order, elements and separators.</summary>
    Custom = 2,
}

/// <summary>Which parts of a date-time show, and in which order.</summary>
public enum RptDateTimeOrder
{
    /// <summary>The date, the separator, then the time.</summary>
    DateThenTime = 0,

    /// <summary>The time, the separator, then the date.</summary>
    TimeThenDate = 1,

    /// <summary>Only the date.</summary>
    DateOnly = 2,

    /// <summary>Only the time.</summary>
    TimeOnly = 3,
}

/// <summary>How a time shows one of its hour, minute or second elements.</summary>
public enum RptTimeElement
{
    /// <summary>Two digits, with a leading zero (09).</summary>
    LeadingZero = 0,

    /// <summary>Without a leading zero (9).</summary>
    Numeric = 1,

    /// <summary>Not shown.</summary>
    None = 2,
}

/// <summary>A field's date format (record 0x00F2).</summary>
public sealed record RptDateFormat
{
    /// <summary>The order of the day, month and year.</summary>
    public RptDateOrder Order { get; init; } = RptDateOrder.MonthDayYear;

    /// <summary>How the year shows.</summary>
    public RptYearFormat Year { get; init; } = RptYearFormat.Long;

    /// <summary>How the month shows.</summary>
    public RptMonthFormat Month { get; init; } = RptMonthFormat.Numeric;

    /// <summary>How the day of the month shows.</summary>
    public RptDayFormat Day { get; init; } = RptDayFormat.Numeric;

    /// <summary>How the day of the week shows.</summary>
    public RptDayOfWeekFormat DayOfWeek { get; init; } = RptDayOfWeekFormat.None;

    /// <summary>Whether the host's Windows pattern replaces the elements above.</summary>
    public RptDateSystemDefault SystemDefault { get; init; } = RptDateSystemDefault.WindowsShortDate;

    /// <summary>Text before the date.</summary>
    public string Prefix { get; init; } = "";

    /// <summary>Text between the first and second elements.</summary>
    public string FirstSeparator { get; init; } = "/";

    /// <summary>Text between the second and third elements.</summary>
    public string SecondSeparator { get; init; } = "/";

    /// <summary>Text after the date.</summary>
    public string Suffix { get; init; } = "";

    /// <summary>Text between the day of the week and the date.</summary>
    public string DayOfWeekSeparator { get; init; } = " ";

    /// <summary>True when the day of the week follows the date rather than leading it.</summary>
    public bool DayOfWeekTrailing { get; init; }
}

/// <summary>A field's time format (record 0x00F6).</summary>
public sealed record RptTimeFormat
{
    /// <summary>True for hours 0-23 without a designator, false for 1-12 with AM/PM.</summary>
    public bool TwentyFourHour { get; init; }

    /// <summary>True when the AM/PM designator leads the time.</summary>
    public bool AmPmBefore { get; init; }

    /// <summary>How the hour shows.</summary>
    public RptTimeElement Hour { get; init; } = RptTimeElement.Numeric;

    /// <summary>How the minute shows.</summary>
    public RptTimeElement Minute { get; init; } = RptTimeElement.LeadingZero;

    /// <summary>How the second shows.</summary>
    public RptTimeElement Second { get; init; } = RptTimeElement.LeadingZero;

    /// <summary>The morning designator, as stored (it carries any space before it).</summary>
    public string Am { get; init; } = "AM";

    /// <summary>The afternoon designator, as stored.</summary>
    public string Pm { get; init; } = "PM";

    /// <summary>Text between the hour and the minute.</summary>
    public string HourMinuteSeparator { get; init; } = ":";

    /// <summary>Text between the minute and the second.</summary>
    public string MinuteSecondSeparator { get; init; } = ":";
}

/// <summary>A field's date-time format (record 0x00F4): which parts show, and what goes between.</summary>
public sealed record RptDateTimeFormat
{
    /// <summary>Which parts show, and in which order.</summary>
    public RptDateTimeOrder Order { get; init; } = RptDateTimeOrder.DateThenTime;

    /// <summary>Text between the date and the time.</summary>
    public string Separator { get; init; } = " ";
}

/// <summary>
/// Reads a field's typed date and time formats and applies them. The records are sequences of
/// narrowing integers (one byte below 0x80, two bytes otherwise) and length-prefixed strings
/// (a big-endian 32-bit byte count that includes the NUL; 0 is the null string), as
/// docs/format/02-records.md describes.
/// </summary>
public static class RptDateFormatter
{
    /// <summary>
    /// Decodes a 0x00F2 date format: order, year, month, day, day of week, system default, era
    /// and calendar, then the prefix, first, second, suffix and day-of-week separators, then
    /// the day-of-week position.
    /// </summary>
    public static RptDateFormat? ReadDate(byte[]? data)
    {
        if (data is null)
        {
            return null;
        }

        var reader = new Reader(data);
        int order = reader.Narrowing(), year = reader.Narrowing(), month = reader.Narrowing(), day = reader.Narrowing();
        int dayOfWeek = reader.Narrowing(), systemDefault = reader.Narrowing();
        if (!reader.Ok)
        {
            return null;
        }

        reader.Narrowing(); // era
        reader.Narrowing(); // calendar
        string prefix = reader.String(), first = reader.String(), second = reader.String();
        string suffix = reader.String(), dayOfWeekSeparator = reader.String();
        int position = reader.Narrowing();
        return new RptDateFormat
        {
            Order = Enum.IsDefined((RptDateOrder)order) ? (RptDateOrder)order : RptDateOrder.MonthDayYear,
            Year = Enum.IsDefined((RptYearFormat)year) ? (RptYearFormat)year : RptYearFormat.Long,
            Month = Enum.IsDefined((RptMonthFormat)month) ? (RptMonthFormat)month : RptMonthFormat.Numeric,
            Day = Enum.IsDefined((RptDayFormat)day) ? (RptDayFormat)day : RptDayFormat.Numeric,
            DayOfWeek = Enum.IsDefined((RptDayOfWeekFormat)dayOfWeek) ? (RptDayOfWeekFormat)dayOfWeek : RptDayOfWeekFormat.None,
            SystemDefault = Enum.IsDefined((RptDateSystemDefault)systemDefault) ? (RptDateSystemDefault)systemDefault : RptDateSystemDefault.WindowsShortDate,
            Prefix = prefix,
            FirstSeparator = first,
            SecondSeparator = second,
            Suffix = suffix,
            DayOfWeekSeparator = dayOfWeekSeparator,
            DayOfWeekTrailing = reader.Ok && position == 1,
        };
    }

    /// <summary>
    /// Decodes a 0x00F6 time format: clock base, AM/PM placement, hour, minute and second, then
    /// the AM and PM designators and the hour-minute and minute-second separators.
    /// </summary>
    public static RptTimeFormat? ReadTime(byte[]? data)
    {
        if (data is null)
        {
            return null;
        }

        var reader = new Reader(data);
        int timeBase = reader.Narrowing(), amPm = reader.Narrowing();
        int hour = reader.Narrowing(), minute = reader.Narrowing(), second = reader.Narrowing();
        if (!reader.Ok)
        {
            return null;
        }

        string am = reader.String(), pm = reader.String(), hourMinute = reader.String(), minuteSecond = reader.String();
        return new RptTimeFormat
        {
            TwentyFourHour = timeBase == 1,
            AmPmBefore = amPm == 0,
            Hour = Element(hour),
            Minute = Element(minute),
            Second = Element(second),
            Am = am,
            Pm = pm,
            HourMinuteSeparator = hourMinute,
            MinuteSecondSeparator = minuteSecond,
        };

        static RptTimeElement Element(int code) => code switch
        {
            0 => RptTimeElement.LeadingZero,
            1 => RptTimeElement.Numeric,
            _ => RptTimeElement.None,
        };
    }

    /// <summary>Decodes a 0x00F4 date-time format: the order, then the separator between the parts.</summary>
    public static RptDateTimeFormat? ReadDateTime(byte[]? data)
    {
        if (data is null)
        {
            return null;
        }

        var reader = new Reader(data);
        int order = reader.Narrowing();
        if (!reader.Ok)
        {
            return null;
        }

        string separator = reader.String();
        return new RptDateTimeFormat
        {
            Order = Enum.IsDefined((RptDateTimeOrder)order) ? (RptDateTimeOrder)order : RptDateTimeOrder.DateThenTime,
            Separator = separator,
        };
    }

    /// <summary>
    /// Formats a date or date-time value the way a field with these formats prints it. Plain
    /// date fields carry a date-time order that shows both parts too, and the file does not
    /// say which a field is: <paramref name="hasTime"/> says whether the field's values carry
    /// a time of day (false prints the date only); null decides by this value alone.
    /// </summary>
    public static string Format(DateTime value, RptDateFormat? date, RptTimeFormat? time, RptDateTimeFormat? dateTime, CultureInfo culture, bool? hasTime = null)
    {
        RptDateTimeOrder order = dateTime?.Order ?? RptDateTimeOrder.DateThenTime;
        bool dateField = hasTime == false || (hasTime is null && value.TimeOfDay == TimeSpan.Zero);
        if (order is RptDateTimeOrder.DateThenTime or RptDateTimeOrder.TimeThenDate && dateField)
        {
            order = RptDateTimeOrder.DateOnly;
        }

        string separator = dateTime?.Separator ?? " ";
        return order switch
        {
            RptDateTimeOrder.DateOnly => FormatDate(value, date, culture),
            RptDateTimeOrder.TimeOnly => FormatTime(value, time, culture),
            RptDateTimeOrder.TimeThenDate => FormatTime(value, time, culture) + separator + FormatDate(value, date, culture),
            _ => FormatDate(value, date, culture) + separator + FormatTime(value, time, culture),
        };
    }

    /// <summary>The date part, by the host's Windows pattern or the format's own elements.</summary>
    public static string FormatDate(DateTime value, RptDateFormat? format, CultureInfo culture)
    {
        format ??= new RptDateFormat();
        if (format.SystemDefault != RptDateSystemDefault.Custom)
        {
            string pattern = format.SystemDefault == RptDateSystemDefault.WindowsLongDate
                ? culture.DateTimeFormat.LongDatePattern
                : culture.DateTimeFormat.ShortDatePattern;
            return value.ToString(pattern, culture);
        }

        DateTimeFormatInfo names = culture.DateTimeFormat;
        string? year = format.Year switch
        {
            RptYearFormat.Short => (value.Year % 100).ToString("00", CultureInfo.InvariantCulture),
            RptYearFormat.Long => value.Year.ToString("0000", CultureInfo.InvariantCulture),
            _ => null,
        };
        string? month = format.Month switch
        {
            RptMonthFormat.Numeric => value.Month.ToString(CultureInfo.InvariantCulture),
            RptMonthFormat.LeadingZero => value.Month.ToString("00", CultureInfo.InvariantCulture),
            RptMonthFormat.Short => names.GetAbbreviatedMonthName(value.Month),
            RptMonthFormat.Long => names.GetMonthName(value.Month),
            _ => null,
        };
        string? day = format.Day switch
        {
            RptDayFormat.Numeric => value.Day.ToString(CultureInfo.InvariantCulture),
            RptDayFormat.LeadingZero => value.Day.ToString("00", CultureInfo.InvariantCulture),
            _ => null,
        };

        string?[] elements = format.Order switch
        {
            RptDateOrder.YearMonthDay => [year, month, day],
            RptDateOrder.DayMonthYear => [day, month, year],
            _ => [month, day, year],
        };

        // Each separator sits between the element before it and the one after; a hidden
        // element takes the separator that follows it away.
        var text = new StringBuilder(format.Prefix);
        string[] separators = [format.FirstSeparator, format.SecondSeparator];
        bool any = false;
        for (int i = 0; i < elements.Length; i++)
        {
            if (elements[i] is null)
            {
                continue;
            }

            if (any)
            {
                text.Append(separators[Math.Min(i, separators.Length) - 1]);
            }

            text.Append(elements[i]);
            any = true;
        }

        text.Append(format.Suffix);
        string? weekday = format.DayOfWeek switch
        {
            RptDayOfWeekFormat.Short => names.GetAbbreviatedDayName(value.DayOfWeek),
            RptDayOfWeekFormat.Long => names.GetDayName(value.DayOfWeek),
            _ => null,
        };
        if (weekday is null)
        {
            return text.ToString();
        }

        return format.DayOfWeekTrailing
            ? text + format.DayOfWeekSeparator + weekday
            : weekday + format.DayOfWeekSeparator + text;
    }

    /// <summary>The time part, by the format's own elements, or the host's long time pattern.</summary>
    public static string FormatTime(DateTime value, RptTimeFormat? format, CultureInfo culture)
    {
        if (format is null)
        {
            return value.ToString(culture.DateTimeFormat.LongTimePattern, culture);
        }

        int hour = format.TwentyFourHour ? value.Hour : (value.Hour % 12 == 0 ? 12 : value.Hour % 12);
        var text = new StringBuilder();
        void Element(RptTimeElement style, int number, string separator, bool isHour = false)
        {
            if (style == RptTimeElement.None)
            {
                return;
            }

            if (text.Length > 0)
            {
                text.Append(separator);
            }

            string digits = number.ToString(style == RptTimeElement.LeadingZero ? "00" : "0", CultureInfo.InvariantCulture);

            // An hour without its leading zero keeps the width with a space (" 9:15").
            text.Append(isHour && style == RptTimeElement.Numeric ? digits.PadLeft(2) : digits);
        }

        // With the minute hidden, the hour-minute separator joins the hour and second.
        Element(format.Hour, hour, "", isHour: true);
        Element(format.Minute, value.Minute, format.HourMinuteSeparator);
        Element(format.Second, value.Second,
            format.Minute == RptTimeElement.None ? format.HourMinuteSeparator : format.MinuteSecondSeparator);
        if (format.TwentyFourHour)
        {
            return text.ToString();
        }

        string designator = value.Hour < 12 ? format.Am : format.Pm;
        return format.AmPmBefore ? designator + text : text + designator;
    }

    /// <summary>Reads narrowing integers and length-prefixed strings in turn.</summary>
    private ref struct Reader(byte[] data)
    {
        private int _at;

        /// <summary>False once a read ran past the end of the record.</summary>
        public bool Ok { get; private set; } = true;

        public int Narrowing()
        {
            if (_at >= data.Length)
            {
                Ok = false;
                return 0;
            }

            byte first = data[_at];
            if ((first & 0x80) == 0)
            {
                _at++;
                return first;
            }

            if (_at + 1 >= data.Length)
            {
                Ok = false;
                return 0;
            }

            int value = ((first & 0x7F) << 8) | data[_at + 1];
            _at += 2;
            return value;
        }

        public string String()
        {
            if (_at + 4 > data.Length)
            {
                Ok = false;
                return "";
            }

            int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(_at));
            _at += 4;
            if (length <= 0)
            {
                return "";
            }

            if (_at + length > data.Length)
            {
                Ok = false;
                return "";
            }

            string text = Encoding.UTF8.GetString(data, _at, length - 1);
            _at += length;
            return text;
        }
    }
}
