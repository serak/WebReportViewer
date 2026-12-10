using System.Data;
using WebReportViewer.RptFormat;

namespace WebReportViewer.Tests;

public class RptFormatTests
{
    [Fact]
    public void Tslv_ReadsSeparateTagSchemaAndLength()
    {
        // n2 = 0x64: 1-byte length (bits 7-6 = 01), schema present (bit 5), separate tag (bit 2).
        // tag 0x0064, schema 0x0700, 2 data bytes (plaintext 00 01 XOR tag low byte 0x64).
        byte[] payload = [0x64, 0x00, 0x00, 0x64, 0x07, 0x00, 0x02, 0x64, 0x65];

        TslvRecord record = Assert.Single(Tslv.Read(payload));

        Assert.Equal(0x0064, record.Tag);
        Assert.Equal(0x0700, record.Schema);
        Assert.True(record.HasSchema);
        Assert.Equal([0x00, 0x01], record.Data);
        Assert.Equal(0, record.Offset);
    }

    [Fact]
    public void Tslv_ReadsPackedTagWithoutPayload()
    {
        // n2 = 0x01: no length field, no schema, packed tag high bits in n2[1:0]; n3 is the low byte.
        byte[] payload = [0x01, 0x5F, 0x01, 0x6D];

        IReadOnlyList<TslvRecord> records = Tslv.Read(payload);

        Assert.Equal(2, records.Count);
        Assert.Equal(0x015F, records[0].Tag);
        Assert.False(records[0].HasSchema);
        Assert.Empty(records[0].Data);
        Assert.Equal(0x016D, records[1].Tag);
    }

    [Fact]
    public void Tslv_ReadsTwoByteLength()
    {
        // n2 = 0x80: 2-byte length (bits 7-6 = 10), packed tag 0x0001, 3 data bytes XOR 0x01.
        byte[] payload = [0x80, 0x01, 0x00, 0x03, 0x11, 0x12, 0x13];

        TslvRecord record = Assert.Single(Tslv.Read(payload));

        Assert.Equal(0x0001, record.Tag);
        Assert.Equal([0x10, 0x13, 0x12], record.Data);
    }

    [Fact]
    public void Tslv_StopsAtTruncatedRecord()
    {
        // Declares 4 data bytes but only 2 follow.
        byte[] payload = [0x40, 0x02, 0x04, 0xAA, 0xBB];

        IReadOnlyList<TslvRecord> records = Tslv.Read(payload);

        TslvRecord record = Assert.Single(records);
        Assert.Equal(2, record.Data.Length);
    }

    [Fact]
    public void ContentsCodec_RejectsShortStreamsAndLeavesPlainStreamsAlone()
    {
        // The encrypted marker is present (bytes 10-11 XOR 0xFF = 00 01) but the stream is
        // shorter than its 34-byte header.
        byte[] tooShort = [0xFC, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x01, 0x00, 0x18, 0x00, 0xFF, 0xFE];
        Assert.True(ContentsCodec.IsEncrypted(tooShort));
        Assert.Throws<InvalidDataException>(() => ContentsCodec.Decode(tooShort));

        // Without the encrypted header the stream is returned unchanged.
        byte[] plain = [0x01, 0x02, 0x03];
        Assert.False(ContentsCodec.IsEncrypted(plain));
        Assert.Equal(plain, ContentsCodec.Decode(plain));
    }

    [Fact]
    public void Tslv_ReadTree_ParsesNestedRecords()
    {
        byte[] inner = Record(0x0040, 0x0701, [0x01, 0x02, 0x03]);
        byte[] middle = Record(0x0041, 0x0701, inner);
        byte[] payload = Record(0x0007, 0x0701, [.. middle, 0x00, 0x00, 0x00, 0x00]);

        TslvNode top = Assert.Single(Tslv.ReadTree(payload));
        TslvNode nested = Assert.Single(top.Children);
        TslvNode leaf = Assert.Single(nested.Children);

        Assert.Equal(0x0007, top.Record.Tag);
        Assert.Equal(0x0041, nested.Record.Tag);
        Assert.Equal(0x0040, leaf.Record.Tag);
        Assert.Equal([0x01, 0x02, 0x03], leaf.Record.Data);
    }

    [Fact]
    public void Tslv_ReadTree_DoesNotTreatScalarPayloadsAsRecords()
    {
        // Four zero bytes parse as two empty records, which carry no data: rejected.
        byte[] payload = Record(0x0007, 0x0701, [0x00, 0x00, 0x00, 0x00]);

        TslvNode top = Assert.Single(Tslv.ReadTree(payload));

        Assert.Empty(top.Children);
    }

    [Fact]
    public void RptDefinition_ReadsGroupsFromConditionRecords()
    {
        byte[] name = System.Text.Encoding.UTF8.GetBytes("Command.CATEGORY");
        var data = new List<byte>();
        int length = name.Length + 1; // including the null terminator
        data.AddRange([(byte)(length >> 24), (byte)(length >> 16), (byte)(length >> 8), (byte)length]);
        data.AddRange(name);
        data.Add(0);
        data.AddRange([0, 0, 0, 5, 1, 1]); // date interval, then sort twice: 1 = descending
        data.AddRange(System.Text.Encoding.ASCII.GetBytes("@Group #1 Order\0"));

        RptDefinition definition = RptDefinition.ReadPayload(Record(0x00E5, 0x0700, data.ToArray()));

        RptGroup group = Assert.Single(definition.Groups);
        Assert.Equal(0, group.Level);
        Assert.Equal("Command", group.TableName);
        Assert.Equal("CATEGORY", group.FieldName);
        Assert.Equal(RptGroupSortOrder.Descending, group.SortOrder);
    }

    [Fact]
    public void RptDefinition_IgnoresCrossTabAxisRecords()
    {
        // The same tag is used for cross-tab and chart axes, which do not name "@Group #".
        byte[] data = [0, 0, 0, 2, (byte)'A', 0, 0, 0, 0, 0, 0, 0];

        RptDefinition definition = RptDefinition.ReadPayload(Record(0x00E5, 0x0700, data));

        Assert.Empty(definition.Groups);
    }

    [Fact]
    public void RptDefinition_ReadsSummaries()
    {
        byte[] name = System.Text.Encoding.UTF8.GetBytes("totalDebit");
        byte[] nameData = [0, 0, 0, (byte)(name.Length + 1), .. name, 0];
        byte[] field = System.Text.Encoding.UTF8.GetBytes("Command.AMOUNTDEBIT");
        byte[] fieldData = [0, 0, 0, (byte)(field.Length + 1), .. field, 0];

        // 0x0080 → 0x007E → 0x0071 (name), then the aggregate code (int16 LE), N and the
        // summarized field as MUTF-8.
        byte[] inner = [.. Record(0x0071, 0x0700, nameData), 0x00, 0x00, 0x00, 0x00, .. fieldData];
        RptDefinition definition = RptDefinition.ReadPayload(Record(0x0080, 0x0700, Record(0x007E, 0x0700, inner)));

        RptSummary summary = Assert.Single(definition.Summaries);
        Assert.Equal("totalDebit", summary.Name);
        Assert.Equal(RptAggregate.Sum, summary.Function);
        Assert.Equal("Command", summary.TableName);
        Assert.Equal("AMOUNTDEBIT", summary.FieldName);
        // A named summary record is a running total ({#totalDebit}), whatever its flags.
        Assert.True(summary.IsRunning);
    }

    [Fact]
    public void SavedData_BatchIvIsLittleEndian()
    {
        // batch_size 1000, 16 items, item size 694, sequence 0; the last two bytes pad to 16.
        Assert.Equal(
            new byte[] { 0xE8, 0x03, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00, 0xB6, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 },
            SavedDataReader.BatchIv(1000, 16, 694, 0));
    }

    [Fact]
    public void RptDefinition_ReadsPictureObjectsAndTheirEmbedding()
    {
        byte[] core = [0, 0, 0, 100, 0, 0, 0, 200, 0, 0, 0, 0, .. System.Text.Encoding.ASCII.GetBytes("Picture1"), 0];
        byte[] payload =
        [
            .. Record(0x00AF, 0x0700, Record(0x00AE, 0x0700, Record(0x009E, 0x0700, core))),
            .. Record(0x00BE, 0x0700, [0x06, 0x18, 0x00, 0x78]),
            .. Record(0x00BD, 0x0700, [0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0]),
        ];

        RptDefinition definition = RptDefinition.ReadPayload(payload);

        RptObject picture = Assert.Single(definition.Objects);
        Assert.Equal("picture", picture.Kind);
        Assert.Equal("Picture1", picture.Name);
        Assert.Equal(100, picture.Width);
        Assert.Equal(200, picture.Height);
        Assert.Equal(1560, picture.Left);
        Assert.Equal(120, picture.Top);
        Assert.Equal(1, picture.EmbeddingIndex);
    }

    [Fact]
    public void RptDefinition_ReadsCanGrowAndGivesATextItsOwnFormat()
    {
        // Object format: visible, horizontal and vertical alignment, keep together, split, can grow.
        static byte[] Format(byte alignment, bool canGrow) =>
            [0x00, 0x01, alignment, 0x06, 0x00, 0x01, 0x00, 0x00, 0x00, (byte)(canGrow ? 1 : 0), 0x00, 0x00, 0x00, 0x01, 0x00, 0x00];

        byte[] payload =
        [
            .. Record(0x009F, 0x0700, [.. Record(0x009E, 0x0700, Core(200, 80, "Field1")), .. System.Text.Encoding.ASCII.GetBytes("Command.X"), 0]),
            .. Record(0x00BE, 0x0700, [0x01, 0x2C, 0x00, 0x64]),
            .. Record(0x00FD, 0x0700, Record(0x00FC, 0x0700, Format(3, canGrow: false))),
            // The text's records follow the field's; its format must not land on the field.
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Text1"))),
            .. Record(0x00BE, 0x0700, [0x01, 0x90, 0x01, 0xF4]),
            .. Record(0x00FD, 0x0700, Record(0x00FC, 0x0700, Format(1, canGrow: true))),
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Label")),
        ];

        RptDefinition definition = RptDefinition.ReadPayload(payload);

        RptObject field = Assert.Single(definition.Objects, o => o.Name == "Field1");
        Assert.False(field.CanGrow);
        Assert.Equal(RptAlignment.Right, field.Alignment);
        RptObject text = Assert.Single(definition.Objects, o => o.Name == "Text1");
        Assert.True(text.CanGrow);
    }

    [Fact]
    public void RptDefinition_ReadsLengthPrefixedNamesAndTheAreaKindFromItsBand()
    {
        // Older reports call their areas "Area1".."Area6" and carry a longer printable tag
        // after each name, which must not be taken for the name.
        static byte[] Named(byte[] prefix, string name) =>
            [.. prefix, 0, 0, 0, (byte)(name.Length + 1), .. System.Text.Encoding.ASCII.GetBytes(name), 0,
             0xFF, 0xFF, 0xFF, 0xFF, 0xF9, 0x51, 0x07, 0, 0, 0, 0, 0x0A, .. "QQQPQQQQQQ9R"u8, 0x07, 0];

        byte[] payload =
        [
            .. Record(0x008A, 0x0700, Named([0, 0, 0, 0, 0, 1], "Area2")),
            // A page-footer band wrapping the area's section: height 600.
            .. Record(0x0093, 0x0700, Record(0x008C, 0x0700, Named([0, 0, 0x02, 0x58, 0, 1, 0, 1], "Section2"))),
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Text7"))),
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Footer")),
        ];

        RptDefinition definition = RptDefinition.ReadPayload(payload);

        RptArea area = Assert.Single(definition.Areas);
        Assert.Equal("Area2", area.Name);
        Assert.Equal(RptAreaKind.PageFooter, area.Kind);
        RptSection section = Assert.Single(area.Sections);
        Assert.Equal("Section2", section.Name);
        Assert.Equal(600, section.Height);
        RptObject text = Assert.Single(definition.Objects);
        Assert.Equal("Text7", text.Name);
        Assert.Equal("Area2", text.Area);
    }

    [Theory]
    [InlineData("PageHeaderArea1", RptAreaKind.PageHeader)]
    [InlineData("DetailArea1", RptAreaKind.Detail)]
    [InlineData("Area1", RptAreaKind.ReportHeader)]
    [InlineData("Area5", RptAreaKind.PageFooter)]
    [InlineData("customerHeader", RptAreaKind.Unknown)]
    public void RptArea_TakesItsKindFromItsNameUntilABandSaysOtherwise(string name, RptAreaKind kind)
    {
        Assert.Equal(kind, new RptArea { Name = name }.Kind);
        Assert.Equal(RptAreaKind.GroupHeader, new RptArea { Name = name, Kind = RptAreaKind.GroupHeader }.Kind);
    }

    [Theory]
    [InlineData(4, 0, RptLineStyle.Dot, 0)]
    [InlineData(3, 0, RptLineStyle.Dash, 0)]
    [InlineData(1, 40, RptLineStyle.Single, 40)]
    public void RptDefinition_ReadsALinesStyleAndWidth(byte style, byte width, RptLineStyle expected, int expectedWidth)
    {
        // Border: left, right, top, bottom styles, three flags, two colours, width, fill, a word, shape.
        byte[] border = [0, 0, style, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, width, 1, 0, 0, 2, 0, 0, 0, 0];
        byte[] payload =
        [
            .. Record(0x00AA, 0x0700, Record(0x00A9, 0x0700, Record(0x009E, 0x0700, Core(1575, 0, "Line3")))),
            .. Record(0x00BE, 0x0700, [0x17, 0x70, 0x01, 0x68]),
            .. Record(0x00ED, 0x0700, Record(0x00EC, 0x0700, border)),
        ];

        RptObject line = Assert.Single(RptDefinition.ReadPayload(payload).Objects);

        Assert.Equal("line", line.Kind);
        Assert.Equal(RptBorderShape.Line, line.Border);
        Assert.Equal(expected, line.LineStyle);
        Assert.Equal(expectedWidth, line.LineWidth);
    }

    [Fact]
    public void RptDefinition_ReadsThePaperAndMargins()
    {
        byte[] payload =
        [
            // Report kind, an enum stored in its two-byte form, the style; then left, right, top, bottom.
            .. Record(0x0066, 0x0700, [0x00, 0x80, 0x04, 0x00, 0, 0, 0x02, 0xD0, 0, 0, 0x01, 0x68, 0x80, 0, 0, 0, 0, 0, 0x05, 0xA0, 0, 0, 0, 1]),
            .. Record(0x018E, 0x0700, [0, 0, 0x3D, 0xE0, 0, 0, 0x2F, 0xD0, 0, 0, 0, 1]), // 15840 x 12240
        ];

        RptPageSetup page = RptDefinition.ReadPayload(payload).PageSetup;

        Assert.Equal(new RptPageSetup(15840, 12240, MarginLeft: 720, MarginRight: 360, MarginTop: 360, MarginBottom: 1440), page);
    }

    [Fact]
    public void RptDefinition_DefaultsToLetterWithQuarterInchMargins()
    {
        Assert.Equal(RptPageSetup.Default, RptDefinition.ReadPayload([]).PageSetup);
        Assert.Equal(new RptPageSetup(12240, 15840, 360, 360, 360, 360), RptPageSetup.Default);
    }

    [Fact]
    public void RptDefinition_PairsTextCoresAndPositionsWithTheTextThatFollows()
    {
        byte[] payload =
        [
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Text1"))),
            .. Record(0x00BE, 0x0700, [0x00, 0x64, 0x00, 0xC8]), // left 100, top 200
            .. Record(0x00ED, 0x0700, Record(0x00EC, 0x0700, Border(2))),
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Label")),
            .. Record(0x0008, 0x0700, Font("Arial", 10, bold: true)),
            // A field keeps the position record that follows it.
            .. Record(0x009F, 0x0700, [.. Record(0x009E, 0x0700, Core(200, 80, "FIELD1")), .. System.Text.Encoding.ASCII.GetBytes("Command.X"), 0]),
            .. Record(0x00BE, 0x0700, [0x01, 0x2C, 0x00, 0x64]), // left 300, top 100
            // A trailing position is the next text's, and the last one before it wins.
            .. Record(0x00BE, 0x0700, [0x01, 0xF4, 0x03, 0x20]),
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Text2"))),
            .. Record(0x00BE, 0x0700, [0x01, 0x90, 0x01, 0xF4]), // left 400, top 500
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Value")),
        ];

        RptDefinition definition = RptDefinition.ReadPayload(payload);

        Assert.Equal(3, definition.Objects.Count);
        RptObject label = definition.Objects[0];
        Assert.Equal("Label", label.Text);
        Assert.Equal("Text1", label.Name);
        Assert.Equal(100, label.Left);
        Assert.Equal(200, label.Top);
        Assert.True(label.FontBold);
        Assert.False(label.FontItalic);
        Assert.Equal(RptBorderShape.Line, label.Border);

        RptObject field = definition.Objects[1];
        Assert.Equal("field", field.Kind);
        Assert.Equal(300, field.Left);
        Assert.Equal(100, field.Top);

        RptObject value = definition.Objects[2];
        Assert.Equal("Value", value.Text);
        Assert.Equal("Text2", value.Name);
        Assert.Equal(400, value.Left);
        Assert.Equal(500, value.Top);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void RptDefinition_ReadsFontWeightAndItalic(bool bold, bool italic)
    {
        byte[] payload =
        [
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Text1"))),
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Label")),
            .. Record(0x0008, 0x0700, Font("Cambria", 10, bold, italic)),
        ];

        RptObject text = Assert.Single(RptDefinition.ReadPayload(payload).Objects);
        Assert.Equal("Cambria", text.FontName);
        Assert.Equal(10, text.FontSize);
        Assert.Equal(bold, text.FontBold);
        Assert.Equal(italic, text.FontItalic);
    }

    [Theory]
    [InlineData(1, RptAlignment.Left)]
    [InlineData(2, RptAlignment.Center)]
    [InlineData(3, RptAlignment.Right)]
    [InlineData(4, RptAlignment.Justify)]
    [InlineData(0, RptAlignment.Default)]
    public void RptDefinition_ReadsTextAlignmentFromTheTextFormatRecord(byte code, RptAlignment expected)
    {
        // A text's alignment is byte 12 of the 0x00C0 record before its text record; its
        // object-properties record (0x00FC) holds no alignment, unlike a field's.
        byte[] format = new byte[23];
        format[12] = code;
        byte[] payload =
        [
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(1255, 221, "Text4"))),
            .. Record(0x00BE, 0x0700, [0x1E, 0x06, 0x02, 0x97]),
            .. Record(0x00FD, 0x0700, Record(0x00FC, 0x0700, [0x00, 0x01, 0x00, 0x06])),
            .. Record(0x00C0, 0x0700, format),
            .. Record(0x00C2, 0x0700, System.Text.Encoding.ASCII.GetBytes("Order Amount")),
        ];

        RptObject text = Assert.Single(RptDefinition.ReadPayload(payload).Objects);
        Assert.Equal(expected, text.Alignment);
    }

    [Fact]
    public void RptDefinition_ReadsLengthPrefixedTextWithoutTheLengthByte()
    {
        // The length prefix is a big-endian count including the terminator. 36 is '$', so
        // reading the longest ASCII run would glue the length byte onto the text.
        byte[] ascii = System.Text.Encoding.UTF8.GetBytes("Card Linking Report by Branch\0");
        byte[] english = [0, 0, 0, (byte)ascii.Length, .. ascii, 0, 0, 0];

        // Non-ASCII text has no ASCII run at all, so it needs the length prefix to decode.
        byte[] amharicText = System.Text.Encoding.UTF8.GetBytes("\u12E0\u12CB\u123D\0");
        byte[] amharic = [0, 0, 0, (byte)amharicText.Length, .. amharicText, 0, 0];

        RptDefinition definition = RptDefinition.ReadPayload(
            [.. Record(0x00C2, 0x0700, english), .. Record(0x00C2, 0x0700, amharic)]);

        Assert.Equal(2, definition.Objects.Count);
        Assert.Equal("Card Linking Report by Branch", definition.Objects[0].Text);
        Assert.Equal("\u12E0\u12CB\u123D", definition.Objects[1].Text);
    }

    [Fact]
    public void SavedData_MapsCompactedRecordsToColumns()
    {
        // In-memory record 100 bytes: "Hello" at 0, an int at 50, "World" at 54. On disk the
        // strings are compacted to 20-byte slots (40 bytes total), so offsets shift by 30.
        var record = new byte[40];
        System.Text.Encoding.Unicode.GetBytes("Hello\0").CopyTo(record, 0);
        BitConverter.GetBytes(1234).CopyTo(record, 20);
        System.Text.Encoding.Unicode.GetBytes("World\0").CopyTo(record, 24);

        var fields = new List<SavedField>
        {
            new("S1", 0),
            new("N", 50),
            new("S2", 54),
        };

        // Per string column: [?, bytes left after the next field, next field's disk offset].
        DataTable table = Assert.IsType<DataTable>(
            SavedDataReader.BuildTable([record], recordSize: 40, inMemoryRecordSize: 100, columns: [0, 50, 20, 0, 0, 40], fields));

        Assert.Equal(["S1", "N", "S2"], table.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
        DataRow row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal("Hello", row["S1"]);
        Assert.Equal(1234, row["N"]);
        Assert.Equal("World", row["S2"]);
    }

    [Fact]
    public void RptDefinition_ReadsParameterNamesAndIndices()
    {
        byte[] name = [0, 0, 0, 9, .. System.Text.Encoding.ASCII.GetBytes("dateFrom"), 0];
        byte[] prompt = [.. System.Text.Encoding.ASCII.GetBytes("Enter Date From:"), 0];
        byte[] data =
        [
            .. Record(0x0071, 0x0700, name),
            0x15, 0xC9, // global parameter index, big-endian u16
            0x00, 0x00, 0x00, // flags / padding
            (byte)prompt.Length, .. prompt,
        ];

        RptDefinition definition = RptDefinition.ReadPayload(Record(0x007A, 0x0701, data));

        RptParameter parameter = Assert.Single(definition.Parameters);
        Assert.Equal("dateFrom", parameter.Name);
        Assert.Equal(0x15C9, parameter.Index);
        Assert.Equal("Enter Date From:", parameter.Prompt);
        Assert.Null(parameter.Value);
    }

    [Fact]
    public void RptDefinition_ReadsParameterValues()
    {
        // Index 1, type 9 (date), one value: Julian day 2457327 (2015-11-01).
        byte[] date = [0, 0, 0, 1, 9, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, 0, 0x25, 0x7E, 0xEF];
        // Index 3, type 0x0B (string), one value: "1041".
        byte[] text = [0, 0, 0, 3, 0x0B, 0, 0, 0, 1, 0, 0, 0, 5, 0, 0, 0, 5, (byte)'1', (byte)'0', (byte)'4', (byte)'1'];

        Dictionary<int, object?> values = RptDefinition.ReadParameterValues([.. Record(0x0031, 0x0702, date), .. Record(0x0031, 0x0702, text)]);

        Assert.Equal(new DateTime(2015, 11, 1), values[1]);
        Assert.Equal("1041", values[3]);
    }

    [Fact]
    public void SavedData_DetectsStringColumnsWithoutABoundary()
    {
        // In-memory 60: "Hi" at 0 (compacted to 12 bytes on disk), an int at 40, then a
        // 16-byte string at 44 with no column-table entry of its own.
        var record = new byte[32];
        System.Text.Encoding.Unicode.GetBytes("Hi\0").CopyTo(record, 0);
        BitConverter.GetBytes(7).CopyTo(record, 12);
        System.Text.Encoding.Unicode.GetBytes("OK\0").CopyTo(record, 16);

        var fields = new List<SavedField>
        {
            new("S1", 0),
            new("N", 40),
            new("S3", 44),
        };

        DataTable table = Assert.IsType<DataTable>(
            SavedDataReader.BuildTable([record], recordSize: 32, inMemoryRecordSize: 60, columns: [0, 20, 12], fields));

        DataRow row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal("Hi", row["S1"]);
        Assert.Equal(7, row["N"]);
        Assert.Equal("OK", row["S3"]);
    }

    [Fact]
    public void SavedData_ReadsTheSingleByteRecordsOfOlderReports()
    {
        // A record of Dormant-Accounts-Branch1010: in memory 134 bytes, 89 on disk. Byte 0
        // is the null bitmap; strings are Windows-1252, a one-letter flag fills a 3-byte slot.
        var record = new byte[89];
        record[0] = 0x7F;
        System.Text.Encoding.Latin1.GetBytes("01320032248600").CopyTo(record, 1);
        System.Text.Encoding.Latin1.GetBytes("Savings").CopyTo(record, 17);
        BitConverter.GetBytes(5000.0).CopyTo(record, 26);
        BitConverter.GetBytes(2457829).CopyTo(record, 35);
        record[40] = (byte)'Y';
        System.Text.Encoding.Latin1.GetBytes("00001010").CopyTo(record, 43);
        byte[] name = [.. "IBRAHIM KEDIR "u8, 0xC9, .. "NDRIS "u8, 0x93, (byte)'A', 0x94];
        name.CopyTo(record, 53);
        var fields = new List<SavedField>
        {
            new("ACCOUNTID", 1),
            new("PRODUCTID", 23),
            new("BOOKEDBALANCE", 41),
            new("DATEOFDORMANCY", 50),
            new("DORMANTSTATUS", 55),
            new("BRANCHSORTCODE", 58),
            new("SHORTNAME", 68),
        };

        DataTable table = Assert.IsType<DataTable>(SavedDataReader.BuildTable(
            [record], recordSize: 89, inMemoryRecordSize: 134,
            columns: [22, 112, 16, 34, 94, 25, 114, 5, 89], fields, wideText: false));

        DataRow row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal("01320032248600", row["ACCOUNTID"]);
        Assert.Equal("Savings", row["PRODUCTID"]);
        Assert.Equal(50.0, row["BOOKEDBALANCE"]);
        Assert.Equal(new DateTime(2017, 3, 17), row["DATEOFDORMANCY"]);
        Assert.Equal("Y", row["DORMANTSTATUS"]);
        Assert.Equal("00001010", row["BRANCHSORTCODE"]);
        Assert.Equal("IBRAHIM KEDIR ÉNDRIS “A”", row["SHORTNAME"]);
    }

    [Fact]
    public void SavedData_TakesAPlainZlibBatchAsIsAndLeavesOthersToDecryption()
    {
        byte[] records = new byte[40];
        records[0] = 0x7F;
        using var buffer = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(records);
        }

        byte[] plain = buffer.ToArray();
        Assert.Equal(records, SavedDataReader.InflatePlain(plain, recordBytes: 40));

        // Too few bytes for the batch's records, or not zlib at all (an encrypted batch).
        Assert.Null(SavedDataReader.InflatePlain(plain, recordBytes: 41));
        Assert.Null(SavedDataReader.InflatePlain([0x5E, 0x8D, 0x7D, 0x0B, 0xA0], recordBytes: 1));
    }

    [Fact]
    public void RptDefinition_ReadsSectionSuppressionAndEachObjectsSection()
    {
        static byte[] Section(string name, int height) =>
            [0, 0, (byte)(height >> 8), (byte)height, 0, 0, 0, 0, 0, 0, 0, (byte)(name.Length + 1), .. System.Text.Encoding.ASCII.GetBytes(name), 0];

        // A section's format record follows a 0x009D header: its values are an obfuscated
        // 0x00FE record, and the fourth 16-bit value is 0 when the section is suppressed.
        // More data follows that record, as in real files.
        static byte[] Format(bool suppressed) =>
            [.. Record(0x009D, 0x0700, [0x64, 0x07]),
             .. Record(0x00FF, 0x0700, [.. Record(0x00FE, 0x0700, [2, 0, 1, 0, 1, 0, suppressed ? (byte)0 : (byte)1, 0, 1, 0]), 0, 0, 0, 1, 0, 0, 0xFF, 0xFF])];

        byte[] payload =
        [
            .. Record(0x008A, 0x0700, [0, 0, 0, 0, 0, 1, 0, 0, 0, 12, .. "DetailArea1"u8, 0]),
            .. Record(0x0095, 0x0700, Record(0x008C, 0x0700, Section("DetailSection1", 300))),
            .. Format(suppressed: true),
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Hidden"))),
            .. Record(0x00C2, 0x0700, "Hidden"u8.ToArray()),
            .. Record(0x0095, 0x0700, Record(0x008C, 0x0700, Section("DetailSection2", 200))),
            .. Format(suppressed: false),
            .. Record(0x00A5, 0x0700, Record(0x009E, 0x0700, Core(100, 50, "Shown"))),
            .. Record(0x00C2, 0x0700, "Shown"u8.ToArray()),
        ];

        RptDefinition definition = RptDefinition.ReadPayload(payload);

        RptArea area = Assert.Single(definition.Areas);
        Assert.Equal([true, false], area.Sections.Select(s => s.Suppressed));
        Assert.Equal([0, 1], definition.Objects.Select(o => o.Section));
    }

    [Fact]
    public void SavedData_ReadsScaledDoublesAndJulianDates()
    {
        // An 8-byte numeric slot is a little-endian double scaled by 100 (1,500.00 -> 150000.0),
        // while a date-named 4-byte value in the Julian day range is a date.
        var record = new byte[16];
        BitConverter.GetBytes(150000.0).CopyTo(record, 0);
        BitConverter.GetBytes(2457327).CopyTo(record, 8);
        var fields = new List<SavedField>
        {
            new("AMOUNT", 0),
            new("DATEOFSTATUS", 8),
        };

        DataTable table = Assert.IsType<DataTable>(
            SavedDataReader.BuildTable([record], recordSize: 16, inMemoryRecordSize: 16, columns: [], fields));

        DataRow row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal(1500.0, row["AMOUNT"]);
        Assert.Equal(new DateTime(2015, 11, 1), row["DATEOFSTATUS"]);
    }

    /// <summary>A font record: prefix, name, charset, size, italic flag, weight and twips.</summary>
    private static byte[] Font(string name, byte size, bool bold = false, bool italic = false)
    {
        int weight = bold ? 700 : 400;
        var data = new List<byte> { 0, 0, 0, 4 };
        data.AddRange(System.Text.Encoding.ASCII.GetBytes(name));
        data.Add(0);
        data.AddRange([0x10, 0x02, 0x01, 0x00]);
        data.Add(size);
        data.Add(0);
        data.Add(italic ? (byte)1 : (byte)0);
        data.AddRange([0, 0, 0, 0]);
        data.AddRange([(byte)(weight >> 8), (byte)weight]);
        int twips = size * 20;
        data.AddRange([(byte)(twips >> 24), (byte)(twips >> 16), (byte)(twips >> 8), (byte)twips]);
        return data.ToArray();
    }

    /// <summary>An object border payload: byte 25 is the shape type (1 box, 2 line).</summary>
    private static byte[] Border(byte shape)
    {
        var data = new byte[30];
        data[25] = shape;
        return data;
    }

    /// <summary>The payload of an object core: width, height, eight zeros, then the length-prefixed name.</summary>
    private static byte[] Core(int width, int height, string name) =>
    [
        (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
        (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)(name.Length + 1),
        .. System.Text.Encoding.ASCII.GetBytes(name), 0,
    ];

    [Fact]
    public void SavedData_CatalogKeepsDatabaseFieldsAndMarksMemos()
    {
        // A field header (0x41): the descriptor (0x40), a u16, then the field's record offset.
        // The descriptor holds the name, the pool code (0 for a database field), the field's
        // index and the marker, 0xFFFF for a memo. A summary's name can hold a dot too.
        static byte[] Field(string name, byte pool, int index, int marker, int offset)
        {
            byte[] text = [.. System.Text.Encoding.UTF8.GetBytes(name), 0];
            byte[] descriptor =
            [
                0, 0, 0, (byte)text.Length, .. text,
                pool, (byte)(index >> 8), (byte)index, (byte)(marker >> 8), (byte)marker, 0, 0,
            ];
            return Record(0x41, 0x0701, [.. Record(0x40, 0x0701, descriptor), 0, 0, (byte)(offset >> 8), (byte)offset, 0, 0]);
        }

        byte[] payload =
        [
            .. Field("Customer.Customer Name", 0, 0, 0xFFFF, 1),
            .. Field("Orders.Order Amount", 0, 1, 0, 5),
            .. Field("Sum of Orders.Order Amount", 2, 0, 0x000F, 0),
            .. Field("Print Date", 3, 0, 0, 0),
        ];

        List<SavedField> fields = Assert.IsType<List<SavedField>>(SavedDataReader.ReadCatalog(Tslv.ReadTree(payload).ToList()));

        Assert.Equal(
            [new SavedField("Customer Name", 1, 0, Memo: true), new SavedField("Order Amount", 5, 1, Memo: false)],
            fields);
    }

    [Fact]
    public void SavedData_FillsMemoFieldsFromTheirValuesNotTheRecordSlot()
    {
        // Byte 0 is the null bitmap; the memo field's slot holds only a reference.
        var first = new byte[9];
        first[0] = 0b11;
        BitConverter.GetBytes(7).CopyTo(first, 1);
        BitConverter.GetBytes(0x5330).CopyTo(first, 5);
        var second = new byte[9];
        second[0] = 0b11;
        BitConverter.GetBytes(8).CopyTo(second, 1);
        var fields = new List<SavedField> { new("id", 1, 0), new("name", 5, 1, Memo: true) };
        IReadOnlyList<IReadOnlyDictionary<int, string>> memos =
        [
            new Dictionary<int, string>(),
            new Dictionary<int, string> { [1] = "Afghanistan" },
            new Dictionary<int, string>(),
        ];

        DataTable table = Assert.IsType<DataTable>(SavedDataReader.BuildTable(
            [first, second], recordSize: 9, inMemoryRecordSize: 9, columns: [], fields, memoValues: memos, firstRow: 1));

        Assert.Equal(7, table.Rows[0]["id"]);
        Assert.Equal("Afghanistan", table.Rows[0]["name"]);
        Assert.Equal(DBNull.Value, table.Rows[1]["name"]);
    }

    [Fact]
    public void SavedData_ReadsNullsFromTheRecordBitmap()
    {
        // Bit i of the leading bitmap is set when the i-th field has a value.
        var present = new byte[13];
        present[0] = 0b11;
        BitConverter.GetBytes(7).CopyTo(present, 1);
        BitConverter.GetBytes(250.0 * 100).CopyTo(present, 5);
        var rateless = new byte[13];
        rateless[0] = 0b01;
        BitConverter.GetBytes(8).CopyTo(rateless, 1);
        var fields = new List<SavedField> { new("id", 1, 0), new("rate", 5, 1) };

        DataTable table = Assert.IsType<DataTable>(SavedDataReader.BuildTable(
            [present, rateless], recordSize: 13, inMemoryRecordSize: 17, columns: [], fields));

        Assert.Equal(250.0, table.Rows[0]["rate"]);
        Assert.Equal(8, table.Rows[1]["id"]);
        Assert.Equal(DBNull.Value, table.Rows[1]["rate"]);
    }

    [Fact]
    public void RptDefinition_ReadsAFormulaWhoseTextOutweighsItsNameRecord()
    {
        // A formula base (0x0076) is its name record (0x0071), a dependency count, the
        // dependencies (each followed by three bytes) and the text. A long text trails the
        // name record by more than a nested record list may, so the base is not split.
        static byte[] Lp(string text) => [0, 0, 0, (byte)(text.Length + 1), .. System.Text.Encoding.UTF8.GetBytes(text), 0];
        string text = "if {Command.CLEAREDBALANCE} <= 100000 then \"Amount <=100,000\" else \"Amount above 100,000\"";
        byte[] formulaBase = [.. Record(0x0071, 0x0701, Lp("bRange")), 0, 1, .. Lp("Command.CLEAREDBALANCE"), 0, 0, 0, .. Lp(text)];
        byte[] payload = Record(0x0077, 0x0701, Record(0x0076, 0x0701, formulaBase));

        RptFormula formula = Assert.Single(RptDefinition.ReadPayload(payload).Formulas);

        Assert.Equal("bRange", formula.Name);
        Assert.Equal(text, formula.Expression);
    }

    /// <summary>Builds one TSLV record with a 4-byte length and a schema, XORed like the format does.</summary>
    private static byte[] Record(int tag, int schema, byte[] data)
    {
        var bytes = new List<byte>
        {
            (byte)(0xE8 | ((tag >> 8) & 0x03)), // 4-byte length, schema, simple XOR, packed tag
            (byte)(tag & 0xFF),
            (byte)(schema >> 8),
            (byte)schema,
            (byte)(data.Length >> 24),
            (byte)(data.Length >> 16),
            (byte)(data.Length >> 8),
            (byte)data.Length,
        };
        bytes.AddRange(data.Select(b => (byte)(b ^ (tag & 0xFF))));
        return bytes.ToArray();
    }
}
