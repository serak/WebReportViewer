namespace WebReportViewer.RptFormat;

/// <summary>
/// A report font resolved to the metrics Crystal lays it out with. See
/// <see cref="CrystalFontMetrics"/> for where the numbers come from.
/// </summary>
internal sealed class CrystalFont
{
    private readonly short[] _widths;
    private readonly int[] _layoutWidths;

    internal CrystalFont(int family, int style, double size, double glyphSize, int ascent, int lineHeight, int linePitch, short[] widths, int[] layoutWidths, TrueTypeFont? embedded = null)
    {
        _layoutWidths = layoutWidths;
        LinePitch = linePitch;
        Size = size;
        Embedded = embedded;
        Family = family;
        Style = style;
        GlyphSize = glyphSize;
        Ascent = ascent;
        LineHeight = lineHeight;
        _widths = widths;
    }

    /// <summary>The installed font to embed, or null to draw with a standard PDF font.</summary>
    public TrueTypeFont? Embedded { get; }

    /// <summary>
    /// The standard PDF font family used when nothing is embedded: 0 for sans serif (drawn as
    /// Helvetica), 1 for Times, 2 for Courier.
    /// </summary>
    public int Family { get; }

    /// <summary>0 regular, 1 bold, 2 italic, 3 bold italic.</summary>
    public int Style { get; }

    public bool Bold => Style is 1 or 3;

    public bool Italic => Style is 2 or 3;

    /// <summary>The nominal size, in points, as the report states it.</summary>
    public double Size { get; }

    /// <summary>The size glyphs are drawn at, in points: smaller than the nominal size.</summary>
    public double GlyphSize { get; }

    /// <summary>From the top of a line to its baseline, in twips.</summary>
    public int Ascent { get; }

    /// <summary>The height of one line, in twips.</summary>
    public int LineHeight { get; }

    /// <summary>
    /// How far each wrapped line sits below the one before, in twips. Crystal steps lines on
    /// the screen's 96-dpi grid, so this is a whole number of pixels (15 twips each) and a
    /// little more than <see cref="LineHeight"/>.
    /// </summary>
    public int LinePitch { get; }

    /// <summary>The advance width of the text, in points.</summary>
    public double Width(string text)
    {
        long units = 0;
        foreach (char c in text)
        {
            units += _widths[CrystalFontMetrics.ToWinAnsi(c) - 32];
        }

        return units * GlyphSize / 1000.0;
    }

    /// <summary>
    /// The width Crystal breaks lines with, in points. It measures the font whose em is the
    /// nominal size on the 96-dpi screen, each advance a whole pixel, and only draws it
    /// smaller, so a line can wrap although its drawn width would fit the box.
    /// </summary>
    public double LayoutWidth(string text)
    {
        long twips = 0;
        foreach (char c in text)
        {
            twips += _layoutWidths[CrystalFontMetrics.ToWinAnsi(c) - 32];
        }

        return twips / 20.0;
    }
}

/// <summary>
/// Font metrics that reproduce how Crystal Reports sizes and places text. Crystal measures in
/// twips with GDI, and its output shows two separate measurements of a font of size S points:
/// <list type="bullet">
/// <item>Glyphs are drawn, and advance, as a GDI font of <em>cell</em> height S (a positive
/// lfHeight of S x 20 at one device pixel per twip). Its em is smaller than S: Arial 10 is
/// drawn at 8.95 pt, Arial Bold 10 at 8.75 pt.</item>
/// <item>A line's baseline sits the ascent of a GDI font of <em>em</em> height S (a negative
/// lfHeight) below its top, measured on a 600-dpi printer: 178 twips for Arial 10, 185 for
/// Arial Bold 10. That font's height is the line height (221 and 230 twips).</item>
/// </list>
/// The values are tabulated from GDI by tools/gen-font-metrics.py, so rendering gives the same
/// result on any OS. Faces other than Times and Courier use the Arial metrics.
/// </summary>
internal static partial class CrystalFontMetrics
{
    /// <summary>
    /// Resolves a report font. An installed face is embedded and measured with its own
    /// metrics (exactly, through GDI, on Windows); any other face uses the Arial, Times or
    /// Courier table and a standard PDF font. A size of 0 or less is treated as 10 pt.
    /// </summary>
    public static CrystalFont Resolve(string? face, double points, bool bold, bool italic)
    {
        int style = (bold ? 1 : 0) + (italic ? 2 : 0);
        double twips = (points > 0 ? points : 10) * 20;
        int family = FamilyOf(face);

        if (FontLibrary.Find(face, bold, italic) is { } file)
        {
            int whole = (int)Math.Round(twips);
            (int glyph, int ascent, int lineHeight, int pitch) = GdiFontMetrics.Measure(file.Family, whole, bold, italic) ?? Estimate(file, whole);
            int[] layout = GdiFontMetrics.ScreenWidths(file.Family, whole, bold, italic) ?? ScreenWidths(file, whole);
            return new CrystalFont(family, style, twips / 20, glyph / 20.0, ascent, lineHeight, pitch, file.WinAnsiWidths(), layout, file);
        }

        // Look up the nearest tabulated half point and scale from it; sizes off the half-point
        // grid or outside the table are rare.
        int index = family * 4 + style;
        int halfPoints = Math.Clamp((int)Math.Round(twips / 10, MidpointRounding.AwayFromZero), MinHalfPoints, MaxHalfPoints);
        double scale = twips / (halfPoints * 10.0);
        short[] row = Sizes[index];
        int at = (halfPoints - MinHalfPoints) * 4;
        return new CrystalFont(
            family,
            style,
            twips / 20,
            Math.Round(row[at] * scale) / 20.0,
            (int)Math.Round(row[at + 1] * scale),
            (int)Math.Round(row[at + 2] * scale),
            (int)Math.Round(row[at + 3] * scale / 15) * 15,
            Widths[index],
            ScreenWidths(Widths[index], (int)Math.Round(twips)));
    }

    /// <summary>
    /// Advance widths on the 96-dpi screen for WinAnsi codes 32-255, in twips: each the
    /// advance at the font's pixel size, rounded to a whole pixel (15 twips).
    /// </summary>
    internal static int[] ScreenWidths(TrueTypeFont font, int twips)
    {
        int ppem = (int)Math.Floor(twips / 15.0 + 0.5);
        var widths = new int[224];
        for (int code = 32; code < 256; code++)
        {
            int advance = font.AdvanceOf(font.GlyphOf(FromWinAnsi(code)));
            widths[code - 32] = (int)Math.Round(advance * (double)ppem / font.UnitsPerEm, MidpointRounding.AwayFromZero) * 15;
        }

        return widths;
    }

    private static int[] ScreenWidths(short[] thousandths, int twips)
    {
        int ppem = (int)Math.Floor(twips / 15.0 + 0.5);
        return thousandths.Select(w => (int)Math.Round(w * ppem / 1000.0, MidpointRounding.AwayFromZero) * 15).ToArray();
    }

    /// <summary>
    /// GDI's metrics worked out from the font file, for when GDI is not there: within a twip or
    /// two of the real ones. A font of cell height h has an em of h x unitsPerEm / (winAscent +
    /// winDescent), less where its VDMX table says the hinted glyphs are taller; lines are
    /// measured at 600 dpi, from VDMX when the font has it and from the win metrics otherwise,
    /// and wrapped lines are stepped in whole pixels of a 96-dpi screen.
    /// </summary>
    internal static (int GlyphSize, int Ascent, int LineHeight, int LinePitch) Estimate(TrueTypeFont font, int twips)
    {
        int cell = Math.Max(1, font.WinAscent + font.WinDescent);
        int ppem = (int)Math.Floor(twips * (double)font.UnitsPerEm / cell + 0.5);
        while (ppem > 1 && font.Vdmx.TryGetValue(ppem, out var extent) && extent.YMax - extent.YMin > twips)
        {
            ppem--;
        }

        int pixels = (int)Math.Ceiling(twips * 600 / 1440.0 - 0.5);
        int ascent, descent;
        if (font.Vdmx.TryGetValue(pixels, out var hinted))
        {
            (ascent, descent) = (hinted.YMax, -hinted.YMin);
        }
        else
        {
            ascent = (int)Math.Ceiling(font.WinAscent * (double)pixels / font.UnitsPerEm);
            descent = (int)Math.Floor(font.WinDescent * (double)pixels / font.UnitsPerEm + 0.5);
        }

        int screen = (int)Math.Floor(twips / 15.0 + 0.5);
        int screenHeight = font.Vdmx.TryGetValue(screen, out var screenHinted)
            ? screenHinted.YMax - screenHinted.YMin
            : (int)Math.Ceiling(font.WinAscent * (double)screen / font.UnitsPerEm) + (int)Math.Ceiling(font.WinDescent * (double)screen / font.UnitsPerEm);
        int pitch = GdiFontMetrics.LinePitchOf(screenHeight * 15, (int)Math.Round(font.ExternalLeading * (double)screen / font.UnitsPerEm * 15));

        return (ppem, (int)Math.Round(ascent * 2.4), (int)Math.Round((ascent + descent) * 2.4), pitch);
    }

    /// <summary>
    /// The WinAnsiEncoding code of a character: Latin-1 as is, the typographic characters
    /// Windows-1252 puts at 0x80-0x9F, and '?' for anything else.
    /// </summary>
    public static int ToWinAnsi(char c) => c switch
    {
        >= ' ' and <= '~' => c,
        >= ' ' and <= 'ÿ' => c,
        '€' => 0x80, '‚' => 0x82, 'ƒ' => 0x83, '„' => 0x84, '…' => 0x85,
        '†' => 0x86, '‡' => 0x87, 'ˆ' => 0x88, '‰' => 0x89, 'Š' => 0x8A,
        '‹' => 0x8B, 'Œ' => 0x8C, 'Ž' => 0x8E, '‘' => 0x91, '’' => 0x92,
        '“' => 0x93, '”' => 0x94, '•' => 0x95, '–' => 0x96, '—' => 0x97,
        '˜' => 0x98, '™' => 0x99, 'š' => 0x9A, '›' => 0x9B, 'œ' => 0x9C,
        'ž' => 0x9E, 'Ÿ' => 0x9F,
        _ => '?',
    };

    /// <summary>The Unicode character for a WinAnsiEncoding code (the inverse of <see cref="ToWinAnsi"/>).</summary>
    public static int FromWinAnsi(int code) => code is >= 0x80 and <= 0x9F ? WinAnsiHigh[code - 0x80] : code;

    private static readonly int[] WinAnsiHigh = BuildWinAnsiHigh();

    private static int[] BuildWinAnsiHigh()
    {
        var high = new int[32];
        Array.Fill(high, ' '); // undefined codes: measured as a space
        for (int c = 0x100; c < 0x2200; c++)
        {
            int code = ToWinAnsi((char)c);
            if (code is >= 0x80 and <= 0x9F)
            {
                high[code - 0x80] = c;
            }
        }

        return high;
    }

    /// <summary>Advance widths in 1000 units for WinAnsi codes 32-255 of a writer font (family x 4 + style).</summary>
    public static short[] WidthsOf(int fontIndex) => Widths[fontIndex];

    private static int FamilyOf(string? face)
    {
        if (face is null)
        {
            return 0;
        }

        if (face.Contains("Courier", StringComparison.OrdinalIgnoreCase)
            || face.Contains("Consolas", StringComparison.OrdinalIgnoreCase)
            || face.Contains("Lucida Console", StringComparison.OrdinalIgnoreCase))
        {
            return Array.IndexOf(Faces, "Courier New");
        }

        if (face.Contains("Times", StringComparison.OrdinalIgnoreCase)
            || face.Contains("Georgia", StringComparison.OrdinalIgnoreCase)
            || face.Contains("Garamond", StringComparison.OrdinalIgnoreCase)
            || (face.Contains("Serif", StringComparison.OrdinalIgnoreCase) && !face.Contains("Sans", StringComparison.OrdinalIgnoreCase)))
        {
            return Array.IndexOf(Faces, "Times New Roman");
        }

        return 0;
    }
}
