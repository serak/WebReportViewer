using System.Data;
using System.Globalization;
using System.Text;
using WebReportViewer.RptFormat;
using WebReportViewer.RptInspect;

// A study tool for the .rpt format: lists the streams inside a report and shows their content.
if (args.Length == 0)
{
    Console.Error.WriteLine("""
        usage: rpt-inspect <file.rpt>                                  list streams
               rpt-inspect <file.rpt> --summary                        the decoded definition
               rpt-inspect <file.rpt> --parameters                     parameters and saved values
               rpt-inspect <file.rpt> --saved                          saved-data batches, record by record
               rpt-inspect <file.rpt> --saved-table                    saved rows as a table
               rpt-inspect <file.rpt> --catalog                        the saved-data field catalog
               rpt-inspect <file.rpt> --database                       driver, logon, tables and SQL commands
               rpt-inspect <file.rpt> --pdf [out.pdf] [rows.tsv|saved]  render with the native renderer
               rpt-inspect <file.rpt> --timings                        time each stage of a render from saved data

               rpt-inspect <file.rpt> --dump <stream> <out>            write a raw stream to a file
               rpt-inspect <file.rpt> --decode <stream> [out]          decrypt and inflate a stream
               rpt-inspect <file.rpt> --tree <stream> [depth] [nodes]  the TSLV record tree
               rpt-inspect <file.rpt> --records <stream> [count] [skip]  top-level records
               rpt-inspect <file.rpt> --tags <stream>                  tag counts
               rpt-inspect <file.rpt> --at <stream> <hex offset>       the record at an offset
               rpt-inspect <file.rpt> --strings <stream> [min]         printable strings with offsets
               rpt-inspect <file.rpt> --hex <stream> <offset> <length> a hex dump
               rpt-inspect <file.rpt> --analyze|--try|--decrypt|--inflate <stream> ...  cipher experiments
        """);
    return 2;
}

string path = args[0];
using CompoundFile file = CompoundFile.Open(path);
Console.WriteLine($"{Path.GetFileName(path)}  v{file.MajorVersion}  {new FileInfo(path).Length:N0} bytes  {file.Entries.Count(e => e.Type == CompoundEntryType.Stream)} streams");

if (args.Length == 1)
{
    foreach (CompoundFileEntry entry in file.Entries)
    {
        Console.WriteLine(entry);
    }

    return 0;
}

string mode = args[1];

if (mode == "--database")
{
    RptDatabase? database;
    try
    {
        database = RptDatabase.Read(path);
    }
    catch (InvalidDataException ex)
    {
        Console.WriteLine($"the QESession stream could not be read: {ex.Message}");
        return 1;
    }

    if (database is null)
    {
        Console.WriteLine("no QESession stream (an older report)");
        return 0;
    }

    Console.WriteLine($"driver   {database.Driver} ({database.DriverName})");
    Console.WriteLine($"server   {database.Server}");
    foreach ((string name, string value) in database.Properties)
    {
        Console.WriteLine($"  {name} = {value}");
    }

    Console.WriteLine($"links    {(database.HasUnreadLinks ? "yes (not decoded)" : database.Links.Count == 0 ? "none" : "")}");
    foreach (RptTableLink link in database.Links)
    {
        Console.WriteLine($"  {link.SourceAlias}.{string.Join("+", link.SourceFields)} {link.Comparison} {link.TargetAlias}.{string.Join("+", link.TargetFields)} ({link.Join})");
    }
    foreach (RptDatabaseTable table in database.Tables)
    {
        Console.WriteLine($"{(table.CommandText is null ? "table" : "command")} {table.Alias} ({table.Name}): {string.Join(", ", table.Columns)}");
        foreach (RptCommandParameter parameter in table.Parameters)
        {
            Console.WriteLine($"  ?{parameter.Name}  type {parameter.ValueType}  {parameter.Prompt}");
        }

        if (table.CommandText is not null)
        {
            Console.WriteLine("  " + table.CommandText.ReplaceLineEndings(Environment.NewLine + "  "));
        }
    }

    return 0;
}

if (mode == "--summary")
{
    RptDefinition definition = RptDefinition.Read(path);
    RptPageSetup pageSetup = definition.PageSetup;
    Console.WriteLine($"page {pageSetup.Width}x{pageSetup.Height} twips, margins {pageSetup.MarginLeft} {pageSetup.MarginRight} {pageSetup.MarginTop} {pageSetup.MarginBottom}");
    Console.WriteLine($"areas ({definition.Areas.Count}):");
    foreach (RptArea area in definition.Areas)
    {
        string flags = string.Concat(area.NewPageBefore ? " [new page before]" : "", area.NewPageAfter ? " [new page after]" : "", area.KeepTogether ? " [keep together]" : "", area.Hidden ? " [hidden]" : "");
        Console.WriteLine($"  {area.Name}: {string.Join(", ", area.Sections.Select(s => $"{s.Name} ({s.Height} twips)"))}{flags}");
    }

    Console.WriteLine($"fields ({definition.Fields.Count}): {string.Join(", ", definition.Fields)}");
    Console.WriteLine($"groups ({definition.Groups.Count}):");
    foreach (RptGroup group in definition.Groups)
    {
        Console.WriteLine($"  #{group.Level} {group.TableName}.{group.FieldName} ({group.SortOrder})");
    }

    Console.WriteLine($"summaries ({definition.Summaries.Count}):");
    foreach (RptSummary summary in definition.Summaries)
    {
        static string Describe(RptTotalCondition? c) => c is null ? "?" : c.Kind switch
        {
            RptTotalConditionKind.None => "none",
            RptTotalConditionKind.OnChangeOfGroup => $"group {c.Group}",
            _ => $"{c.Kind} {c.Field}",
        };
        string totalConditions = summary.IsRunning ? $"  reset {Describe(summary.Reset)}, evaluate {Describe(summary.Evaluate)}" : "";
        Console.WriteLine($"  #{summary.Name}: {summary.Function}({summary.TableName}.{summary.FieldName}){totalConditions}");
    }

    Console.WriteLine($"formulas ({definition.Formulas.Count}):");
    foreach (RptFormula formula in definition.Formulas)
    {
        Console.WriteLine($"  @{formula.Name}{(formula.NullsAsDefault ? " [nulls as default]" : "")}: {formula.Expression}");
    }

    Console.WriteLine($"parameters ({definition.Parameters.Count}):");
    foreach (RptParameter parameter in definition.Parameters)
    {
        Console.WriteLine($"  ?{parameter.Name} #{parameter.Index} = {parameter.Value ?? "(no value)"}  {parameter.Prompt ?? ""}");
    }

    Console.WriteLine($"objects ({definition.Objects.Count}):");
    foreach (RptObject o in definition.Objects)
    {
        Console.WriteLine($"  {o.Name,-24} {o.Kind,-5} ({o.Left,5},{o.Top,5}) {o.Width,5}x{o.Height,-5} {(o.Area ?? "-"),-18} {(o.Reference is null ? "" : "-> " + o.Reference),-34} {(o.EmbeddingIndex is null ? "" : $"img#{o.EmbeddingIndex}"),-6} {(o.Border == RptBorderShape.None ? "" : o.Border.ToString()),-5} @{o.Offset:x6}{(o.Suppressed ? " suppressed" : "")}");
    }

    var conditions = definition.Areas.SelectMany(a => a.Sections)
        .Where(s => s.SuppressFormula is not null).Select(s => $"  section {s.Name}: {s.SuppressFormula}")
        .Concat(definition.Objects.Where(o => o.SuppressFormula is not null).Select(o => $"  object {o.Name}: {o.SuppressFormula}"))
        .ToList();
    Console.WriteLine($"suppress conditions ({conditions.Count}):");
    conditions.ForEach(Console.WriteLine);

    return 0;
}

if (mode == "--saved")
{
    RptSavedRecords? saved = SavedDataReader.Read(file);
    if (saved is null)
    {
        Console.WriteLine("no saved records");
        return 0;
    }

    int shown = args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : saved.RecordCount;
    int dump = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : -1;
    Console.WriteLine($"{saved.RecordCount} saved record(s) in {saved.Batches.Count} batch(es), in-memory width {saved.InMemoryRecordSize}");
    int index = 0;
    foreach (RptSavedBatch batch in saved.Batches)
    {
        Console.WriteLine($"-- batch: {batch.Records.Count} x {batch.RecordSize} bytes, {batch.HeaderLength}-byte header, {batch.Columns.Count} column(s)");
        foreach (byte[] record in batch.Records)
        {
            if (index >= shown)
            {
                break;
            }

            Console.WriteLine($"-- record {index}");
            foreach (string text in Utf16Strings(record))
            {
                Console.WriteLine($"   {text}");
            }

            if (index == dump)
            {
                Hex.Dump(record, 0);
            }

            index++;
        }
    }

    return 0;
}

if (mode == "--saved-table")
{
    DataTable? table = SavedDataReader.ReadTable(file);
    if (table is not null)
    {
        SavedDataReader.ApplyFieldTypes(table, RptDefinition.Read(path));
    }

    if (table is null)
    {
        Console.WriteLine("no mapped saved data");
        return 0;
    }

    Console.WriteLine($"{table.Rows.Count} row(s), {table.Columns.Count} column(s)");
    Console.WriteLine(string.Join("\t", table.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
    foreach (DataRow row in table.Rows)
    {
        Console.WriteLine(string.Join("\t", row.ItemArray.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))));
    }

    return 0;
}

if (mode == "--parameters")
{
    CompoundFileEntry? entry = file.Find("ReportParametersStream");
    if (entry is null)
    {
        Console.WriteLine("no parameter stream");
        return 0;
    }

    byte[] raw = file.ReadStream(entry);
    bool encrypted = ContentsCodec.IsEncrypted(raw);
    byte[] payload = encrypted ? ContentsCodec.Decode(raw) : raw;
    Console.WriteLine($"encrypted {encrypted}, payload {payload.Length} bytes");
    foreach ((int index, object? value) in RptDefinition.ReadParameterValues(payload))
    {
        Console.WriteLine($"  #{index} = {value ?? "(null)"}");
    }

    return 0;
}

if (mode == "--catalog")
{
    // Field catalog of the saved data: each 0x07 container holds a 0x41 field header,
    // whose 0x40 descriptor names the field and whose tail holds its record offset.
    CompoundFileEntry dsmEntry = file.Find("DataSourceManager") ?? throw new InvalidDataException("No DataSourceManager stream.");
    byte[] dsm = ContentsCodec.Decode(file.ReadStream(dsmEntry));
    List<TslvNode> tree = Tslv.ReadTree(dsm).ToList();
    TslvNode? directory = Walk(tree).FirstOrDefault(n => n.Record.Tag == 0x2D);
    if (directory is not null)
    {
        byte[] d = directory.Record.Data;
        int inMemory = (d[0] << 8) | d[1];
        int recordCount = d.Length >= 10 ? (d[6] << 24) | (d[7] << 16) | (d[8] << 8) | d[9] : -1;
        Console.WriteLine($"in-memory record {inMemory} bytes, {recordCount} record(s)");
    }

    foreach (TslvNode node in Walk(tree).Where(n => n.Record.Tag == 0x41))
    {
        TslvNode? descriptor = node.Children.FirstOrDefault(c => c.Record.Tag == 0x40);
        if (descriptor is null)
        {
            continue;
        }

        string? name = Mutf8(descriptor.Record.Data, 0, out int consumed);
        int marker = descriptor.Record.Data.Length >= consumed + 2
            ? (descriptor.Record.Data[consumed] << 8) | descriptor.Record.Data[consumed + 1]
            : -1;
        int offset = node.Record.Data.Length >= descriptor.Record.End + 4
            ? (node.Record.Data[descriptor.Record.End + 2] << 8) | node.Record.Data[descriptor.Record.End + 3]
            : -1;
        Console.WriteLine($"{name,-40} marker {(marker < 0 ? "-" : marker.ToString("x4")),-6} offset {offset,5}  desc[{Convert.ToHexString(descriptor.Record.Data.AsSpan(0, Math.Min(24, descriptor.Record.Data.Length)))}]");
    }

    foreach (TslvNode batch in Walk(tree).Where(n => n.Record.Tag == 0x6D))
    {
        byte[] d = batch.Record.Data;
        int itemCount = (d[0] << 24) | (d[1] << 16) | (d[2] << 8) | d[3];
        int itemSize = (d[4] << 24) | (d[5] << 16) | (d[6] << 8) | d[7];
        int offset = (d[8] << 24) | (d[9] << 16) | (d[10] << 8) | d[11];
        int length = (d[12] << 24) | (d[13] << 16) | (d[14] << 8) | d[15];
        int columnCount = (d[16] << 8) | d[17];
        var columns = new List<uint>();
        for (int i = 0; i < columnCount; i++)
        {
            int at = 18 + i * 4;
            columns.Add((uint)((d[at] << 24) | (d[at + 1] << 16) | (d[at + 2] << 8) | d[at + 3]));
        }

        Console.WriteLine($"batch: {itemCount} item(s) x {itemSize} bytes at {offset}+{length}, {columnCount} column(s)");
        Console.WriteLine($"columns ({columnCount}): {string.Join(", ", columns.Select(c => $"0x{c:x}"))}");
        Console.WriteLine($"triples: {string.Join(" | ", columns.Chunk(3).Select(t => string.Join(", ", t.Select(v => $"0x{v:x}"))))}");
    }

    return 0;
}

// Contents-style streams and QESession use different keys; plain streams pass through.
static byte[] Payload(byte[] data) =>
    QeSessionCodec.IsQeSession(data) ? QeSessionCodec.Decode(data)
    : ContentsCodec.IsEncrypted(data) ? ContentsCodec.Decode(data)
    : data;

static IEnumerable<TslvNode> Walk(IEnumerable<TslvNode> nodes)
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

static string? Mutf8(byte[] data, int offset, out int consumed)
{
    consumed = 0;
    if (offset + 4 > data.Length)
    {
        return null;
    }

    int length = (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];
    if (length <= 1 || offset + 4 + length > data.Length)
    {
        return null;
    }

    consumed = 4 + length;
    return Encoding.UTF8.GetString(data, offset + 4, length - 1);
}

if (mode == "--timings")
{
    // Where the time goes when a report renders from its saved data, stage by stage.
    var clock = System.Diagnostics.Stopwatch.StartNew();
    long Lap()
    {
        long ms = clock.ElapsedMilliseconds;
        clock.Restart();
        return ms;
    }

    long memory = GC.GetTotalMemory(false);
    RptDefinition definition = RptDefinition.Read(path);
    Console.WriteLine($"definition      {Lap(),8} ms");
    DataTable? table = SavedDataReader.ReadTable(path);
    Console.WriteLine($"saved rows      {Lap(),8} ms  {table?.Rows.Count ?? 0:N0} rows, {table?.Columns.Count ?? 0} columns");
    if (table is not null)
    {
        SavedDataReader.ApplyFieldTypes(table, definition);
    }

    Console.WriteLine($"field types     {Lap(),8} ms");
    IReadOnlyList<PlacedPage> placed = RptPageLayout.PlacePages(definition, table?.Rows.Count ?? 1, definition.PageSetup, table);
    Console.WriteLine($"layout          {Lap(),8} ms  {placed.Count:N0} pages, {placed.Sum(p => p.Objects.Count):N0} objects");
    byte[] pdf = RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = table, DataIsSelected = true });
    Console.WriteLine($"render (all)    {Lap(),8} ms  {pdf.Length:N0} bytes");
    Console.WriteLine($"memory          {(GC.GetTotalMemory(false) - memory) / 1048576,8} MB held, peak working set {Environment.WorkingSet / 1048576} MB");
    return 0;
}

if (mode == "--pdf")
{
    RptDefinition definition = RptDefinition.Read(path);
    string output = args.Length > 2 ? args[2] : "page1.pdf";
    DataTable? table = args.Length > 3
        ? (args[3] == "saved" ? SavedDataReader.ReadTable(path, definition) : LoadTable(args[3]))
        : null;
    // RPT_PRINT_TIME (ISO 8601) fixes what Print Date and Print Time show, as parity does to
    // match a Crystal PDF exported on another day.
    DateTime? printTime = DateTime.TryParse(Environment.GetEnvironmentVariable("RPT_PRINT_TIME"),
        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime fixedTime)
        ? fixedTime
        : null;
    byte[] pdf = RptPdfRenderer.RenderPages(definition, new RptRenderOptions { Data = table, PrintTime = printTime, DataIsSelected = args.Length > 3 && args[3] == "saved" });
    File.WriteAllBytes(output, pdf);
    int pages = System.Text.RegularExpressions.Regex.Count(System.Text.Encoding.Latin1.GetString(pdf), "/Type /Page ");
    Console.WriteLine($"wrote {output}: {pages} page(s){(table is null ? "" : $", {table.Rows.Count} data rows")}");
    return 0;
}

string streamArg = args.Length > 2 ? args[2] : throw new ArgumentException("Missing stream name.");
CompoundFileEntry? stream = file.Find(streamArg);
if (stream is null)
{
    Console.Error.WriteLine($"No unique stream named '{streamArg}'. Candidates:");
    foreach (CompoundFileEntry entry in file.Entries.Where(e => e.Path.Contains(streamArg, StringComparison.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("  " + entry);
    }

    return 3;
}

byte[] data = file.ReadStream(stream);
switch (mode)
{
    case "--dump":
        File.WriteAllBytes(args[3], data);
        Console.WriteLine($"wrote {data.Length:N0} bytes to {args[3]}");
        break;

    case "--strings":
    {
        int min = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 6;
        foreach ((int offset, string kind, string text) in Strings.Scan(data, min))
        {
            Console.WriteLine($"{offset:x8} {kind} {text}");
        }

        break;
    }

    case "--hex":
    {
        int offset = int.Parse(args[3], CultureInfo.InvariantCulture);
        int length = int.Parse(args[4], CultureInfo.InvariantCulture);
        Hex.Dump(data.AsSpan(offset, Math.Min(length, data.Length - offset)), offset);
        break;
    }

    case "--analyze":
        Analysis.Report(stream.Path, data);
        break;

    case "--decode":
    {
        byte[] decoded = Payload(data);
        string outFile = args.Length > 3 ? args[3] : "contents-decoded.bin";
        File.WriteAllBytes(outFile, decoded);
        Console.WriteLine($"decoded {decoded.Length:N0} bytes to {outFile}");
        break;
    }

    case "--tags":
    {
        byte[] payload = Payload(data);
        Console.WriteLine($"payload {payload.Length:N0} bytes");
        foreach (TslvRecord record in Tslv.Read(payload))
        {
            string schema = record.HasSchema ? record.Schema.ToString(CultureInfo.InvariantCulture) : "-";
            Console.WriteLine($"{record.Offset:x6}  tag {record.Tag:x4}  schema {schema,5}  len {record.Data.Length,8:N0}  {Preview(record.Data)}");
        }

        break;
    }

    case "--records":
    {
        byte[] payload = Payload(data);
        int count = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 10;
        int skip = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 0;
        foreach (TslvRecord record in Tslv.Read(payload).Skip(skip).Take(count))
        {
            Console.WriteLine($"@{record.Offset:x6}  tag {record.Tag:x4}  schema {(record.HasSchema ? record.Schema : -1)}  len {record.Data.Length}");
            Hex.Dump(record.Data.AsSpan(0, Math.Min(record.Data.Length, 80)), 0);
        }

        break;
    }

    case "--at":
    {
        byte[] payload = Payload(data);
        int offset = int.Parse(args[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        TslvRecord record = Tslv.Read(payload).Last(r => r.Offset <= offset);
        Console.WriteLine($"@{record.Offset:x6}  tag {record.Tag:x4}  schema {(record.HasSchema ? record.Schema : -1)}  len {record.Data.Length}");
        Hex.Dump(record.Data, 0);
        if (Tslv.TryReadNested(record.Data, out IReadOnlyList<TslvRecord> nested))
        {
            Console.WriteLine("nested:");
            foreach (TslvRecord child in nested)
            {
                Console.WriteLine($"  @{child.Offset:x4}  tag {child.Tag:x4}  schema {(child.HasSchema ? child.Schema : -1)}  len {child.Data.Length}  {Preview(child.Data)}");
            }
        }

        break;
    }

    case "--try":
    {
        // Tries every combination of known key, IV source and starting offset, looking for
        // one that yields a valid zlib stream (or at least a suspiciously low entropy).
        var ivs = new List<(string Name, byte[] Iv)>();
        CompoundFileEntry? contentsEntry = file.Find("Contents");
        if (contentsEntry is not null)
        {
            ivs.Add(("contents-iv", ContentsCodec.ExtractIv(file.ReadStream(contentsEntry))));
        }

        CompoundFileEntry? qeEntry = file.Find("QESession");
        if (qeEntry is not null)
        {
            byte[] qe = file.ReadStream(qeEntry);
            if (QeSessionCodec.IsQeSession(qe))
            {
                ivs.Add(("qesession-iv", qe[QeSessionCodec.IvOffset..QeSessionCodec.CiphertextOffset].ToArray()));
            }
        }

        if (data.Length >= 16)
        {
            ivs.Add(("first16", data[..16]));
            byte[] flipped = data[..16].ToArray();
            for (int i = 0; i < flipped.Length; i++)
            {
                flipped[i] ^= 0xFF;
            }

            ivs.Add(("first16-xor-ff", flipped));
        }

        (string Name, byte[] Key)[] keys = [("contents-key", ContentsCodec.AesKey), ("qesession-key", QeSessionCodec.AesKey)];
        foreach ((string keyName, byte[] key) in keys)
        {
            foreach ((string ivName, byte[] iv) in ivs)
            {
                foreach (int offset in new[] { 0, 16, 34 })
                {
                    if (data.Length <= offset)
                    {
                        continue;
                    }

                    byte[] plain = CrystalAes.DecryptCfb128(key, iv, data.AsSpan(offset));
                    double entropy = Analysis.Entropy(plain);
                    if (ContentsCodec.TryInflate(plain, out byte[]? inflated) && inflated is not null)
                    {
                        Console.WriteLine($"INFLATED      key={keyName} iv={ivName} offset={offset} -> {inflated.Length:N0} bytes  {Preview(inflated)}");
                    }
                    else
                    {
                        Console.WriteLine($"{(entropy < 7.5 ? "low-entropy " : "no          ")} key={keyName} iv={ivName} offset={offset} entropy={entropy:F2}");
                    }
                }
            }
        }

        break;
    }

    case "--tree":
    {
        byte[] payload = Payload(data);
        int maxDepth = args.Length > 3 ? int.Parse(args[3], CultureInfo.InvariantCulture) : 4;
        int maxNodes = args.Length > 4 ? int.Parse(args[4], CultureInfo.InvariantCulture) : 200;
        int printed = 0;
        void Print(IReadOnlyList<TslvNode> nodes, int depth)
        {
            foreach (TslvNode node in nodes)
            {
                if (printed++ >= maxNodes)
                {
                    return;
                }

                TslvRecord r = node.Record;
                string schema = r.HasSchema ? r.Schema.ToString(CultureInfo.InvariantCulture) : "-";
                Console.WriteLine($"{new string(' ', depth * 2)}{r.Offset:x6}  tag {r.Tag:x4}  schema {schema,5}  len {r.Data.Length,7:N0}  {Preview(r.Data)}");
                if (depth + 1 < maxDepth)
                {
                    Print(node.Children, depth + 1);
                }
            }
        }

        Print(Tslv.ReadTree(payload), 0);
        break;
    }

    case "--decrypt":
    {
        // Uses the IV stored in another stream (normally Contents) and shows the result
        // before and after an inflate attempt.
        string ivSource = args[3];
        CompoundFileEntry? source = file.Find(ivSource);
        if (source is null)
        {
            Console.Error.WriteLine($"No unique stream named '{ivSource}' for the IV.");
            return 3;
        }

        byte[] contents = file.ReadStream(source);
        byte[] decrypted = ivSource.StartsWith("QESession", StringComparison.OrdinalIgnoreCase)
            ? QeSessionCodec.DecryptHeaderless(contents, data)
            : ContentsCodec.DecryptHeaderless(contents, data);
        string outFile = args.Length > 4 ? args[4] : "decrypted.bin";
        File.WriteAllBytes(outFile, decrypted);
        Console.WriteLine($"decrypted {decrypted.Length:N0} bytes to {outFile}, entropy {Analysis.Entropy(decrypted):F3}");
        Hex.Dump(decrypted.AsSpan(0, Math.Min(64, decrypted.Length)), 0);
        if (ContentsCodec.TryInflate(decrypted, out byte[]? inflated) && inflated is not null)
        {
            string inflatedFile = Path.ChangeExtension(outFile, ".inflated");
            File.WriteAllBytes(inflatedFile, inflated);
            Console.WriteLine($"inflated {inflated.Length:N0} bytes to {inflatedFile}");
            Hex.Dump(inflated.AsSpan(0, Math.Min(64, inflated.Length)), 0);
        }

        break;
    }

    case "--inflate":
    {
        int offset = int.Parse(args[3], CultureInfo.InvariantCulture);
        string kind = args.Length > 4 ? args[4] : "zlib";
        string outFile = args.Length > 5 ? args[5] : Path.ChangeExtension("inflated.bin", null) + ".bin";
        byte[]? inflated = kind switch
        {
            "zlib" => Analysis.TryInflateZlib(data, offset, int.MaxValue),
            "gzip" => Analysis.TryInflateGzip(data, offset, int.MaxValue),
            _ => Analysis.TryInflateRaw(data, offset, int.MaxValue),
        };
        if (inflated is null)
        {
            Console.Error.WriteLine($"No valid {kind} data at offset {offset}.");
            return 4;
        }

        File.WriteAllBytes(outFile, inflated);
        Console.WriteLine($"inflated {inflated.Length:N0} bytes to {outFile}");
        break;
    }

    default:
        Console.Error.WriteLine($"Unknown mode '{mode}'.");
        return 2;
}

return 0;

// Runs of printable UTF-16LE text in a saved record, for eyeballing cached values.
static IEnumerable<string> Utf16Strings(byte[] record)
{
    var text = new StringBuilder();
    for (int i = 0; i + 1 < record.Length; i += 2)
    {
        char c = (char)(record[i] | (record[i + 1] << 8));
        if (c is >= ' ' and <= '~' or >= '\u00a0' and <= '\u07ff')
        {
            text.Append(c);
        }
        else
        {
            if (text.Length >= 3)
            {
                yield return text.ToString();
            }

            text.Clear();
        }
    }

    if (text.Length >= 3)
    {
        yield return text.ToString();
    }
}

static string Preview(byte[] data)
{
    int printable = data.Take(48).Count(b => b is >= 0x20 and <= 0x7E or 0x09 or 0x0A);
    if (printable >= Math.Min(8, data.Length))
    {
        var text = new StringBuilder();
        foreach (byte b in data.AsSpan(0, Math.Min(64, data.Length)))
        {
            text.Append(b switch { 0x0A => ' ', >= 0x20 and <= 0x7E => (char)b, _ => '.' });
        }

        return text.ToString();
    }

    return Convert.ToHexString(data.AsSpan(0, Math.Min(16, data.Length)));
}

/// <summary>Loads a TSV or CSV file into a typed table: decimal columns when all values parse.</summary>
static DataTable LoadTable(string path)
{
    char separator = path.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
    string[] lines = File.ReadAllLines(path).Where(l => l.Length > 0).ToArray();
    string[] Split(string line) => line.Split(separator).Select(v => v.Trim().Trim('"')).ToArray();

    string[] headers = Split(lines[0]);
    headers[0] = headers[0].TrimStart('\uFEFF');
    string[][] rows = lines.Skip(1).Select(Split).ToArray();
    var table = new DataTable();
    for (int column = 0; column < headers.Length; column++)
    {
        // Codes such as "01304265045900" parse as numbers but are strings: a leading zero
        // (before a digit) keeps the column textual.
        bool numeric = rows.Length > 0 && rows.All(r => r[column].Length > 0
            && !(r[column].Length > 1 && r[column][0] == '0' && char.IsDigit(r[column][1]))
            && decimal.TryParse(r[column], NumberStyles.Number, CultureInfo.InvariantCulture, out _));
        table.Columns.Add(headers[column], numeric ? typeof(decimal) : typeof(string));
    }

    foreach (string[] row in rows)
    {
        object[] values = new object[headers.Length];
        for (int column = 0; column < headers.Length; column++)
        {
            values[column] = table.Columns[column].DataType == typeof(decimal)
                ? decimal.Parse(row[column], NumberStyles.Number, CultureInfo.InvariantCulture)
                : row[column];
        }

        table.Rows.Add(values);
    }

    return table;
}

internal static class Strings
{
    /// <summary>Finds runs of printable ASCII and UTF-16LE text.</summary>
    public static IEnumerable<(int Offset, string Kind, string Text)> Scan(byte[] data, int minLength)
    {
        var ascii = new StringBuilder();
        int asciiStart = 0;
        for (int i = 0; i <= data.Length; i++)
        {
            byte b = i < data.Length ? data[i] : (byte)0;
            if (b is >= 0x20 and <= 0x7E or 0x09)
            {
                if (ascii.Length == 0)
                {
                    asciiStart = i;
                }

                ascii.Append((char)b);
            }
            else
            {
                if (ascii.Length >= minLength)
                {
                    yield return (asciiStart, "a", ascii.ToString());
                }

                ascii.Clear();
            }
        }

        // UTF-16LE: printable characters separated by zero bytes.
        var wide = new StringBuilder();
        int wideStart = 0;
        for (int i = 0; i + 1 < data.Length; i += 2)
        {
            char c = (char)(data[i] | (data[i + 1] << 8));
            if (c is >= ' ' and <= '~' && data[i + 1] == 0)
            {
                if (wide.Length == 0)
                {
                    wideStart = i;
                }

                wide.Append(c);
            }
            else
            {
                if (wide.Length >= minLength)
                {
                    yield return (wideStart, "u", wide.ToString());
                }

                wide.Clear();
            }
        }

        if (wide.Length >= minLength)
        {
            yield return (wideStart, "u", wide.ToString());
        }
    }
}

internal static class Hex
{
    public static void Dump(ReadOnlySpan<byte> data, int baseOffset)
    {
        for (int i = 0; i < data.Length; i += 16)
        {
            ReadOnlySpan<byte> row = data.Slice(i, Math.Min(16, data.Length - i));
            var text = new StringBuilder();
            foreach (byte b in row)
            {
                text.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
            }

            Console.WriteLine($"{baseOffset + i:x8}  {string.Join(' ', row.ToArray().Select(b => b.ToString("x2"))),-47}  {text}");
        }
    }
}
