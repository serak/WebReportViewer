using System.Data;
using System.Globalization;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptDateFormatTests
{
    private static readonly DateTime Morning = new(2001, 1, 9, 9, 15, 0);

    /// <summary>A length-prefixed string as the format records hold it: BE32 length with the NUL.</summary>
    private static byte[] Lp(string text)
    {
        byte[] bytes = [.. System.Text.Encoding.ASCII.GetBytes(text), 0];
        return [0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes];
    }

    [Fact]
    public void ReadDate_DecodesTheElementsAndSeparators()
    {
        // Day-month-year, long year, long month name, leading-zero day, no weekday, custom.
        byte[] data = [1, 1, 3, 1, 2, 2, 0, 0, .. Lp("<"), .. Lp(" "), .. Lp(", "), .. Lp(">"), .. Lp(" "), 0];

        RptDateFormat format = Assert.IsType<RptDateFormat>(RptDateFormatter.ReadDate(data));

        Assert.Equal(RptDateOrder.DayMonthYear, format.Order);
        Assert.Equal(RptMonthFormat.Long, format.Month);
        Assert.Equal(RptDateSystemDefault.Custom, format.SystemDefault);
        Assert.Equal("<09 January, 2001>", RptDateFormatter.FormatDate(Morning, format, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void FormatDate_UsesTheHostsShortDateForTheWindowsDefault()
    {
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
        culture.DateTimeFormat.ShortDatePattern = "yyyy-MM-dd";
        var format = new RptDateFormat { SystemDefault = RptDateSystemDefault.WindowsShortDate };

        Assert.Equal("2001-01-09", RptDateFormatter.FormatDate(Morning, format, culture));
    }

    [Fact]
    public void FormatTime_PadsAnHourWithoutItsZeroAndPutsTheDesignatorWhereTheFormatSays()
    {
        var before = new RptTimeFormat { Am = "fore-noon", Pm = "after-noon", AmPmBefore = true, Second = RptTimeElement.None };

        Assert.Equal("fore-noon 9:15", RptDateFormatter.FormatTime(Morning, before, CultureInfo.InvariantCulture));
        Assert.Equal("fore-noon11:45", RptDateFormatter.FormatTime(Morning.AddHours(2).AddMinutes(30), before, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void FormatTime_JoinsHourAndSecondWithTheHourSeparatorWhenTheMinuteIsHidden()
    {
        var format = new RptTimeFormat { TwentyFourHour = true, Minute = RptTimeElement.None, MinuteSecondSeparator = "" };

        Assert.Equal("14:22", RptDateFormatter.FormatTime(new DateTime(2001, 1, 9, 14, 30, 22), format, CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Format_PrintsOnlyTheDateOfAFieldWithoutTimes()
    {
        var date = new RptDateFormat { SystemDefault = RptDateSystemDefault.Custom, Order = RptDateOrder.YearMonthDay, Month = RptMonthFormat.LeadingZero, Day = RptDayFormat.LeadingZero, FirstSeparator = "-", SecondSeparator = "-" };
        var time = new RptTimeFormat { TwentyFourHour = true };
        var both = new RptDateTimeFormat();
        DateTime midnight = Morning.Date;

        Assert.Equal("2001-01-09", RptDateFormatter.Format(midnight, date, time, both, CultureInfo.InvariantCulture));
        Assert.Equal("2001-01-09  9:15:00", RptDateFormatter.Format(Morning, date, time, both, CultureInfo.InvariantCulture));
        Assert.Equal("2001-01-09  0:00:00", RptDateFormatter.Format(midnight, date, time, both, CultureInfo.InvariantCulture, hasTime: true));
        Assert.Equal("2001-01-09", RptDateFormatter.Format(Morning, date, time, both, CultureInfo.InvariantCulture, hasTime: false));
    }

    [Fact]
    public void SavedData_ReadsADateTimeSlotAsJulianDayAndSeconds()
    {
        var record = new byte[13];
        record[0] = 0x7F;
        BitConverter.GetBytes(2461113).CopyTo(record, 1);
        BitConverter.GetBytes(33300).CopyTo(record, 5);
        var fields = new List<SavedField> { new("EVENT_TIME", 1) };

        DataTable table = Assert.IsType<DataTable>(SavedDataReader.BuildTable(
            [record], recordSize: 13, inMemoryRecordSize: 13, columns: [], fields, wideText: false));

        Assert.Equal(new DateTime(2026, 3, 14, 9, 15, 0), Assert.Single(table.Rows.Cast<DataRow>())["EVENT_TIME"]);
    }
}
