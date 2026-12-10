#!/usr/bin/env python3
"""Generates src/WebReportViewer.RptFormat/CrystalFontMetrics.Data.cs (Windows only).

Crystal measures text with GDI, in twips, and its PDF export shows two separate font
measurements (see CrystalFontMetrics.cs):

  * glyph size and advance widths come from a font created with a positive lfHeight of
    size x 20 (a cell height, not an em height) at one device pixel per twip;
  * the baseline and the line height come from a font created with a negative lfHeight of
    size x 20 (an em height) on a 600-dpi printer information context;
  * wrapped lines are stepped by that em-height font's height plus external leading on a
    96-dpi screen, in whole pixels (15 twips each).

This script asks GDI for both sets of metrics, so that the renderer can reproduce them
on any OS. It also reads each font's advance widths for the WinAnsi code points from the
TrueType files and scales them to 1000 units.

Usage: python tools/gen-font-metrics.py
"""
import ctypes as C
import os
import struct

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.join(HERE, "..", "src", "WebReportViewer.RptFormat", "CrystalFontMetrics.Data.cs")
FONTS = os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "Fonts")

# (GDI face name, TrueType files for regular, bold, italic, bold italic)
FAMILIES = [
    ("Arial", ["arial.ttf", "arialbd.ttf", "ariali.ttf", "arialbi.ttf"]),
    ("Times New Roman", ["times.ttf", "timesbd.ttf", "timesi.ttf", "timesbi.ttf"]),
    ("Courier New", ["cour.ttf", "courbd.ttf", "couri.ttf", "courbi.ttf"]),
]
MIN_HALF_POINTS, MAX_HALF_POINTS = 8, 144  # 4 pt to 72 pt in half points

# WinAnsiEncoding codes 0x80-0x9F that differ from Latin-1 (others are undefined).
WIN_ANSI_HIGH = {
    0x80: 0x20AC, 0x82: 0x201A, 0x83: 0x0192, 0x84: 0x201E, 0x85: 0x2026, 0x86: 0x2020,
    0x87: 0x2021, 0x88: 0x02C6, 0x89: 0x2030, 0x8A: 0x0160, 0x8B: 0x2039, 0x8C: 0x0152,
    0x8E: 0x017D, 0x91: 0x2018, 0x92: 0x2019, 0x93: 0x201C, 0x94: 0x201D, 0x95: 0x2022,
    0x96: 0x2013, 0x97: 0x2014, 0x98: 0x02DC, 0x99: 0x2122, 0x9A: 0x0161, 0x9B: 0x203A,
    0x9C: 0x0153, 0x9E: 0x017E, 0x9F: 0x0178,
}

g = C.WinDLL("gdi32")


class LOGFONTW(C.Structure):
    _fields_ = [("lfHeight", C.c_long), ("lfWidth", C.c_long), ("lfEscapement", C.c_long),
                ("lfOrientation", C.c_long), ("lfWeight", C.c_long), ("lfItalic", C.c_byte),
                ("lfUnderline", C.c_byte), ("lfStrikeOut", C.c_byte), ("lfCharSet", C.c_byte),
                ("lfOutPrecision", C.c_byte), ("lfClipPrecision", C.c_byte), ("lfQuality", C.c_byte),
                ("lfPitchAndFamily", C.c_byte), ("lfFaceName", C.c_wchar * 32)]


class TEXTMETRICW(C.Structure):
    _fields_ = [(n, C.c_long) for n in ("tmHeight tmAscent tmDescent tmInternalLeading tmExternalLeading "
                                        "tmAveCharWidth tmMaxCharWidth tmWeight tmOverhang "
                                        "tmDigitizedAspectX tmDigitizedAspectY").split()] + [("rest", C.c_byte * 12)]


g.CreateICW.restype = C.c_void_p
g.CreateICW.argtypes = [C.c_wchar_p, C.c_wchar_p, C.c_wchar_p, C.c_void_p]
g.SetMapMode.argtypes = [C.c_void_p, C.c_int]
g.SetWindowExtEx.argtypes = g.SetViewportExtEx.argtypes = [C.c_void_p, C.c_int, C.c_int, C.c_void_p]
g.CreateFontIndirectW.restype = C.c_void_p
g.CreateFontIndirectW.argtypes = [C.POINTER(LOGFONTW)]
g.SelectObject.restype = C.c_void_p
g.SelectObject.argtypes = [C.c_void_p, C.c_void_p]
g.DeleteObject.argtypes = [C.c_void_p]
g.GetTextMetricsW.argtypes = [C.c_void_p, C.POINTER(TEXTMETRICW)]


def twip_ic(device_per_inch):
    """A display IC mapped like Crystal's twip IC (MM_ANISOTROPIC, 1440 to the device's dpi)."""
    dc = g.CreateICW("DISPLAY", None, None, None)
    g.SetMapMode(dc, 8)
    g.SetWindowExtEx(dc, 1440, 1440, None)
    g.SetViewportExtEx(dc, device_per_inch, device_per_inch, None)
    return dc


def text_metrics(dc, face, height, bold, italic):
    lf = LOGFONTW()
    lf.lfHeight = height
    lf.lfWeight = 700 if bold else 400
    lf.lfItalic = 1 if italic else 0
    lf.lfCharSet = 1
    lf.lfFaceName = face
    font = g.CreateFontIndirectW(C.byref(lf))
    old = g.SelectObject(dc, font)
    tm = TEXTMETRICW()
    g.GetTextMetricsW(dc, C.byref(tm))
    g.SelectObject(dc, old)
    g.DeleteObject(font)
    return tm


def advance_widths(path):
    """Advance widths in 1000 units for WinAnsi codes 32-255, from cmap and hmtx."""
    data = open(path, "rb").read()
    count = struct.unpack(">H", data[4:6])[0]
    tables = {}
    for i in range(count):
        tag, _, offset, length = struct.unpack(">4sIII", data[12 + 16 * i:28 + 16 * i])
        tables[tag.decode("latin-1")] = (offset, length)
    head = tables["head"][0]
    units = struct.unpack(">H", data[head + 18:head + 20])[0]
    hhea = tables["hhea"][0]
    metrics_count = struct.unpack(">H", data[hhea + 34:hhea + 36])[0]
    hmtx = tables["hmtx"][0]

    def advance(glyph):
        glyph = min(glyph, metrics_count - 1)
        return struct.unpack(">H", data[hmtx + 4 * glyph:hmtx + 4 * glyph + 2])[0]

    # The Windows Unicode cmap, format 4.
    cmap = tables["cmap"][0]
    subtables = struct.unpack(">H", data[cmap + 2:cmap + 4])[0]
    mapping = None
    for i in range(subtables):
        platform, encoding, offset = struct.unpack(">HHI", data[cmap + 4 + 8 * i:cmap + 12 + 8 * i])
        if platform == 3 and encoding == 1:
            mapping = cmap + offset
    segments = struct.unpack(">H", data[mapping + 6:mapping + 8])[0] // 2
    ends = mapping + 14
    starts = ends + 2 * segments + 2
    deltas = starts + 2 * segments
    range_offsets = deltas + 2 * segments

    def glyph_of(code_point):
        for s in range(segments):
            end = struct.unpack(">H", data[ends + 2 * s:ends + 2 * s + 2])[0]
            if code_point > end:
                continue
            start = struct.unpack(">H", data[starts + 2 * s:starts + 2 * s + 2])[0]
            if code_point < start:
                return 0
            delta = struct.unpack(">h", data[deltas + 2 * s:deltas + 2 * s + 2])[0]
            range_offset = struct.unpack(">H", data[range_offsets + 2 * s:range_offsets + 2 * s + 2])[0]
            if range_offset == 0:
                return (code_point + delta) & 0xFFFF
            where = range_offsets + 2 * s + range_offset + 2 * (code_point - start)
            glyph = struct.unpack(">H", data[where:where + 2])[0]
            return (glyph + delta) & 0xFFFF if glyph else 0
        return 0

    widths = []
    for code in range(32, 256):
        code_point = WIN_ANSI_HIGH.get(code, code)
        if 0x80 <= code <= 0x9F and code not in WIN_ANSI_HIGH:
            code_point = 0x20  # undefined in WinAnsi: measure as a space
        widths.append(round(advance(glyph_of(code_point)) * 1000 / units))
    return widths


def main():
    glyph_ic = twip_ic(1440)    # one device pixel per twip
    layout_ic = twip_ic(600)    # the 600-dpi printer Crystal measured lines on
    screen_ic = twip_ic(96)     # the screen it steps wrapped lines on
    lines = [
        "// <auto-generated>",
        "// Generated by tools/gen-font-metrics.py from Windows GDI and the TrueType files.",
        "// Do not edit by hand; rerun the script instead.",
        "// </auto-generated>",
        "namespace WebReportViewer.RptFormat;",
        "",
        "internal static partial class CrystalFontMetrics",
        "{",
        f"    private const int MinHalfPoints = {MIN_HALF_POINTS};",
        "",
        f"    private const int MaxHalfPoints = {MAX_HALF_POINTS};",
        "",
        "    /// <summary>Face names, in the order of the tables (four styles each).</summary>",
        "    private static readonly string[] Faces = [" + ", ".join(f'"{f}"' for f, _ in FAMILIES) + "];",
        "",
        "    /// <summary>",
        "    /// Per face and style (regular, bold, italic, bold italic), per half point from",
        "    /// MinHalfPoints: glyph size, ascent, line height and wrapped-line pitch, all in twips.",
        "    /// </summary>",
        "    private static readonly short[][] Sizes =",
        "    [",
    ]
    width_rows = []
    for face, files in FAMILIES:
        for style, file in enumerate(files):
            bold, italic = style in (1, 3), style in (2, 3)
            row = []
            for half_points in range(MIN_HALF_POINTS, MAX_HALF_POINTS + 1):
                twips = half_points * 10
                cell = text_metrics(glyph_ic, face, twips, bold, italic)
                em = text_metrics(layout_ic, face, -twips, bold, italic)
                screen = text_metrics(screen_ic, face, -twips, bold, italic)
                pitch = screen.tmHeight + int(screen.tmExternalLeading / 15 + 0.5) * 15
                row += [cell.tmHeight - cell.tmInternalLeading, em.tmAscent, em.tmHeight, pitch]
            lines.append(f"        // {face} {['regular', 'bold', 'italic', 'bold italic'][style]}")
            lines.append("        [" + ", ".join(map(str, row)) + "],")
            width_rows.append((face, style, advance_widths(os.path.join(FONTS, file))))
    lines += [
        "    ];",
        "",
        "    /// <summary>Per face and style: advance widths in 1000 units for WinAnsi codes 32-255.</summary>",
        "    private static readonly short[][] Widths =",
        "    [",
    ]
    for face, style, widths in width_rows:
        lines.append(f"        // {face} {['regular', 'bold', 'italic', 'bold italic'][style]}")
        lines.append("        [" + ", ".join(map(str, widths)) + "],")
    lines += ["    ];", "}", ""]
    with open(OUT, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(lines))
    print("wrote", os.path.normpath(OUT))


if __name__ == "__main__":
    main()
