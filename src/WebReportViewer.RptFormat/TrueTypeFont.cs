using System.Buffers.Binary;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>
/// A TrueType font (one face of a .ttf, or of a .ttc collection) read enough to measure text,
/// to describe it in a PDF and to embed a subset of it.
/// </summary>
internal sealed class TrueTypeFont
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables;
    private readonly int _cmap;
    private readonly int _numberOfHMetrics;
    private readonly int _glyphCount;

    private TrueTypeFont(string path, byte[] data, Dictionary<string, (int, int)> tables)
    {
        Path = path;
        _data = data;
        _tables = tables;

        int head = Table("head").Offset;
        UnitsPerEm = U16(head + 18);
        BoundingBox = (S16(head + 36), S16(head + 38), S16(head + 40), S16(head + 42));
        MacStyle = U16(head + 44);
        IndexToLocFormat = S16(head + 50);
        _numberOfHMetrics = U16(Table("hhea").Offset + 34);
        int hheaAt = Table("hhea").Offset;
        int hheaHeight = S16(hheaAt + 4) - S16(hheaAt + 6) + S16(hheaAt + 8);
        _glyphCount = U16(Table("maxp").Offset + 4);

        if (_tables.TryGetValue("OS/2", out var os2))
        {
            int o = os2.Offset;
            FsType = U16(o + 8);
            FsSelection = U16(o + 62);
            WinAscent = U16(o + 74);
            WinDescent = U16(o + 76);
            CapHeight = U16(o) >= 2 && os2.Length >= 90 ? S16(o + 88) : 0;
        }
        else
        {
            int hhea = Table("hhea").Offset;
            WinAscent = S16(hhea + 4);
            WinDescent = -S16(hhea + 6);
        }

        // GDI's tmExternalLeading: what the hhea line spacing adds beyond the win metrics.
        ExternalLeading = Math.Max(0, hheaHeight - WinAscent - WinDescent);

        if (_tables.TryGetValue("post", out var post))
        {
            ItalicAngle = BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(post.Offset + 4)) / 65536.0;
        }

        Vdmx = ReadVdmx();
        _cmap = FindUnicodeCmap();
        (Family, Subfamily, PostScriptName) = ReadNames();
    }

    public string Path { get; }

    public string Family { get; }

    public string Subfamily { get; }

    public string PostScriptName { get; }

    public int UnitsPerEm { get; }

    public int WinAscent { get; }

    public int WinDescent { get; }

    /// <summary>The extra line spacing GDI reports as external leading, in font units.</summary>
    public int ExternalLeading { get; }

    public int CapHeight { get; }

    public double ItalicAngle { get; }

    public (int XMin, int YMin, int XMax, int YMax) BoundingBox { get; }

    public int IndexToLocFormat { get; }

    /// <summary>OS/2 fsType: embedding permissions.</summary>
    public int FsType { get; }

    public int FsSelection { get; }

    public int MacStyle { get; }

    public bool IsBold => (FsSelection & 0x20) != 0 || (MacStyle & 1) != 0;

    public bool IsItalic => (FsSelection & 0x01) != 0 || (MacStyle & 2) != 0;

    /// <summary>Whether the license lets the font be embedded in a document (not restricted, not bitmap-only).</summary>
    public bool CanEmbed => (FsType & 0x0002) == 0 && (FsType & 0x0200) == 0 && _tables.ContainsKey("glyf");

    /// <summary>The hinted vertical extents GDI uses, per pixels per em: (yMax, yMin) in pixels.</summary>
    public IReadOnlyDictionary<int, (int YMax, int YMin)> Vdmx { get; }

    /// <summary>Reads every face of a .ttf, .ttc or TrueType-flavoured .otf file.</summary>
    public static IReadOnlyList<TrueTypeFont> Load(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        var faces = new List<TrueTypeFont>();
        if (data.Length >= 12 && data.AsSpan(0, 4).SequenceEqual("ttcf"u8))
        {
            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8));
            for (int i = 0; i < count; i++)
            {
                if (TryRead(path, data, (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12 + 4 * i))) is { } face)
                {
                    faces.Add(face);
                }
            }
        }
        else if (TryRead(path, data, 0) is { } face)
        {
            faces.Add(face);
        }

        return faces;
    }

    /// <summary>
    /// Whether this is a symbol font (Wingdings and the like): its glyphs are reached by
    /// character code, through a symbol cmap at 0xF000 plus the code, not by Unicode.
    /// </summary>
    public bool IsSymbol { get; private set; }

    /// <summary>The glyph for a Unicode code point (a character code in a symbol font), or 0 (the missing glyph).</summary>
    public int GlyphOf(int codePoint)
    {
        if (_cmap < 0)
        {
            return 0;
        }

        if (IsSymbol && codePoint < 0x100)
        {
            codePoint |= 0xF000;
        }

        int format = U16(_cmap);
        if (format == 4)
        {
            int segments = U16(_cmap + 6) / 2;
            int ends = _cmap + 14;
            int starts = ends + 2 * segments + 2;
            int deltas = starts + 2 * segments;
            int rangeOffsets = deltas + 2 * segments;
            for (int s = 0; s < segments; s++)
            {
                if (codePoint > U16(ends + 2 * s))
                {
                    continue;
                }

                int start = U16(starts + 2 * s);
                if (codePoint < start)
                {
                    return 0;
                }

                int delta = S16(deltas + 2 * s);
                int rangeOffset = U16(rangeOffsets + 2 * s);
                if (rangeOffset == 0)
                {
                    return (codePoint + delta) & 0xFFFF;
                }

                int glyph = U16(rangeOffsets + 2 * s + rangeOffset + 2 * (codePoint - start));
                return glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
            }

            return 0;
        }

        if (format == 12)
        {
            int groups = (int)U32(_cmap + 12);
            for (int i = 0; i < groups; i++)
            {
                int at = _cmap + 16 + 12 * i;
                uint start = U32(at);
                uint end = U32(at + 4);
                if (codePoint >= start && codePoint <= end)
                {
                    return (int)(U32(at + 8) + (codePoint - start));
                }
            }
        }

        return 0;
    }

    /// <summary>A glyph's advance width in font units.</summary>
    public int AdvanceOf(int glyph)
    {
        int index = Math.Min(glyph, _numberOfHMetrics - 1);
        return U16(Table("hmtx").Offset + 4 * index);
    }

    /// <summary>Advance widths in 1000 units for WinAnsi codes 32-255.</summary>
    public short[] WinAnsiWidths() => _winAnsiWidths ??= ComputeWinAnsiWidths();

    private short[]? _winAnsiWidths;

    private short[] ComputeWinAnsiWidths()
    {
        var widths = new short[224];
        for (int code = 32; code < 256; code++)
        {
            int glyph = GlyphOf(CrystalFontMetrics.FromWinAnsi(code));
            widths[code - 32] = (short)Math.Round(AdvanceOf(glyph) * 1000.0 / UnitsPerEm);
        }

        return widths;
    }

    /// <summary>
    /// A copy of the font that keeps only the outlines of the glyphs for the given WinAnsi
    /// codes (and the components they are built from); every other glyph is left empty, so
    /// glyph numbers do not change. Tables a PDF viewer does not need are dropped.
    /// </summary>
    public byte[] Subset(IEnumerable<int> winAnsiCodes)
    {
        var keep = new HashSet<int> { 0 };
        foreach (int code in winAnsiCodes)
        {
            keep.Add(GlyphOf(CrystalFontMetrics.FromWinAnsi(code)));
        }

        var (glyfOffset, glyfLength) = Table("glyf");
        int locaOffset = Table("loca").Offset;
        int GlyphStart(int g) => IndexToLocFormat == 0 ? U16(locaOffset + 2 * g) * 2 : (int)U32(locaOffset + 4 * g);

        // Composite glyphs name their components: keep those too.
        var pending = new Stack<int>(keep);
        while (pending.Count > 0)
        {
            int g = pending.Pop();
            if (g >= _glyphCount)
            {
                continue;
            }

            int start = GlyphStart(g);
            int end = GlyphStart(g + 1);
            if (end - start < 10 || S16(glyfOffset + start) >= 0)
            {
                continue;
            }

            int at = glyfOffset + start + 10;
            while (true)
            {
                int flags = U16(at);
                int component = U16(at + 2);
                if (keep.Add(component))
                {
                    pending.Push(component);
                }

                at += 4 + ((flags & 0x0001) != 0 ? 4 : 2);
                at += (flags & 0x0008) != 0 ? 2 : (flags & 0x0040) != 0 ? 4 : (flags & 0x0080) != 0 ? 8 : 0;
                if ((flags & 0x0020) == 0)
                {
                    break;
                }
            }
        }

        using var glyf = new MemoryStream();
        var loca = new byte[4 * (_glyphCount + 1)];
        for (int g = 0; g < _glyphCount; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4 * g), (uint)glyf.Length);
            if (keep.Contains(g))
            {
                int start = GlyphStart(g);
                int end = Math.Min(GlyphStart(g + 1), glyfLength);
                if (end > start)
                {
                    glyf.Write(_data, glyfOffset + start, end - start);
                    while (glyf.Length % 4 != 0)
                    {
                        glyf.WriteByte(0);
                    }
                }
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(loca.AsSpan(4 * _glyphCount), (uint)glyf.Length);

        byte[] head = TableBytes("head");
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1); // long loca offsets
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0); // checkSumAdjustment, set below

        var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["head"] = head,
            ["glyf"] = glyf.ToArray(),
            ["loca"] = loca,
        };
        foreach (string tag in new[] { "cmap", "cvt ", "fpgm", "hhea", "hmtx", "maxp", "name", "OS/2", "post", "prep" })
        {
            if (_tables.ContainsKey(tag))
            {
                tables[tag] = TableBytes(tag);
            }
        }

        byte[] font = WriteSfnt(tables, out int headAt);
        uint adjustment = 0xB1B0AFBA - Checksum(font);
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headAt + 8), adjustment);
        return font;
    }

    private static byte[] WriteSfnt(SortedDictionary<string, byte[]> tables, out int headAt)
    {
        int count = tables.Count;
        int entrySelector = (int)Math.Floor(Math.Log2(count));
        int searchRange = (1 << entrySelector) * 16;
        int offset = 12 + 16 * count;
        using var output = new MemoryStream();
        var header = new byte[offset];
        BinaryPrimitives.WriteUInt32BigEndian(header, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(6), (ushort)searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), (ushort)(count * 16 - searchRange));
        headAt = 0;
        int i = 0;
        foreach ((string tag, byte[] data) in tables)
        {
            int entry = 12 + 16 * i++;
            Encoding.ASCII.GetBytes(tag, header.AsSpan(entry));
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(entry + 4), Checksum(data));
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(entry + 8), (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(entry + 12), (uint)data.Length);
            if (tag == "head")
            {
                headAt = offset;
            }

            offset += (data.Length + 3) & ~3;
        }

        output.Write(header);
        foreach (byte[] data in tables.Values)
        {
            output.Write(data);
            for (int pad = data.Length; pad % 4 != 0; pad++)
            {
                output.WriteByte(0);
            }
        }

        return output.ToArray();
    }

    private static uint Checksum(byte[] data)
    {
        uint sum = 0;
        for (int i = 0; i < data.Length; i += 4)
        {
            uint word = 0;
            for (int j = 0; j < 4; j++)
            {
                word = (word << 8) | (i + j < data.Length ? data[i + j] : 0u);
            }

            sum += word;
        }

        return sum;
    }

    private static TrueTypeFont? TryRead(string path, byte[] data, int offset)
    {
        try
        {
            if (offset < 0 || offset + 12 > data.Length)
            {
                return null;
            }

            int count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 4));
            var tables = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                int entry = offset + 12 + 16 * i;
                string tag = Encoding.ASCII.GetString(data, entry, 4);
                int tableOffset = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(entry + 8));
                int length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(entry + 12));
                if (tableOffset >= 0 && length >= 0 && (long)tableOffset + length <= data.Length)
                {
                    tables[tag] = (tableOffset, length);
                }
            }

            foreach (string required in new[] { "head", "hhea", "hmtx", "maxp", "cmap" })
            {
                if (!tables.ContainsKey(required))
                {
                    return null;
                }
            }

            return new TrueTypeFont(path, data, tables);
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private Dictionary<int, (int, int)> ReadVdmx()
    {
        var vdmx = new Dictionary<int, (int, int)>();
        if (!_tables.TryGetValue("VDMX", out var table))
        {
            return vdmx;
        }

        int v = table.Offset;
        int ratios = U16(v + 4);
        for (int i = 0; i < ratios; i++)
        {
            int charSet = _data[v + 6 + 4 * i];
            int x = _data[v + 7 + 4 * i];
            int yStart = _data[v + 8 + 4 * i];
            int yEnd = _data[v + 9 + 4 * i];
            // The group for a 1:1 aspect ratio, or the catch-all (0:0) one.
            if (!(x == 0 || (x == 1 && yStart <= 1 && yEnd >= 1)) && charSet != 0)
            {
                continue;
            }

            int group = v + U16(v + 6 + 4 * ratios + 2 * i);
            int records = U16(group);
            for (int r = 0; r < records; r++)
            {
                int at = group + 4 + 6 * r;
                vdmx[U16(at)] = (S16(at + 2), S16(at + 4));
            }

            break;
        }

        return vdmx;
    }

    private int FindUnicodeCmap()
    {
        int cmap = Table("cmap").Offset;
        int count = U16(cmap + 2);
        int best = -1, symbol = -1;
        for (int i = 0; i < count; i++)
        {
            int platform = U16(cmap + 4 + 8 * i);
            int encoding = U16(cmap + 6 + 8 * i);
            int at = cmap + (int)U32(cmap + 8 + 8 * i);
            if (platform == 3 && encoding == 10 && U16(at) == 12)
            {
                return at;
            }

            if ((platform == 3 && encoding == 1) || platform == 0)
            {
                if (U16(at) is 4 or 12)
                {
                    best = at;
                }
            }
            else if (platform == 3 && encoding == 0 && U16(at) == 4)
            {
                symbol = at;
            }
        }

        IsSymbol = best < 0 && symbol >= 0;
        return best >= 0 ? best : symbol;
    }

    private (string Family, string Subfamily, string PostScriptName) ReadNames()
    {
        if (!_tables.TryGetValue("name", out var table))
        {
            return ("", "", "");
        }

        int name = table.Offset;
        int count = U16(name + 2);
        int strings = name + U16(name + 4);
        var found = new Dictionary<int, string>();
        for (int i = 0; i < count; i++)
        {
            int record = name + 6 + 12 * i;
            int platform = U16(record);
            int language = U16(record + 4);
            int id = U16(record + 6);
            int length = U16(record + 8);
            int offset = U16(record + 10);
            if (id is not (1 or 2 or 6) || strings + offset + length > _data.Length)
            {
                continue;
            }

            if (platform == 3 && (language == 0x0409 || !found.ContainsKey(id)))
            {
                found[id] = Encoding.BigEndianUnicode.GetString(_data, strings + offset, length);
            }
            else if (platform == 1 && !found.ContainsKey(id))
            {
                found[id] = Encoding.Latin1.GetString(_data, strings + offset, length);
            }
        }

        return (found.GetValueOrDefault(1, ""), found.GetValueOrDefault(2, ""), found.GetValueOrDefault(6, ""));
    }

    private (int Offset, int Length) Table(string tag) =>
        _tables.TryGetValue(tag, out var table) ? table : throw new InvalidDataException($"The font has no '{tag}' table.");

    private byte[] TableBytes(string tag)
    {
        var (offset, length) = Table(tag);
        return _data.AsSpan(offset, length).ToArray();
    }

    private int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(at));

    private int S16(int at) => BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(at));

    private uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(at));
}
