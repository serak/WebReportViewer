# Appendix A. Tag catalog

Every record tag the parser reads, by stream. Constants are in `RptDefinition.Tags` unless
noted. "→" means "contains".

## `Contents`

| Tag | Name | Meaning | Chapter |
| --- | --- | --- | --- |
| 0x0008 | Font | Face, size, weight, italic | [4](04-objects.md) |
| 0x0029 | SortField | Record sort or group sort on a summary (Top/Bottom N) | [8](08-summaries-groups-sorts.md) |
| 0x0066 | PageSetup | Report kind and style, margins | [3](03-report-layout.md) |
| 0x0071 | FieldName | Named value: lp name + value type | [5](05-fields.md) |
| 0x0072 | — | Database field base → 0x0071 | [5](05-fields.md) |
| 0x0073 | Field | Database field → 0x0072 | [5](05-fields.md) |
| 0x0076 | FormulaBase | → 0x0071, dependencies, formula text | [7](07-formulas.md) |
| 0x0077 | FormulaDefinition | Formula field → 0x0076 | [7](07-formulas.md) |
| 0x007A | ParameterRecord | Parameter: → 0x0071, global index, prompt | [10](10-parameters.md) |
| 0x007E | SummaryBase | → 0x0071, aggregate code, N, summarised field | [8](08-summaries-groups-sorts.md) |
| 0x007F | PlainSummaryDefinition | Plain summary → 0x007E | [8](08-summaries-groups-sorts.md) |
| 0x0080 | SummaryDefinition | Running total → 0x007E | [8](08-summaries-groups-sorts.md) |
| 0x008A | Area | Area: name | [3](03-report-layout.md) |
| 0x008C | Section | Section: height, name | [3](03-report-layout.md) |
| 0x008D | ReportHeaderBand | Band: its section is in a Report Header | [3](03-report-layout.md) |
| 0x008F | ReportFooterBand | … Report Footer | [3](03-report-layout.md) |
| 0x0091 | PageHeaderBand | … Page Header | [3](03-report-layout.md) |
| 0x0093 | PageFooterBand | … Page Footer | [3](03-report-layout.md) |
| 0x0095 | DetailBand | … Details | [3](03-report-layout.md) |
| 0x0097 | GroupHeaderBand | … Group Header | [3](03-report-layout.md) |
| 0x0099 | GroupFooterBand | … Group Footer | [3](03-report-layout.md) |
| 0x009D | SectionFormatHeader | The next 0x00FF is the section's format | [3](03-report-layout.md) |
| 0x009E | ObjectCore | Object name, width, height | [4](04-objects.md) |
| 0x009F | Object | Field object → 0x009E, then its reference | [4](04-objects.md), [5](05-fields.md) |
| 0x00A5 | TextObjectCore | Text object → 0x009E | [4](04-objects.md) |
| 0x00A9 | — | Line/box geometry → 0x009E | [4](04-objects.md) |
| 0x00AA | LineObject | Line or box → 0x00A9 | [4](04-objects.md) |
| 0x00AF | PictureObject | Picture → … → 0x009E | [4](04-objects.md) |
| 0x00BD | OleReference | Picture's `Embedding N` index | [4](04-objects.md) |
| 0x00BE | ObjectPosition | Left, top | [4](04-objects.md) |
| 0x00C0 | TextFormat | Text alignment (byte 12) | [4](04-objects.md) |
| 0x00C2 | TextObject | The literal text | [4](04-objects.md) |
| 0x00E5 | GroupCondition | Group field, sort direction, Top N count; also chart and cross-tab axes | [8](08-summaries-groups-sorts.md) |
| 0x00EC | ObjectBorder | Line styles, colours, width, shape | [4](04-objects.md) |
| 0x00ED | ObjectAdornment | → 0x00EC | [4](04-objects.md) |
| 0x00F2 | — | Date format | [6](06-formats.md) |
| 0x00F3 | DateFormatWrapper | → 0x00F2 | [6](06-formats.md) |
| 0x00F4 | — | Date-time format | [6](06-formats.md) |
| 0x00F5 | DateTimeFormatWrapper | → 0x00F4 | [6](06-formats.md) |
| 0x00F6 | — | Time format | [6](06-formats.md) |
| 0x00F7 | TimeFormatWrapper | → 0x00F6 | [6](06-formats.md) |
| 0x00F8 | — | Number format | [6](06-formats.md) |
| 0x00F9 | NumberFormatWrapper | → 0x00F8 (two per field: currency, number) | [6](06-formats.md) |
| 0x00FC | ObjectPropertiesInner | Visible, alignment, keep together, Can Grow | [4](04-objects.md) |
| 0x00FD | ObjectProperties | → 0x00FC | [4](04-objects.md) |
| 0x00FE | FormatInner | Format values (16-bit): Suppress at 6, Hide at 8 | [3](03-report-layout.md) |
| 0x00FF | Format | Area or section format → 0x00FE | [3](03-report-layout.md) |
| 0x018E | PaperRect | Page width and height | [3](03-report-layout.md) |

## `DataSourceManager`

| Tag | Meaning | Chapter |
| --- | --- | --- |
| 0x002D | Saved-records directory: in-memory width, batch count, → 0x006D chain | [9](09-saved-data.md) |
| 0x006D | Batch header: count, on-disk width, offset, length, column table | [9](09-saved-data.md) |
| 0x0041 | Catalog field → 0x0040, then its in-memory offset | [9](09-saved-data.md) |
| 0x0040 | Catalog descriptor: lp name, pool code, index, memo marker | [9](09-saved-data.md) |

## `ReportParametersStream`

| Tag | Meaning | Chapter |
| --- | --- | --- |
| 0x0031 | A parameter's current value(s), by global index | [10](10-parameters.md) |

## `QESession`

Inside the data source the numbers are 32-bit big-endian; see the chapter for the scalars
between records. Constants are in `RptDatabase`.

| Tag | Meaning | Chapter |
| --- | --- | --- |
| 0x0001 | The session → empty records and 0x0002 | [14](14-database.md) |
| 0x0002 | Data source: driver, server, then counted 0x0009, 0x0009 and 0x0003 groups | [14](14-database.md) |
| 0x0003 | Table or command: alias, names, 0x0004 columns, 0x0007 parameters, SQL text | [14](14-database.md) |
| 0x0004 | Column: id and name | [14](14-database.md) |
| 0x0007 | Command parameter: id, name, prompt, value type | [14](14-database.md) |
| 0x0009 | Property: id, name, display name, description → 0x000B | [14](14-database.md) |
| 0x000B | A property's value → 0x000C | [14](14-database.md) |
| 0x000C | Variant: u16 type, then the value | [14](14-database.md) |

## Stream headers

| Bytes | Meaning | Chapter |
| --- | --- | --- |
| `FC ?? FF FF …` (34 bytes) | Encrypted-stream header of `Contents`, `DataSourceManager`, `ReportParametersStream` | [1](01-container.md) |
| `QENG` | `QESession` header | [1](01-container.md) |
