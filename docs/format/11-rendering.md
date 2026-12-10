# 11. Rendering

Code: `RptPageLayout.cs`, `RptPdfRenderer.cs`, `CrystalFontMetrics.cs`, `GdiFontMetrics.cs`,
`FontLibrary.cs`, `TrueTypeFont.cs`, `SimplePdfWriter.cs`, `BmpImage.cs`.

## The pipeline

```
.rpt ──► CompoundFile ──► ContentsCodec ──► Tslv tree ──► RptDefinition
                                   │
            DataSet from the caller, or SavedDataReader ──► DataTable
                                   │
                      RptPageLayout.PlacePages   (areas × rows → placed objects per page)
                                   │
                      RptPdfRenderer.Draw        (values, formats, fonts, lines, pictures)
                                   │
                      SimplePdfWriter            (PDF with subset TrueType fonts)
```

1. **Definition.** `RptDefinition.Read` decodes `Contents` and walks the record tree once
   (chapters 2–8), then attaches picture bytes and saved parameter values.
2. **Data.** `NativeRptEngine` takes the first table with rows from the DataSet the caller
   passed (`SetDataSource`), else runs the report's SQL commands when it needs fresh rows
   ([Database and SQL commands](14-database.md#when-the-native-engine-queries)), else the
   saved rows. Columns match field names case-insensitively.
3. **Layout.** `RptPageLayout.PlacePages` groups and orders the rows (including Top/Bottom N),
   stacks the areas in print order, measures Can Grow objects, and breaks pages. Its output is a
   list of *placed objects*: an object, its page position, and the row it prints. Page headers
   print the first row on their page (so a group name there names the group the page opens
   in) and page footers the last one, as in Crystal.
4. **Drawing.** `RptPdfRenderer` works out each placed object's value (field, formula, summary,
   special, parameter, group name), formats it, wraps it into lines, and draws it with the
   right font, alignment, border and pen. Without an alignment of its own, a field the report
   declares as text is left-aligned, and so is a parameter whose saved value is text (a branch
   code "1041"); otherwise numbers go right and the rest left. A field the report declares as
   a date prints no time, even when the saved value carries one.
5. **PDF.** `SimplePdfWriter` writes the pages, embedding only the glyphs used.

## How Crystal measures text

Crystal lays out in twips with GDI and exports PDF by replaying the page's EMF. Matching its
output needs three separate measurements of a font of size *S* points. These were measured
from Crystal's own exports and match exactly on the typography fixtures.

| What | GDI font | Device | Example, Arial 10 |
| --- | --- | --- | --- |
| **Glyph size and advances** | Cell height *S* (positive `lfHeight` = *S*×20) | 1 pixel per twip | Drawn at **8.95 pt** (Arial Bold 10: 8.75) |
| **Baseline and line height** | Em height *S* (negative `lfHeight`) | 600-dpi printer | Baseline **178** twips below the top; line height 221 |
| **Line breaks and wrapped-line pitch** | Em height *S* | 96-dpi screen, whole pixels (15 twips) | Pitch **240** twips; break widths per character in whole pixels |

Consequences:

- Text is drawn about 11% smaller than its nominal size.
- A line can wrap although its drawn width would fit, because breaks are measured with the
  wider 96-dpi screen advances.
- Wrapped lines step by a whole number of screen pixels, a little more than the line height.
- Every PDF coordinate falls on a 1-twip (0.05 pt) grid.

What does not fit its box:

- A **text object** wraps at its width when its box is at least one line tall ("Product ID"
  in a 221-twip box prints "Product"; "Order Date" in a box shorter than its line does not
  wrap); a **field** when
  a second line's baseline would be inside its box (or it can grow). Of the wrapped lines, those whose
  **baseline** falls inside the box are printed ("Sub Total:" in a box of 1.3 lines prints "Sub";
  a field 480 twips tall prints a second line whose baseline is at 445).
- A left-aligned line wider than its box keeps the characters that **start** before the
  box's right edge; the rest are not printed at all (the last kept one may overhang a little).

Totals of nothing: a sum whose values are all null (a formula such as
`{AMOUNT} * {RATE}` over rows without a rate) prints blank, not 0.00, running totals included.

`CrystalFontMetrics` holds tables of these numbers for Arial, Times New Roman and Courier New
(generated from GDI by `tools/gen-font-metrics.py`), so output is the same on every OS. For any
other face:

- **On Windows**, `GdiFontMetrics` asks GDI on a twip-mapped information context, exactly as
  Crystal does.
- **Elsewhere**, the metrics are computed from the font file: the em of a cell-height font is
  *h* × unitsPerEm / (winAscent + winDescent), corrected by the VDMX table when present. This is
  within a twip or two.

## Fonts

`FontLibrary` indexes installed TrueType fonts by their name table, once:

| OS | Folders |
| --- | --- |
| Windows | `%WINDIR%\Fonts`, `%LOCALAPPDATA%\Microsoft\Windows\Fonts` |
| macOS | `/Library/Fonts`, `/System/Library/Fonts`, `~/Library/Fonts` |
| Linux | `/usr/share/fonts`, `/usr/local/share/fonts`, `~/.fonts`, `~/.local/share/fonts` |
| Any | Folders in the `RPT_FONTS` environment variable (separated by `;` on Windows, `:` elsewhere) |

A face is matched by name, through Windows' aliases (`MS Sans Serif` → Microsoft Sans Serif,
`Helvetica` → Arial, `Times` → Times New Roman, `Courier` → Courier New), then by style, falling
back to the family's regular face. An installed face that allows embedding is **embedded as a
subset**. A face that is not installed falls back to Microsoft Sans Serif when present, and
otherwise to the standard PDF font of its kind (Helvetica, Times or Courier) **laid out with
Crystal's Arial, Times or Courier metrics**. Positions and line breaks are therefore the same
either way; only the glyph shapes differ.

## Values and formats

- Numbers use the field's number or currency format by its value type
  ([Value formats](06-formats.md)); integers print no decimals.
- Default alignment: numbers right, everything else left. A digit string with a leading zero
  (an account or branch number) is an identifier and stays left.
- Dates use the field's date, time and date-time formats and the culture in
  `RptRenderOptions.Culture`.
- *One symbol per page* is tracked per field per page.
- Print Date and Print Time use `RptRenderOptions.PrintTime` (default: now), so a test can
  fix them.

## Lines, boxes, pictures

Lines and boxes are stroked with the object's pen. Vertical rules run to the bottom of the
page body. Pictures are drawn into their box: BMP is decoded to RGB, JPEG passed through.
A picture is stored in the PDF once, however many pages draw it, and page contents are
Flate-compressed: a 12,000-page report with a logo on every page was over 2 GB before.

## Large reports

Saved data can hold ten million rows. What keeps those within reach:

- **Rows are read a batch at a time** (1,000 records), straight into the table; the decoded
  records of a batch are let go before the next. Repeated values in a column (branch names,
  codes, dates, rates) are one shared instance each.
- **A formula is worked out once per row** when no formula of the report assigns a variable
  (then a row always gives the same value). Grouping, totals and formulas that refer to it
  share the kept values, and their repeated texts and numbers are shared too.
- **Plain totals** are kept per group and summary. **Running totals** keep their total every
  64 rows of their scope and add the rest when asked (a distinct count keeps one per row).

`rpt-inspect <file> --timings` shows where the time goes. Measured on a 16 GB machine with the
two largest reports in the corpus (`EOY_Nested_Reports`):

| Report | Rows | Pages | Native | Crystal |
| --- | --- | --- | --- | --- |
| Consolidated Profit and Loss, EOY | 921,158 | 11 | about 10 s | 40 s |
| IFB Consolidated GL | 346,405 | 3 | about 10 s | 17 s |
| Profit and Loss by branch, EOY | 921,158 | 12,062 | about 40 s | 362 s |
| GL By Branch-Updated | 10,627,836 | 1,473 | 254 s (read 35, layout 97, draw 121) | 916 s |
| Consolidated Bank GL | 12,222,628 | 10 | 289 s (read 36, layout 164, draw 88) | 934 s |
