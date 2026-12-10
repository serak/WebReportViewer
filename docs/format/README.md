# The `.rpt` file format

These notes describe what the native renderer (`src/WebReportViewer.RptFormat`) knows about
Crystal Reports `.rpt` files: how the bytes are packed, what the records mean, and how the
renderer turns them into pages. SAP does not publish the format. Everything here was worked
out from files, checked against Crystal's own engine, and is implemented in the code it
points to.

> **Audience.** Contributors to the native renderer. To use the library you do not need any
> of this; start with the [user guide](../user-guide/README.md).

## Chapters

| # | Chapter | What it covers |
| --- | --- | --- |
| 1 | [Container and streams](01-container.md) | The compound file, the streams inside it, and how `Contents`, `QESession` and the other streams are encrypted and compressed. |
| 2 | [Records](02-records.md) | TSLV records, the record tree, and the primitive encodings (strings, narrowing integers, twips). |
| 3 | [Report layout](03-report-layout.md) | Page setup, areas, sections, band records, Suppress and Hide. |
| 4 | [Objects](04-objects.md) | Text, field, line, box and picture objects: size, position, font, alignment, Can Grow, borders. |
| 5 | [Fields and value types](05-fields.md) | What a field object prints: the reference after its core, reference kinds, value types, special fields. |
| 6 | [Value formats](06-formats.md) | Number, currency, date, time and date-time format records. |
| 7 | [Formulas](07-formulas.md) | Formula definitions and the subset of Crystal syntax the evaluator runs. |
| 8 | [Summaries, groups and sorts](08-summaries-groups-sorts.md) | Plain summaries, running totals, groups, record and group sorts, Top/Bottom N. |
| 9 | [Saved data](09-saved-data.md) | The rows a report stores with itself: batch directory, encryption, record compaction, memo heaps, the field catalog, the older format. |
| 10 | [Parameters](10-parameters.md) | Parameter definitions and the values saved in `ReportParametersStream`. |
| 11 | [Rendering](11-rendering.md) | How Crystal measures and places text, and the renderer's pipeline from definition to PDF. |
| 12 | [Known gaps](12-known-gaps.md) | What the native renderer does not draw yet. |
| 13 | [Verification](13-verification.md) | How the findings were checked, the tools, and the corpus scores. |
| 14 | [Database and SQL commands](14-database.md) | The `QESession` stream: driver, logon, tables, SQL commands and their parameters, and how the native engine runs them. |
| A | [Tag catalog](tag-catalog.md) | Every record tag the parser uses, in one table. |

## Conventions

- **Units.** Positions and sizes are in **twips**: 1/1440 inch, 1/20 point.
- **Byte order.** Record headers and most numbers are **big-endian**. Where a value is
  little-endian the text says so; Crystal mixes the two, sometimes within one record.
- **Offsets** are counted from the start of a record's payload (after its header and after
  the XOR is removed; see [Records](02-records.md)), starting at 0.
- **"lp string"** is a length-prefixed string: a 32-bit big-endian length that counts the
  terminating NUL, then the bytes (MUTF-8), then the NUL. A length of 0 is the null string.
- **"narrowing integer"** is one byte when below 0x80, otherwise two bytes:
  `((b0 & 0x7F) << 8) | b1`.
- A claim marked **verified** was matched, field by field, against the value Crystal's .NET
  API reports for the same file across the whole test corpus (see
  [Verification](13-verification.md)). Other claims were read from the files and hold for
  every file tried, but nothing outside the files confirms them.

## Status in one paragraph

The renderer reads the definition (layout, objects, fonts, borders, pictures, formats,
formulas, groups, summaries, parameters) and the saved data, lays out every page, and writes
PDF. On the 126-report rpt-rs fixture corpus the strict page-by-page comparison against
Crystal's own PDF export scores about 30% exact-match pages at 1-point tolerance, with
single reports at 100% (see [Verification](13-verification.md)). The largest remaining gaps
are formula-driven formatting, charts, cross-tabs and subreports
([Known gaps](12-known-gaps.md)).

## Acknowledgements

Two open-source projects published parts of this format first. The code here is an
independent implementation; no source was copied.

- **Majorsilence.Crystal** (<https://github.com/majorsilence/majorsilence.crystal>,
  MIT/Apache-2.0/BSD-3-Clause): the `Contents` encryption (Crystal's word-reversed AES), the
  TSLV record header, and the `QESession` framing.
- **rpt-rs** (<https://github.com/MrSrsen/rpt-rs>, MPL-2.0): the saved-data batch
  layout and its IV, the narrowing-integer and string encodings of the format records, and
  the typography fixture reports used in the corpus.
