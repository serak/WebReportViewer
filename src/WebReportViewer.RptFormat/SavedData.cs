using System.Buffers.Binary;
using System.Data;
using System.Runtime.CompilerServices;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>One record-index batch: its records and the column table that maps them.</summary>
public sealed class RptSavedBatch
{
    /// <summary>The width of one record in this batch, as stored on disk.</summary>
    public int RecordSize { get; init; }

    /// <summary>Bytes of batch header before the first record.</summary>
    public int HeaderLength { get; init; }

    /// <summary>
    /// The column table: three big-endian values per inline string column. The second is the
    /// bytes left after the following field, the third that field's on-disk offset; the first
    /// is not identified.
    /// </summary>
    public IReadOnlyList<uint> Columns { get; init; } = [];

    /// <summary>The records, in stored order.</summary>
    public IReadOnlyList<byte[]> Records { get; init; } = [];

    /// <summary>
    /// True when the batch's strings are UTF-16LE. Older reports store their batches as plain,
    /// unencrypted zlib with single-byte (Windows-1252) strings; this is false for those.
    /// </summary>
    public bool WideText { get; init; } = true;
}

/// <summary>The saved (cached) records a report file carries, decoded from SavedRecordsStream.</summary>
public sealed class RptSavedRecords
{
    /// <summary>How many records were decoded, across all batches.</summary>
    public int RecordCount => Batches.Sum(b => b.Records.Count);

    /// <summary>The width of one record in memory, as the report definition lays it out.</summary>
    public int InMemoryRecordSize { get; init; }

    /// <summary>The record-index batches, in stored order. Their record widths may differ.</summary>
    public IReadOnlyList<RptSavedBatch> Batches { get; init; } = [];

    /// <summary>
    /// The variable-length (memo) values of each record, in record order, keyed by the field's
    /// catalog index; empty when the report stores none. A value missing from a record's map
    /// is null.
    /// </summary>
    public IReadOnlyList<IReadOnlyDictionary<int, string>> MemoValues { get; init; } = [];
}

/// <summary>
/// A database field stored in the saved records: its column name, in-memory offset, catalog
/// index and whether it is a memo (its value lives in MemoValuesStream, not the record).
/// </summary>
internal readonly record struct SavedField(string Name, int Offset, int Index = -1, bool Memo = false);

/// <summary>
/// Reads the rows a report saved with its data. Each batch in SavedRecordsStream is
/// zlib-compressed and encrypted with the Contents key and a CFB IV built from the batch
/// metadata, not from a stream header:
/// <c>[batch_size u32 LE | item_count u32 LE | item_size u32 LE | seq u16 LE]</c>.
/// </summary>
/// <remarks>
/// docs/format/09-saved-data.md describes the layout, first published by rpt-rs. The batch directory is the 0x002D record of DataSourceManager, whose nested
/// 0x006D records describe each batch. Measured on the corpus: the IV's item size is the
/// in-memory record width from 0x002D offset 0, while the records themselves are the
/// on-disk width from 0x006D offset 4.
/// </remarks>
public static class SavedDataReader
{
    // The record-index batch class uses a fixed batch size.
    private const uint RecordIndexBatchSize = 1000;

    // A memo-descriptor batch holds as many 12-byte-celled records as fit this budget.
    private const int MemoDescriptorBudget = 10_224;

    // Values in this range are Julian day numbers, the way Crystal stores dates.
    private const int MinJulianDay = 1_721_000;
    private const int MaxJulianDay = 2_600_000;

    /// <summary>Reads the saved records of a report, or null when it has none.</summary>
    public static RptSavedRecords? Read(string reportPath)
    {
        using CompoundFile file = CompoundFile.Open(reportPath);
        return Read(file);
    }

    /// <summary>Reads the saved records from an open report file, or null when it has none.</summary>
    internal static RptSavedRecords? Read(CompoundFile file)
    {
        if (Open(file) is not { } source)
        {
            return null;
        }

        List<RptSavedBatch> batches = source.Batches().ToList();
        if (batches.Count == 0)
        {
            return null;
        }

        return new RptSavedRecords
        {
            InMemoryRecordSize = source.InMemoryRecordSize,
            Batches = batches,
            MemoValues = source.MemoValues(batches[0].WideText),
        };
    }

    /// <summary>
    /// The saved records of an open report file, ready to decode a batch at a time, or null
    /// when it has none. A batch decoded and used can be let go before the next: a report of
    /// ten million rows does not fit in memory as records and rows at once.
    /// </summary>
    private static SavedSource? Open(CompoundFile file)
    {
        CompoundFileEntry? managerEntry = file.Find("DataSourceManager");
        CompoundFileEntry? savedEntry = file.Find("SavedRecordsStream");
        if (managerEntry is null || savedEntry is null)
        {
            return null;
        }

        byte[] manager = ContentsCodec.Decode(file.ReadStream(managerEntry));
        TslvRecord[] directory = Tslv.Read(manager).Where(r => r.Tag == RptDefinition.Tags.SavedRecordsInfo).ToArray();
        if (directory.Length == 0 || directory[0].Data.Length < 90)
        {
            return null;
        }

        byte[] info = directory[0].Data;
        int inMemoryItemSize = InMemoryRecordSize(directory[0].Schema, info);
        int batchCount = BinaryPrimitives.ReadUInt16BigEndian(info.AsSpan(88));
        byte[] saved = file.ReadStream(savedEntry);

        // SavedRecordsStream holds the record-index batches, then (when the report has memo
        // fields) one descriptor batch per memo heap; the heaps follow with a record width of 0.
        IReadOnlyList<TslvRecord> entries = ReadBatches(info, batchCount, saved.Length);
        List<TslvRecord> heaps = entries.Skip(batchCount)
            .Where(e => e.Data.Length >= 16 && BinaryPrimitives.ReadUInt32BigEndian(e.Data.AsSpan(4)) == 0)
            .ToList();
        List<TslvRecord> descriptors = heaps.Count > 0 && heaps.Count < batchCount
            ? entries.Skip(batchCount - heaps.Count).Take(heaps.Count).ToList()
            : [];
        // A descriptor record is one 12-byte cell per memo field.
        if (descriptors.Any(d => d.Data.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(d.Data.AsSpan(4)) is var size && (size == 0 || size % 12 != 0)))
        {
            descriptors = [];
        }

        return new SavedSource(file, saved, inMemoryItemSize, entries.Take(batchCount - descriptors.Count).ToList(), descriptors, heaps);
    }

    private sealed class SavedSource(
        CompoundFile file,
        byte[] saved,
        int inMemoryItemSize,
        IReadOnlyList<TslvRecord> batchEntries,
        List<TslvRecord> descriptors,
        List<TslvRecord> heaps)
    {
        public int InMemoryRecordSize => inMemoryItemSize;

        public IReadOnlyList<IReadOnlyDictionary<int, string>> MemoValues(bool wideText) =>
            descriptors.Count > 0 ? ReadMemoValues(file, saved, descriptors, heaps, wideText) : [];

        public IEnumerable<RptSavedBatch> Batches()
        {
            int sequence = 0;
            foreach (TslvRecord batch in batchEntries)
            {
                if (batch.Data.Length < 16)
                {
                    break;
                }

                int itemCount = (int)BinaryPrimitives.ReadUInt32BigEndian(batch.Data);
                int itemSize = (int)BinaryPrimitives.ReadUInt32BigEndian(batch.Data.AsSpan(4));
                int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(batch.Data.AsSpan(8));
                int length = (int)BinaryPrimitives.ReadUInt32BigEndian(batch.Data.AsSpan(12));
                if (itemCount < 0 || itemSize <= 0 || offset < 0 || length <= 0 || offset + length > saved.Length)
                {
                    throw new InvalidDataException($"Saved batch {sequence} lies outside the SavedRecordsStream.");
                }

                var columns = new List<uint>();
                if (batch.Data.Length >= 18)
                {
                    int columnCount = BinaryPrimitives.ReadUInt16BigEndian(batch.Data.AsSpan(16));
                    for (int i = 0; i < columnCount && 18 + i * 4 + 4 <= batch.Data.Length; i++)
                    {
                        columns.Add(BinaryPrimitives.ReadUInt32BigEndian(batch.Data.AsSpan(18 + i * 4)));
                    }
                }

                byte[]? inflated = InflatePlain(saved.AsSpan(offset, length), itemCount * itemSize);
                bool wideText = inflated is null;
                try
                {
                    if (inflated is null)
                    {
                        byte[] iv = BatchIv(RecordIndexBatchSize, itemCount, inMemoryItemSize, (ushort)sequence);
                        byte[] plain = CrystalAes.DecryptCfb128(ContentsCodec.AesKey, iv, saved.AsSpan(offset, length));
                        inflated = ContentsCodec.InflateZlib(plain);
                    }
                }
                catch (InvalidDataException)
                {
                    // One batch that will not decrypt or inflate must not lose the others
                    // (some reports mix record layouts); the sequence still advances.
                    sequence++;
                    continue;
                }

                int headerLength = inflated.Length - itemCount * itemSize;
                if (headerLength < 0)
                {
                    sequence++;
                    continue;
                }

                var records = new List<byte[]>(itemCount);
                for (int i = 0; i < itemCount; i++)
                {
                    records.Add(inflated.AsSpan(headerLength + i * itemSize, itemSize).ToArray());
                }

                yield return new RptSavedBatch
                {
                    RecordSize = itemSize,
                    HeaderLength = headerLength,
                    Columns = columns,
                    Records = records,
                    WideText = wideText,
                };
                sequence++;
            }
        }
    }

    /// <summary>
    /// The memo values of every record. Each descriptor batch holds one record per saved row,
    /// whose 12-byte cells are <c>[u16 field index | u16 | u32 heap offset | u32 byte length]</c>
    /// (little-endian); the offset points at a heap entry's 32-bit length, the value follows it.
    /// The k-th heap in MemoValuesStream belongs to the k-th descriptor batch. Empty when any
    /// batch will not decode: a lost batch would shift every later row.
    /// </summary>
    private static IReadOnlyList<IReadOnlyDictionary<int, string>> ReadMemoValues(
        CompoundFile file, byte[] saved, List<TslvRecord> descriptors, List<TslvRecord> heaps, bool wideText)
    {
        CompoundFileEntry? memoEntry = file.Find("MemoValuesStream");
        if (memoEntry is null)
        {
            return [];
        }

        byte[] memo = file.ReadStream(memoEntry);
        var rows = new List<IReadOnlyDictionary<int, string>>();
        for (int k = 0; k < descriptors.Count; k++)
        {
            (int count, int size, int offset, int length) = Entry(descriptors[k].Data);
            (_, _, int heapOffset, int heapLength) = Entry(heaps[k].Data);
            int memoColumns = size / 12;

            // A descriptor batch's IV is that of any batch, its batch size the budget's share;
            // every heap's is the same, built from the memo column count.
            byte[]? cells = DecodeBatch(saved, offset, length, count * size,
                BatchIv((uint)(MemoDescriptorBudget / size), count, size, (ushort)k));
            byte[]? heap = DecodeBatch(memo, heapOffset, heapLength, 0,
                BatchIv((uint)memoColumns, memoColumns * 12, 12, 0));
            int header = cells is null ? -1 : cells.Length - count * size;
            if (cells is null || heap is null || header < 0)
            {
                return [];
            }

            for (int r = 0; r < count; r++)
            {
                var values = new Dictionary<int, string>();
                for (int c = 0; c < memoColumns; c++)
                {
                    ReadOnlySpan<byte> cell = cells.AsSpan(header + r * size + c * 12, 12);
                    int field = BinaryPrimitives.ReadUInt16LittleEndian(cell);
                    long at = BinaryPrimitives.ReadUInt32LittleEndian(cell[4..]) + 4L;
                    long bytes = BinaryPrimitives.ReadUInt32LittleEndian(cell[8..]);
                    if (bytes > 0 && at + bytes <= heap.Length)
                    {
                        values[field] = MemoText(heap.AsSpan((int)at, (int)bytes), wideText);
                    }
                }

                rows.Add(values);
            }
        }

        return rows;

        static (int Count, int Size, int Offset, int Length) Entry(byte[] d) => (
            (int)BinaryPrimitives.ReadUInt32BigEndian(d),
            (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4)),
            (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(8)),
            (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(12)));
    }

    /// <summary>A batch's bytes: plain zlib as older reports store it, else decrypted and inflated; null when neither works.</summary>
    private static byte[]? DecodeBatch(byte[] stream, int offset, int length, int recordBytes, byte[] iv)
    {
        if (offset < 0 || length <= 0 || (long)offset + length > stream.Length)
        {
            return null;
        }

        ReadOnlySpan<byte> batch = stream.AsSpan(offset, length);
        try
        {
            return InflatePlain(batch, recordBytes)
                ?? ContentsCodec.InflateZlib(CrystalAes.DecryptCfb128(ContentsCodec.AesKey, iv, batch));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>A memo value: UTF-16LE (or Windows-1252 for older reports) up to its terminator.</summary>
    private static string MemoText(ReadOnlySpan<byte> bytes, bool wideText)
    {
        if (!wideText)
        {
            var text = new StringBuilder(bytes.Length);
            foreach (byte b in bytes)
            {
                if (b == 0)
                {
                    break;
                }

                text.Append((char)CrystalFontMetrics.FromWinAnsi(b));
            }

            return text.ToString();
        }

        string value = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        int end = value.IndexOf('\0');
        return end >= 0 ? value[..end] : value;
    }

    /// <summary>
    /// An older report's batch, stored as plain zlib rather than encrypted: inflated, or null
    /// when the bytes are not a zlib stream holding at least the batch's records. An encrypted
    /// batch passes the two-byte header check about once in 8,000 and then fails to inflate.
    /// </summary>
    internal static byte[]? InflatePlain(ReadOnlySpan<byte> batch, int recordBytes)
    {
        if (batch.Length < 2 || (batch[0] & 0x0F) != 8 || ((batch[0] << 8) | batch[1]) % 31 != 0)
        {
            return null;
        }

        return ContentsCodec.TryInflate(batch, out byte[]? inflated) && inflated!.Length >= recordBytes
            ? inflated
            : null;
    }

    /// <summary>
    /// The record-index batch headers: the 0x006D records that follow the directory's scalar
    /// prefix. Parsing from the start of the payload can mistake the prefix for a record and
    /// swallow the first batch, so the chain is read from where it begins (offset 96 in the
    /// 0x0701 form; widened fields shift it, hence the short scan).
    /// </summary>
    private static IReadOnlyList<TslvRecord> ReadBatches(byte[] info, int batchCount, int savedLength)
    {
        // 96 is the documented offset; the others cover schema differences.
        foreach (int at in new[] { 96, 98, 94, 100, 92, 90, 88 })
        {
            if (at >= info.Length)
            {
                continue;
            }

            var batches = Tslv.Read(info.AsSpan(at))
                .Where(r => r.Tag == RptDefinition.Tags.SavedBatch)
                .ToList();
            if (batches.Count < batchCount)
            {
                continue;
            }

            // A real record-index chain starts at stream offset 0 and stays in the stream.
            bool valid = true;
            for (int i = 0; i < batchCount && valid; i++)
            {
                byte[] d = batches[i].Data;
                if (d.Length < 16)
                {
                    valid = false;
                    break;
                }

                int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(8));
                int length = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(12));
                valid = (i > 0 || offset == 0) && offset >= 0 && length > 0 && offset + length <= savedLength;
            }

            if (valid)
            {
                return batches;
            }
        }

        return Tslv.Read(info).Where(r => r.Tag == RptDefinition.Tags.SavedBatch).ToList();
    }

    /// <summary>
    /// Reads the saved rows as a table with one column per stored database field, or null when
    /// the saved data cannot be mapped (no catalog, memo fields, or an inconsistent layout).
    /// </summary>
    public static DataTable? ReadTable(string reportPath)
    {
        using CompoundFile file = CompoundFile.Open(reportPath);
        return ReadTable(file);
    }

    /// <summary>
    /// Reads the saved rows, then corrects them with the field types the report declares (see
    /// <see cref="ApplyFieldTypes"/>).
    /// </summary>
    public static DataTable? ReadTable(string reportPath, RptDefinition definition)
    {
        DataTable? table = ReadTable(reportPath);
        if (table is not null)
        {
            ApplyFieldTypes(table, definition);
        }

        return table;
    }

    /// <summary>
    /// Saved records carry no column types, so they are worked out from the bytes, and the
    /// report's declared field types correct two misreadings:
    /// <list type="bullet">
    /// <item>A one-letter text field (a Y/N flag) is the letter and a NUL in UTF-16: four bytes
    /// that read the same as a whole number. Text columns get their letters back ("N", not 78).</item>
    /// <item>A date is a Julian day; when the next four bytes happen to hold a small number it
    /// reads as a date and time. Date columns lose that time.</item>
    /// </list>
    /// </summary>
    public static void ApplyFieldTypes(DataTable table, RptDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(definition);
        // The types the report declares: on its field objects, and for every database field,
        // including those only a formula reads.
        IEnumerable<string> Declared(RptValueType type) => definition.Objects
            .Where(o => o.ReferenceKind == RptReferenceKind.Database && o.ValueType == type && o.FieldName is not null)
            .Select(o => o.FieldName!)
            .Concat(definition.FieldTypes.Where(f => f.Value == type).Select(f => f.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> dateFields = Declared(RptValueType.Date);
        foreach (string field in dateFields)
        {
            if (table.Columns[field] is not { } column)
            {
                continue;
            }

            foreach (DataRow row in table.Rows)
            {
                if (row[column] is DateTime { TimeOfDay.Ticks: > 0 } moment)
                {
                    row[column] = moment.Date;
                }
            }

            // The column's "has a time" verdict was worked out from the old values.
            column.ExtendedProperties.Remove("rpt.hasTime");
        }

        IEnumerable<string> textFields = Declared(RptValueType.String);
        foreach (string field in textFields)
        {
            DataColumn? column = table.Columns[field];
            if (column is null || column.DataType != typeof(object) ||
                !table.Rows.Cast<DataRow>().All(r => r.IsNull(column) || r[column] is int and >= 0 and <= 0xFFFF))
            {
                continue;
            }

            int ordinal = column.Ordinal;
            var letters = table.Rows.Cast<DataRow>().Select(r => r.IsNull(column) ? null : (int)r[column] is 0 ? "" : ((char)(int)r[column]).ToString()).ToList();
            table.Columns.Remove(column);
            DataColumn text = table.Columns.Add(field, typeof(string));
            text.SetOrdinal(ordinal);
            for (int i = 0; i < letters.Count; i++)
            {
                table.Rows[i][text] = (object?)letters[i] ?? DBNull.Value;
            }
        }
    }

    /// <summary>Reads the saved rows from an open report file, or null when they cannot be mapped.</summary>
    internal static DataTable? ReadTable(CompoundFile file)
    {
        CompoundFileEntry? managerEntry = file.Find("DataSourceManager");
        if (managerEntry is null)
        {
            return null;
        }

        byte[] manager = ContentsCodec.Decode(file.ReadStream(managerEntry));
        List<SavedField>? fields = ReadCatalog(Tslv.ReadTree(manager).ToList());
        if (fields is null || fields.Count == 0)
        {
            return null;
        }

        var table = new DataTable();
        try
        {
            SavedSource? source = Open(file);
            int firstRow = 0;
            IReadOnlyList<IReadOnlyDictionary<int, string>>? memoValues = null;
            foreach (RptSavedBatch batch in source?.Batches() ?? [])
            {
                memoValues ??= source!.MemoValues(batch.WideText);
                if (BuildTable(batch.Records, batch.RecordSize, source!.InMemoryRecordSize, batch.Columns, fields, batch.WideText, memoValues, firstRow, table) is null)
                {
                    return null;
                }

                firstRow += batch.Records.Count;
            }
        }
        catch (InvalidDataException)
        {
            // A damaged saved-data stream should not stop the report from rendering.
            return null;
        }

        // A catalog and no saved records: the report was saved with no rows.
        if (table.Columns.Count == 0)
        {
            AddCatalogColumns(table, fields);
        }

        return table;
    }

    private static void AddCatalogColumns(DataTable table, IReadOnlyList<SavedField> fields)
    {
        foreach (SavedField field in fields.OrderBy(f => f.Offset))
        {
            string name = field.Name;
            for (int suffix = 2; table.Columns.Contains(name); suffix++)
            {
                name = field.Name + "_" + suffix;
            }

            table.Columns.Add(name, field.Memo ? typeof(string) : typeof(object));
        }
    }

    /// <summary>
    /// Maps the stored records to a table. The record is compacted: each inline string column
    /// keeps only the width the batch needs, so in-memory offsets shift by the accumulated
    /// difference. The column table gives, per string column, the in-memory offset of the
    /// following field (record width minus its second value) and that field's on-disk offset
    /// (its third value), which reconstructs the shift for every field.
    /// </summary>
    internal static DataTable? BuildTable(
        IReadOnlyList<byte[]> records,
        int recordSize,
        int inMemoryRecordSize,
        IReadOnlyList<uint> columns,
        IReadOnlyList<SavedField> fields,
        bool wideText = true,
        IReadOnlyList<IReadOnlyDictionary<int, string>>? memoValues = null,
        int firstRow = 0,
        DataTable? into = null)
    {
        if (fields.Count == 0 || inMemoryRecordSize <= 0 || recordSize <= 0 ||
            records.Count == 0 || columns.Count % 3 != 0)
        {
            return null;
        }

        List<SavedField> ordered = fields.OrderBy(f => f.Offset).ToList();
        if (ordered[0].Offset < 0)
        {
            return null;
        }

        var boundaries = new List<(int Next, int OnDisk)>();
        for (int i = 0; i + 2 < columns.Count; i += 3)
        {
            long next = inMemoryRecordSize - columns[i + 1];
            long onDisk = columns[i + 2];
            if (next <= 0 || next > inMemoryRecordSize || onDisk < 0 || onDisk > recordSize)
            {
                return null;
            }

            if (boundaries.Count > 0 && (next <= boundaries[^1].Next || onDisk <= boundaries[^1].OnDisk))
            {
                return null;
            }

            boundaries.Add(((int)next, (int)onDisk));
        }

        // Each boundary belongs to the string column just before its following field.
        var stringEnd = new Dictionary<int, int>();
        int previous = -1;
        for (int b = 0; b < boundaries.Count; b++)
        {
            int index = -1;
            for (int i = 0; i < ordered.Count && ordered[i].Offset < boundaries[b].Next; i++)
            {
                index = i;
            }

            if (index <= previous)
            {
                return null;
            }

            stringEnd[index] = boundaries[b].OnDisk;
            previous = index;
        }

        // On-disk offsets: the shift changes at each boundary's following field.
        var starts = new int[ordered.Count];
        var ends = new int[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            int delta = 0;
            foreach ((int next, int onDisk) in boundaries)
            {
                if (next > ordered[i].Offset)
                {
                    break;
                }

                delta = next - onDisk;
            }

            starts[i] = ordered[i].Offset - delta;
            ends[i] = stringEnd.TryGetValue(i, out int end) ? end : -1;
            if (starts[i] < 0 || (ends[i] >= 0 && ends[i] < starts[i]) || starts[i] >= recordSize)
            {
                return null;
            }
        }

        // A string column whose width needed no compaction has no column-table entry. Its
        // whole slot still reads as UTF-16 text followed by zero padding in every record,
        // which no numeric field does.
        for (int i = 0; i < ordered.Count; i++)
        {
            int width = SlotWidth(ordered, i, inMemoryRecordSize);
            // Single-byte slots under four bytes cannot hold a number (a one-letter flag).
            bool candidate = !ordered[i].Memo && (width > 4 || (!wideText && width is >= 2 and < 4));
            if (ends[i] < 0 && candidate && LooksLikeText(records, starts[i], width, wideText))
            {
                ends[i] = Math.Min(starts[i] + width, recordSize);
            }
        }

        // Rows go into a table of their own, typed, or after the rows already in
        // <paramref name="into"/>, whose columns hold any type.
        DataTable table = into ?? new DataTable();
        if (table.Columns.Count == 0)
        {
            for (int i = 0; i < ordered.Count; i++)
            {
                string name = ordered[i].Name;
                for (int suffix = 2; table.Columns.Contains(name); suffix++)
                {
                    name = ordered[i].Name + "_" + suffix;
                }

                table.Columns.Add(name, into is null && (ends[i] >= 0 || ordered[i].Memo) ? typeof(string) : typeof(object));
            }
        }
        else if (table.Columns.Count != ordered.Count)
        {
            return null;
        }

        // Whole rows, with notifications and checks held until the end: a cell at a time
        // costs several times as much on a million rows.
        table.BeginLoadData();
        try
        {
            return AddRows(table, records, ordered, starts, ends, inMemoryRecordSize, wideText, memoValues, firstRow) ? table : null;
        }
        finally
        {
            table.EndLoadData();
        }
    }

    /// <summary>
    /// Whether the record's first bytes read as a null bitmap for this many fields: no bit
    /// past the last field may be set (a record of another layout would show some).
    /// </summary>
    private static bool HasNullBitmap(byte[] record, int fields, int bytes)
    {
        if (record.Length < bytes)
        {
            return false;
        }

        for (int bit = fields; bit < bytes * 8; bit++)
        {
            if ((record[bit >> 3] & (1 << (bit & 7))) != 0)
            {
                return false;
            }
        }

        return true;
    }

    // The values a table's columns share while it loads, one cache a column.
    private static readonly ConditionalWeakTable<DataTable, ColumnValues[]> SharedValues = new();

    /// <summary>
    /// One instance of each repeated value of a column: saved rows repeat their branch names,
    /// codes, dates and rates on every row, and ten million rows of copies do not fit in
    /// memory. A column of mostly different values stops being cached at a limit.
    /// </summary>
    private sealed class ColumnValues
    {
        private const int Limit = 1 << 16;
        private readonly Dictionary<string, string> _texts = new(StringComparer.Ordinal);
        private readonly Dictionary<double, object> _numbers = [];
        private readonly Dictionary<DateTime, object> _dates = [];

        public string Text(ReadOnlySpan<char> chars)
        {
            Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> lookup = _texts.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(chars, out string? text))
            {
                return text;
            }

            text = new string(chars);
            if (_texts.Count < Limit)
            {
                _texts[text] = text;
            }

            return text;
        }

        public object Box(double number) => Shared(_numbers, number);

        public object Box(DateTime date) => Shared(_dates, date);

        private static object Shared<T>(Dictionary<T, object> values, T value)
            where T : notnull
        {
            if (values.TryGetValue(value, out object? boxed))
            {
                return boxed;
            }

            boxed = value;
            if (values.Count < Limit)
            {
                values[value] = boxed;
            }

            return boxed;
        }
    }

    private static bool AddRows(
        DataTable table,
        IReadOnlyList<byte[]> records,
        List<SavedField> ordered,
        int[] starts,
        int[] ends,
        int inMemoryRecordSize,
        bool wideText,
        IReadOnlyList<IReadOnlyDictionary<int, string>>? memoValues,
        int firstRow)
    {
        var row = new object[ordered.Count];
        var widths = new int[ordered.Count];
        var dates = new bool[ordered.Count];
        for (int i = 0; i < ordered.Count; i++)
        {
            widths[i] = SlotWidth(ordered, i, inMemoryRecordSize);
            dates[i] = ordered[i].Name.Contains("DATE", StringComparison.OrdinalIgnoreCase);
        }

        // A record starts with a null bitmap: bit i (of byte i / 8) is set when the i-th field,
        // in offset order, has a value. It takes count / 8 + 1 bytes, before the first field.
        int bitmapBytes = ordered.Count / 8 + 1;
        bool bitmap = ordered.Count > 0 && ordered[0].Offset >= bitmapBytes;
        ColumnValues[] shared = SharedValues.GetValue(table, t => new ColumnValues[t.Columns.Count]);
        char[] chars = new char[Math.Max(1, ends.Select((end, i) => end - starts[i]).DefaultIfEmpty(0).Max())];
        for (int r = 0; r < records.Count; r++)
        {
            byte[] record = records[r];
            bool nulls = bitmap && HasNullBitmap(record, ordered.Count, bitmapBytes);
            for (int i = 0; i < ordered.Count; i++)
            {
                if (nulls && (record[i >> 3] & (1 << (i & 7))) == 0)
                {
                    row[i] = DBNull.Value;
                    continue;
                }

                if (ordered[i].Memo)
                {
                    // The record's slot only refers to the value, which the memo heaps hold.
                    row[i] = memoValues is not null && firstRow + r < memoValues.Count &&
                        memoValues[firstRow + r].TryGetValue(ordered[i].Index, out string? memo)
                        ? memo
                        : DBNull.Value;
                    continue;
                }

                ColumnValues values = shared[i] ??= new ColumnValues();
                if (ends[i] >= 0)
                {
                    int length = TextChars(record.AsSpan(starts[i], Math.Min(ends[i], record.Length) - starts[i]), wideText, chars);
                    if (length < 0)
                    {
                        return false;
                    }

                    row[i] = values.Text(chars.AsSpan(0, length));
                    continue;
                }

                if (starts[i] + 4 > record.Length)
                {
                    return false;
                }

                int value = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(starts[i]));
                int width = widths[i];
                bool julian = value is >= MinJulianDay and <= MaxJulianDay;
                int seconds = width >= 8 && starts[i] + 8 <= record.Length
                    ? BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(starts[i] + 4))
                    : -1;
                if (julian && seconds is >= 0 and < 86_400)
                {
                    // A date-time: the Julian day, then the seconds since midnight. No double
                    // reads this way: its high word would make it a denormal.
                    row[i] = values.Box(RptDefinition.JulianDayToDate(value).AddSeconds(seconds));
                }
                else if (julian && dates[i])
                {
                    row[i] = values.Box(RptDefinition.JulianDayToDate(value));
                }
                else if (width >= 8 && starts[i] + 8 <= record.Length &&
                    BinaryPrimitives.ReadDoubleLittleEndian(record.AsSpan(starts[i])) is double number &&
                    (number == 0 || double.IsNormal(number)))
                {
                    // Numbers are stored as little-endian doubles scaled by 100.
                    row[i] = values.Box(number / 100);
                }
                else
                {
                    row[i] = value;
                }
            }

            table.LoadDataRow(row, fAcceptChanges: true);
        }

        return true;
    }

    /// <summary>
    /// A record ends with a 4-byte number of its own (it changes from record to record), after
    /// the last field: a 4-byte date followed by it would otherwise read as a date and time, and
    /// a short text as a number.
    /// </summary>
    private const int RecordTrailer = 4;

    /// <summary>The in-memory width of a field's slot: up to the next field, or the record's trailer.</summary>
    private static int SlotWidth(List<SavedField> ordered, int index, int inMemorySize)
    {
        if (index + 1 < ordered.Count)
        {
            return ordered[index + 1].Offset - ordered[index].Offset;
        }

        int width = inMemorySize - ordered[index].Offset;
        return width > RecordTrailer ? width - RecordTrailer : width;
    }

    /// <summary>
    /// True when every record's slot reads as text (UTF-16, or single-byte when
    /// <paramref name="wideText"/> is false; at least one non-empty) followed only by NUL
    /// padding: a string column, not a packed number.
    /// </summary>
    private static bool LooksLikeText(IReadOnlyList<byte[]> records, int start, int width, bool wideText)
    {
        bool any = false;
        foreach (byte[] record in records)
        {
            if (start < 0 || start + width > record.Length)
            {
                return false;
            }

            // A 4-byte Julian day (with, for a date-time, the seconds since midnight) followed by
            // zero padding is a date, not text.
            if (width >= 5)
            {
                int first = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(start));
                int padFrom = 4;
                if (width >= 8 && BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(start + 4)) is >= 0 and < 86_400)
                {
                    padFrom = 8;
                }

                bool padded = true;
                for (int i = start + padFrom; i < start + width && padded; i++)
                {
                    padded = record[i] == 0;
                }

                if (padded && first is >= MinJulianDay and <= MaxJulianDay)
                {
                    return false;
                }
            }

            bool terminated = false;
            int step = wideText ? 2 : 1;
            for (int i = 0; i + step <= width; i += step)
            {
                char c = wideText
                    ? (char)(record[start + i] | (record[start + i + 1] << 8))
                    : (char)CrystalFontMetrics.FromWinAnsi(record[start + i]);
                if (terminated)
                {
                    // After the terminator a slot is padding, zero unless Crystal reused the
                    // buffer: a stray space or letter can follow a shorter name. Only a slot no
                    // wider than a number (8 bytes) needs the padding clean to tell them apart.
                    if (c != '\0' && width <= 8)
                    {
                        return false;
                    }
                }
                else if (c == '\0')
                {
                    terminated = true;
                }
                else if (char.IsControl(c) || char.IsSurrogate(c))
                {
                    return false;
                }
                else
                {
                    any = true;
                }
            }

            // A text slot holds its terminator: a field of n characters has room for n + 1.
            // Eight bytes of a number can read as four characters, but never end in one.
            if (!terminated)
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>
    /// The database fields of the field catalog, or null when there is no catalog. A field's
    /// descriptor holds its name, then a narrowing pool code (0 for a database field; formulas,
    /// summaries and special fields have their own, and a summary's name can contain a dot),
    /// the field's 16-bit index and a 16-bit marker, 0xFFFF for a memo.
    /// </summary>
    internal static List<SavedField>? ReadCatalog(List<TslvNode> tree)
    {
        var fields = new List<SavedField>();
        bool any = false;
        foreach (TslvNode node in Walk(tree).Where(n => n.Record.Tag == 0x41))
        {
            TslvNode? descriptor = node.Children.FirstOrDefault(c => c.Record.Tag == 0x40);
            if (descriptor is null)
            {
                continue;
            }

            string? name = Mutf8(descriptor.Record.Data, 0, out int consumed);
            if (name is null || name.StartsWith('@') || name.StartsWith('#') || name.StartsWith('?') || !name.Contains('.'))
            {
                // Formulas and special fields are computed, not stored.
                continue;
            }

            byte[] data = descriptor.Record.Data;
            if (consumed >= data.Length || data[consumed] != 0)
            {
                continue;
            }

            any = true;
            int index = consumed + 3 <= data.Length ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(consumed + 1)) : -1;
            bool memo = consumed + 5 <= data.Length && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(consumed + 3)) == 0xFFFF;

            int width = node.Record.Schema == 0x0702 ? 4 : 2;
            int at = descriptor.Record.End + 2;
            if (at + width > node.Record.Data.Length)
            {
                continue;
            }

            int offset = width == 4
                ? BinaryPrimitives.ReadInt32BigEndian(node.Record.Data.AsSpan(at))
                : BinaryPrimitives.ReadUInt16BigEndian(node.Record.Data.AsSpan(at));
            fields.Add(new SavedField(name[(name.LastIndexOf('.') + 1)..], offset, index, memo));
        }

        return any ? fields : null;
    }

    private static int InMemoryRecordSize(int schema, byte[] info) =>
        schema == 0x0702 ? BinaryPrimitives.ReadInt32BigEndian(info) : BinaryPrimitives.ReadUInt16BigEndian(info);

    /// <summary>
    /// A NUL-terminated string, UTF-16LE or (for older reports) Windows-1252, or null when the
    /// bytes are not text.
    /// </summary>
    private static string? Text(ReadOnlySpan<byte> bytes, bool wideText)
    {
        char[] chars = new char[bytes.Length];
        int length = TextChars(bytes, wideText, chars);
        return length < 0 ? null : new string(chars, 0, length);
    }

    /// <summary>
    /// Decodes a NUL-terminated string into <paramref name="into"/> (room for one character a
    /// byte is enough); its length, or -1 when the bytes are not text.
    /// </summary>
    private static int TextChars(ReadOnlySpan<byte> bytes, bool wideText, Span<char> into)
    {
        int step = wideText ? 2 : 1;
        int length = 0;
        for (int i = 0; i + step <= bytes.Length; i += step)
        {
            char c = wideText
                ? (char)(bytes[i] | (bytes[i + 1] << 8))
                : (char)CrystalFontMetrics.FromWinAnsi(bytes[i]);
            if (c == '\0')
            {
                break;
            }

            if (char.IsControl(c) && c is not ('\t' or '\r' or '\n'))
            {
                return -1;
            }

            into[length++] = c;
        }

        return length;
    }

    /// <summary>A Crystal string: 32-bit big-endian length including the terminator, then MUTF-8.</summary>
    private static string? Mutf8(byte[] data, int offset, out int consumed)
    {
        consumed = 0;
        if (offset + 4 > data.Length)
        {
            return null;
        }

        int length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
        if (length <= 1 || offset + 4 + length > data.Length)
        {
            return null;
        }

        consumed = 4 + length;
        return Encoding.UTF8.GetString(data, offset + 4, length - 1);
    }

    private static IEnumerable<TslvNode> Walk(IEnumerable<TslvNode> nodes)
    {
        foreach (TslvNode node in nodes)
        {
            yield return node;
            foreach (TslvNode child in Walk(node.Children))
            {
                yield return child;
            }
        }
    }

    /// <summary>
    /// The CFB IV of a saved batch: four little-endian numbers, 32 bits each except the
    /// last, which is 16.
    /// </summary>
    internal static byte[] BatchIv(uint batchSize, int itemCount, int itemSize, ushort sequence)
    {
        var iv = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(iv, batchSize);
        BinaryPrimitives.WriteUInt32LittleEndian(iv.AsSpan(4), (uint)itemCount);
        BinaryPrimitives.WriteUInt32LittleEndian(iv.AsSpan(8), (uint)itemSize);
        BinaryPrimitives.WriteUInt16LittleEndian(iv.AsSpan(12), sequence);
        return iv;
    }
}
