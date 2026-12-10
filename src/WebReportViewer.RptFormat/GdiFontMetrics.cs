using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Asks Windows GDI for a font's metrics the way Crystal does: on an information context
/// mapped so a logical unit is a twip (MM_ANISOTROPIC, 1440 to the device's pixels per inch).
/// GDI's hinting and rounding then give exactly Crystal's numbers. Only available on Windows.
/// </summary>
internal static class GdiFontMetrics
{
    private static readonly ConcurrentDictionary<(string Face, int Twips, bool Bold, bool Italic), (int, int, int, int)?> Cache = new();
    private static readonly ConcurrentDictionary<(string Face, int Twips, bool Bold, bool Italic), int[]?> WidthCache = new();
    private static readonly object Gate = new();
    private static IntPtr _glyphContext;
    private static IntPtr _lineContext;
    private static IntPtr _screenContext;
    private static bool _failed;

    /// <summary>
    /// Glyph size (the em of a font of cell height <paramref name="twips"/> at a pixel per
    /// twip), ascent and line height (of a font of that em on a 600-dpi device), and the pitch
    /// of wrapped lines (that font's height plus external leading on a 96-dpi screen, in whole
    /// pixels of 15 twips), all in twips; null when GDI is not available.
    /// </summary>
    public static (int GlyphSize, int Ascent, int LineHeight, int LinePitch)? Measure(string face, int twips, bool bold, bool italic)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return Cache.GetOrAdd((face, twips, bold, italic), key =>
        {
            lock (Gate)
            {
                if (_failed || !EnsureContexts())
                {
                    return null;
                }

                TEXTMETRICW? cell = Metrics(_glyphContext, key.Face, key.Twips, key.Bold, key.Italic);
                TEXTMETRICW? em = Metrics(_lineContext, key.Face, -key.Twips, key.Bold, key.Italic);
                TEXTMETRICW? screen = Metrics(_screenContext, key.Face, -key.Twips, key.Bold, key.Italic);
                return cell is { } c && em is { } e && screen is { } s
                    ? (c.tmHeight - c.tmInternalLeading, e.tmAscent, e.tmHeight, LinePitchOf(s))
                    : null;
            }
        });
    }

    /// <summary>
    /// The advance widths Crystal breaks lines with: those of the em-height font on the 96-dpi
    /// screen context, whole pixels of 15 twips each, for WinAnsi codes 32-255; null when GDI
    /// is not available.
    /// </summary>
    public static int[]? ScreenWidths(string face, int twips, bool bold, bool italic)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        return WidthCache.GetOrAdd((face, twips, bold, italic), key =>
        {
            lock (Gate)
            {
                if (_failed || !EnsureContexts())
                {
                    return null;
                }

                IntPtr font = CreateFont(key.Face, -key.Twips, key.Bold, key.Italic);
                if (font == IntPtr.Zero)
                {
                    return null;
                }

                IntPtr previous = SelectObject(_screenContext, font);
                var widths = new int[224];
                bool ok = true;
                for (int code = 32; code < 256 && ok; code++)
                {
                    uint character = (uint)CrystalFontMetrics.FromWinAnsi(code);
                    ok = GetCharWidth32W(_screenContext, character, character, out widths[code - 32]);
                }

                SelectObject(_screenContext, previous);
                DeleteObject(font);
                return ok ? widths : null;
            }
        });
    }

    /// <summary>
    /// The pitch of wrapped lines from a font's metrics on the 96-dpi twip context, where a
    /// pixel is 15 twips: its height (already whole pixels) plus its external leading,
    /// rounded to a whole pixel.
    /// </summary>
    internal static int LinePitchOf(int height, int externalLeading) =>
        height + (int)Math.Round(externalLeading / 15.0, MidpointRounding.AwayFromZero) * 15;

    private static int LinePitchOf(TEXTMETRICW metrics) => LinePitchOf(metrics.tmHeight, metrics.tmExternalLeading);

    private static bool EnsureContexts()
    {
        try
        {
            if (_glyphContext == IntPtr.Zero)
            {
                _glyphContext = TwipContext(1440);
                _lineContext = TwipContext(600);
                _screenContext = TwipContext(96);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _failed = true;
        }

        _failed |= _glyphContext == IntPtr.Zero || _lineContext == IntPtr.Zero || _screenContext == IntPtr.Zero;
        return !_failed;
    }

    private static IntPtr TwipContext(int pixelsPerInch)
    {
        IntPtr context = CreateICW("DISPLAY", null, null, IntPtr.Zero);
        if (context != IntPtr.Zero)
        {
            SetMapMode(context, MM_ANISOTROPIC);
            SetWindowExtEx(context, 1440, 1440, IntPtr.Zero);
            SetViewportExtEx(context, pixelsPerInch, pixelsPerInch, IntPtr.Zero);
        }

        return context;
    }

    private static IntPtr CreateFont(string face, int height, bool bold, bool italic)
    {
        var logFont = new LOGFONTW
        {
            lfHeight = height,
            lfWeight = bold ? 700 : 400,
            lfItalic = italic ? (byte)1 : (byte)0,
            lfCharSet = 1, // DEFAULT_CHARSET
            lfFaceName = face.Length > 31 ? face[..31] : face,
        };
        return CreateFontIndirectW(ref logFont);
    }

    private static TEXTMETRICW? Metrics(IntPtr context, string face, int height, bool bold, bool italic)
    {
        IntPtr font = CreateFont(face, height, bold, italic);
        if (font == IntPtr.Zero)
        {
            return null;
        }

        IntPtr previous = SelectObject(context, font);
        bool ok = GetTextMetricsW(context, out TEXTMETRICW metrics);
        SelectObject(context, previous);
        DeleteObject(font);
        return ok ? metrics : null;
    }

    private const int MM_ANISOTROPIC = 8;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct LOGFONTW
    {
        public int lfHeight;
        public int lfWidth;
        public int lfEscapement;
        public int lfOrientation;
        public int lfWeight;
        public byte lfItalic;
        public byte lfUnderline;
        public byte lfStrikeOut;
        public byte lfCharSet;
        public byte lfOutPrecision;
        public byte lfClipPrecision;
        public byte lfQuality;
        public byte lfPitchAndFamily;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string lfFaceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TEXTMETRICW
    {
        public int tmHeight;
        public int tmAscent;
        public int tmDescent;
        public int tmInternalLeading;
        public int tmExternalLeading;
        public int tmAveCharWidth;
        public int tmMaxCharWidth;
        public int tmWeight;
        public int tmOverhang;
        public int tmDigitizedAspectX;
        public int tmDigitizedAspectY;
        public char tmFirstChar;
        public char tmLastChar;
        public char tmDefaultChar;
        public char tmBreakChar;
        public byte tmItalic;
        public byte tmUnderlined;
        public byte tmStruckOut;
        public byte tmPitchAndFamily;
        public byte tmCharSet;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateICW(string driver, string? device, string? output, IntPtr devMode);

    [DllImport("gdi32.dll")]
    private static extern int SetMapMode(IntPtr context, int mode);

    [DllImport("gdi32.dll")]
    private static extern bool SetWindowExtEx(IntPtr context, int x, int y, IntPtr size);

    [DllImport("gdi32.dll")]
    private static extern bool SetViewportExtEx(IntPtr context, int x, int y, IntPtr size);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontIndirectW(ref LOGFONTW logFont);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr context, IntPtr handle);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetTextMetricsW(IntPtr context, out TEXTMETRICW metrics);

    [DllImport("gdi32.dll")]
    private static extern bool GetCharWidth32W(IntPtr context, uint first, uint last, out int width);
}
