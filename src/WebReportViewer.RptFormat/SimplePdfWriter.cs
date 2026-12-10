using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Writes a minimal PDF of one or more pages: text in embedded TrueType or standard fonts,
/// lines, rectangles and images.
/// </summary>
internal sealed class SimplePdfWriter
{
    private readonly double _width;
    private readonly double _height;
    private readonly List<StringBuilder> _pages = [];
    private readonly List<(byte[] Data, int Width, int Height, bool Jpeg)> _images = [];
    private readonly Dictionary<byte[], (int Number, int Width, int Height)> _imagesBySource = new(ReferenceEqualityComparer.Instance);
    private readonly List<(CrystalFont Font, HashSet<int> Codes)> _fonts = [];
    private readonly Dictionary<object, int> _fontIndex = [];
    private StringBuilder _content;

    public SimplePdfWriter(double width, double height)
    {
        _width = width;
        _height = height;
        _content = NewContent();
        _pages.Add(_content);
    }

    /// <summary>How many pages have been written.</summary>
    public int PageCount => _pages.Count;

    /// <summary>Starts a new page; later text and lines go on it.</summary>
    public void NewPage()
    {
        _content = NewContent();
        _pages.Add(_content);
    }

    /// <summary>
    /// Draws one line of text at the font's glyph size. (x, y) is the baseline, in points from
    /// the bottom-left. An installed font is embedded (only the characters used); otherwise
    /// the standard Helvetica, Times or Courier font stands in.
    /// </summary>
    public void Text(double x, double y, CrystalFont font, string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        object key = font.Embedded is { } embedded ? embedded : font.Family * 4 + font.Style;
        if (!_fontIndex.TryGetValue(key, out int index))
        {
            index = _fonts.Count;
            _fontIndex[key] = index;
            _fonts.Add((font, []));
        }

        foreach (char c in text)
        {
            _fonts[index].Codes.Add(CrystalFontMetrics.ToWinAnsi(c));
        }

        _content.Append(CultureInfo.InvariantCulture, $"BT /F{index + 1} {font.GlyphSize:0.##} Tf {x:0.##} {y:0.##} Td ({Escape(text)}) Tj ET\n");
    }

    /// <summary>Draws a horizontal rule.</summary>
    public void Line(double x1, double y, double x2)
    {
        _content.Append(CultureInfo.InvariantCulture, $"{x1:0.##} {y:0.##} m {x2:0.##} {y:0.##} l S\n");
    }

    /// <summary>Draws a line between two points.</summary>
    public void Line(double x1, double y1, double x2, double y2)
    {
        _content.Append(CultureInfo.InvariantCulture, $"{x1:0.##} {y1:0.##} m {x2:0.##} {y2:0.##} l S\n");
    }

    /// <summary>Draws the outline of a rectangle, in points from the bottom-left.</summary>
    public void Rectangle(double x, double y, double width, double height)
    {
        _content.Append(CultureInfo.InvariantCulture, $"{x:0.##} {y:0.##} {width:0.##} {height:0.##} re S\n");
    }

    /// <summary>Starts a clipping region; drawing outside it is hidden until <see cref="Restore"/>.</summary>
    public void Clip(double x, double y, double width, double height)
    {
        _content.Append(CultureInfo.InvariantCulture, $"q {x:0.##} {y:0.##} {width:0.##} {height:0.##} re W n\n");
    }

    /// <summary>
    /// Sets the pen for the strokes that follow, until <see cref="Restore"/>: its width in
    /// points (0 is the thinnest line the device can draw) and its dash pattern, as on and
    /// off lengths in points (none for a solid line).
    /// </summary>
    public void Pen(double width, params double[] dash)
    {
        string pattern = string.Join(" ", dash.Select(d => d.ToString("0.##", CultureInfo.InvariantCulture)));
        _content.Append(CultureInfo.InvariantCulture, $"q {width:0.##} w [{pattern}] 0 d\n");
    }

    /// <summary>Ends the last clipping region or pen.</summary>
    public void Restore()
    {
        _content.Append("Q\n");
    }

    /// <summary>
    /// Registers an image and returns its number. Raw data is 8-bit RGB rows; JPEG data is
    /// passed through as-is.
    /// </summary>
    public int AddImage(byte[] data, int width, int height, bool jpeg)
    {
        _images.Add((data, width, height, jpeg));
        return _images.Count;
    }

    /// <summary>
    /// Registers the image decoded from <paramref name="source"/> once: a logo on every page
    /// is stored once and drawn many times.
    /// </summary>
    public int AddImage(byte[] source, byte[] data, int width, int height, bool jpeg)
    {
        int number = AddImage(data, width, height, jpeg);
        _imagesBySource[source] = (number, width, height);
        return number;
    }

    /// <summary>The image already registered for <paramref name="source"/>, if any.</summary>
    public bool TryGetImage(byte[] source, out int number, out int width, out int height)
    {
        bool found = _imagesBySource.TryGetValue(source, out var image);
        (number, width, height) = image;
        return found;
    }

    /// <summary>Draws a registered image into the box, in points.</summary>
    public void Image(int number, double x, double y, double width, double height)
    {
        _content.Append(CultureInfo.InvariantCulture, $"q {width:0.##} 0 0 {height:0.##} {x:0.##} {y:0.##} cm /Im{number} Do Q\n");
    }

    public byte[] Build()
    {
        byte[][] contents = _pages.Select(p => Encoding.ASCII.GetBytes(p.ToString())).ToArray();

        // Object numbers: 1 catalog, 2 page tree, then the fonts (one object for a standard
        // font, three for an embedded one), then (page, content) pairs, then one object per image.
        var objects = new List<(string Dictionary, byte[]? Stream)>
        {
            ("<< /Type /Catalog /Pages 2 0 R >>", null),
            ("", null), // the page tree, filled in below
        };
        var fontResources = new StringBuilder();
        for (int i = 0; i < _fonts.Count; i++)
        {
            fontResources.Append(CultureInfo.InvariantCulture, $"/F{i + 1} {AddFont(objects, i)} 0 R ");
        }

        int firstPage = objects.Count + 1;
        int firstImage = firstPage + contents.Length * 2;
        string xobjects = _images.Count == 0
            ? ""
            : " /XObject << " + string.Join(" ", _images.Select((_, i) => $"/Im{i + 1} {firstImage + i} 0 R")) + " >>";
        objects[1] = (FormattableString.Invariant($"<< /Type /Pages /Kids [{string.Join(" ", contents.Select((_, i) => $"{firstPage + i * 2} 0 R"))}] /Count {contents.Length} >>"), null);
        for (int i = 0; i < contents.Length; i++)
        {
            objects.Add((FormattableString.Invariant($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {_width:0.##} {_height:0.##}] /Resources << /Font << {fontResources}>>{xobjects} >> /Contents {firstPage + 1 + i * 2} 0 R >>"), null));
            objects.Add(("<< /Filter /FlateDecode >>", Deflate(contents[i])));
        }

        foreach ((byte[] data, int width, int height, bool jpeg) in _images)
        {
            string header = FormattableString.Invariant($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8");
            objects.Add(jpeg
                ? (header + " /Filter /DCTDecode >>", data)
                : (header + " /Filter /FlateDecode >>", Deflate(data)));
        }

        using var pdf = new MemoryStream();
        using var writer = new StreamWriter(pdf, Encoding.ASCII, leaveOpen: true) { NewLine = "\n" };
        writer.WriteLine("%PDF-1.4");
        writer.Flush();

        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(pdf.Position);
            writer.WriteLine($"{i + 1} 0 obj");
            if (objects[i].Stream is { } stream)
            {
                string dictionary = objects[i].Dictionary;
                if (dictionary.Length > 0)
                {
                    // Keep the object's own entries and add the stream length.
                    int end = dictionary.LastIndexOf(">>", StringComparison.Ordinal);
                    writer.WriteLine(FormattableString.Invariant($"{dictionary[..end]}/Length {stream.Length} >>"));
                }
                else
                {
                    writer.WriteLine(FormattableString.Invariant($"<< /Length {stream.Length} >>"));
                }

                writer.WriteLine("stream");
                writer.Flush();
                pdf.Write(stream);
                writer.WriteLine();
                writer.WriteLine("endstream");
            }
            else
            {
                writer.WriteLine(objects[i].Dictionary);
            }

            writer.WriteLine("endobj");
            writer.Flush();
        }

        long xref = pdf.Position;
        writer.WriteLine("xref");
        writer.WriteLine($"0 {objects.Count + 1}");
        writer.WriteLine("0000000000 65535 f ");
        foreach (long offset in offsets)
        {
            writer.WriteLine(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n ");
        }

        writer.WriteLine("trailer");
        writer.WriteLine($"<< /Size {objects.Count + 1} /Root 1 0 R >>");
        writer.WriteLine("startxref");
        writer.WriteLine(xref.ToString(CultureInfo.InvariantCulture));
        writer.WriteLine("%%EOF");
        writer.Flush();
        return pdf.ToArray();
    }

    private static readonly string[] BaseFonts =
    [
        "Helvetica", "Helvetica-Bold", "Helvetica-Oblique", "Helvetica-BoldOblique",
        "Times-Roman", "Times-Bold", "Times-Italic", "Times-BoldItalic",
        "Courier", "Courier-Bold", "Courier-Oblique", "Courier-BoldOblique",
    ];

    /// <summary>Adds the objects of one font and returns the number of its font dictionary.</summary>
    private int AddFont(List<(string Dictionary, byte[]? Stream)> objects, int index)
    {
        (CrystalFont font, HashSet<int> codes) = _fonts[index];
        if (font.Embedded is not { } file)
        {
            // The widths are the ones text was measured with (Arial, Times New Roman and
            // Courier New, which match the standard fonts), so placement holds in any viewer.
            int standard = font.Family * 4 + font.Style;
            objects.Add(($"<< /Type /Font /Subtype /Type1 /BaseFont /{BaseFonts[standard]} /Encoding /WinAnsiEncoding /FirstChar 32 /LastChar 255 /Widths [{string.Join(" ", CrystalFontMetrics.WidthsOf(standard))}] >>", null));
            return objects.Count;
        }

        // A subset tag (six capitals) marks that only some glyphs are embedded.
        string tag = new(Enumerable.Range(0, 6).Select(k => (char)('A' + (index / (int)Math.Pow(26, k)) % 26)).Reverse().ToArray());
        string name = tag + "+" + PdfName(file.PostScriptName.Length > 0 ? file.PostScriptName : file.Family);
        double scale = 1000.0 / file.UnitsPerEm;
        int Scaled(int units) => (int)Math.Round(units * scale);
        var box = file.BoundingBox;
        // Nonsymbolic (or symbolic, for a symbol font, which is then read by its own cmap), italic.
        int flags = (file.IsSymbol ? 4 : 32) | (file.ItalicAngle != 0 || file.IsItalic ? 64 : 0);
        string encoding = file.IsSymbol ? "" : " /Encoding /WinAnsiEncoding";
        byte[] subset = file.Subset(codes);

        objects.Add((FormattableString.Invariant($"<< /Length1 {subset.Length} /Filter /FlateDecode >>"), Deflate(subset)));
        int fontFile = objects.Count;
        objects.Add((FormattableString.Invariant(
            $"<< /Type /FontDescriptor /FontName /{name} /Flags {flags} /FontBBox [{Scaled(box.XMin)} {Scaled(box.YMin)} {Scaled(box.XMax)} {Scaled(box.YMax)}] /ItalicAngle {file.ItalicAngle:0.##} /Ascent {Scaled(file.WinAscent)} /Descent {-Scaled(file.WinDescent)} /CapHeight {Scaled(file.CapHeight > 0 ? file.CapHeight : file.WinAscent)} /StemV {(font.Bold ? 120 : 80)} /FontFile2 {fontFile} 0 R >>"), null));
        int descriptor = objects.Count;
        objects.Add((FormattableString.Invariant(
            $"<< /Type /Font /Subtype /TrueType /BaseFont /{name} /FirstChar 32 /LastChar 255 /Widths [{string.Join(" ", file.WinAnsiWidths())}]{encoding} /FontDescriptor {descriptor} 0 R >>"), null));
        return objects.Count;
    }

    /// <summary>A PDF name token: printable ASCII without delimiters, others as #xx.</summary>
    private static string PdfName(string value)
    {
        var name = new StringBuilder();
        foreach (char c in value)
        {
            if (c is > ' ' and < (char)0x7F && "()<>[]{}/%#".IndexOf(c) < 0)
            {
                name.Append(c);
            }
            else if (c < 0x100 && c != ' ')
            {
                name.Append(CultureInfo.InvariantCulture, $"#{(int)c:X2}");
            }
        }

        return name.ToString();
    }

    private static StringBuilder NewContent()
    {
        var content = new StringBuilder();
        content.AppendLine("0 0 0 RG 0 0 0 rg");
        return content;
    }

    // zlib-deflates pixel data for the PDF FlateDecode filter.
    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            switch (c)
            {
                case '(': escaped.Append("\\("); break;
                case ')': escaped.Append("\\)"); break;
                case '\\': escaped.Append("\\\\"); break;
                default:
                    int code = CrystalFontMetrics.ToWinAnsi(c);
                    if (code < 0x80)
                    {
                        escaped.Append((char)code);
                    }
                    else
                    {
                        // Content streams are written as ASCII: other WinAnsi bytes go in octal.
                        escaped.Append('\\').Append(Convert.ToString(code, 8));
                    }

                    break;
            }
        }

        return escaped.ToString();
    }
}
