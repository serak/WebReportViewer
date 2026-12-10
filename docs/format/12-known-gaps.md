# 12. Known gaps

What the native renderer does not do yet, roughly in order of how often it shows on real
reports. When a report needs one of these, render it with the Crystal engine instead
([user guide](../user-guide/choosing-an-engine.md)).

## Layout and formatting

| Gap | Effect | Where it would go |
| --- | --- | --- |
| **Conditional formatting** other than Suppress (New Page Before/After on a formula, font colour, background, border on condition) | Pages break where the fixed layout says; colours are the fixed ones | The format records name their formulas like the Suppress ones ([Formulas](07-formulas.md#condition-formulas)) |
| **Subreports** | Not drawn | Their own storages and `Contents` |
| **Charts** | Not drawn | Chart objects reuse the group record 0x00E5 for their axes |
| **Cross-tabs** | Not drawn | Same as charts |
| **Report Title, Report Comments** special fields | Print nothing | The `\x05SummaryInformation` OLE property set |
| **Record sorts** (0x0029 kinds 0 and 1) | Rows print in the order the data supplies them, within their groups | `RptPageLayout` |
| **Group selection formula** | Every group prints | The formula named "Group Selection"; record selection is applied |
| **Fixed currency symbol** (symbol format 1) | Drawn floating, next to the number, not at the field's left edge | `RptPdfRenderer.Draw` |
| **Percentage summaries** and the rarer aggregates (variance, standard deviation, Nth largest, mode, median) | Print nothing | `RptPdfRenderer.TryAggregate` |
| **Field clipping** | A value wider than its box is not clipped as Crystal clips it | `RptPdfRenderer.Draw` |
| **Font colour, underline, strikeout** | Text draws black, plain | The font record's unread bytes |
| **Background fill and colours of borders** | Not drawn | 0x00EC (colours are read past, not used) |
| **Keep Together, Underlay Following Sections, Reset Page Number After** | Ignored | Section format values not yet identified |
| **Multi-column details** ("Format with Multiple Columns") | One column | Not located |

## Data

| Gap | Effect |
| --- | --- |
| **Selection formula on table reads** | A report that reads a database table directly reads every row of it and filters afterwards ([Database and SQL commands](14-database.md)); Crystal adds the record selection formula as a WHERE clause, which reads fewer rows. |
| **Links that do not compare for equality** | Equal links are joined in memory (inner, left, right and full outer); a `<`, `>` or `<>` link is refused. The joins happen in memory, never in the database. |
| **The older `Database` stream** | Reports old enough to keep their tables there are not queried. |
| **Stored procedures** | Not run. |
| **Saved-data value types** | Slots are typed by their bytes, not by the catalog's value types (see [Saved data](09-saved-data.md#how-the-reader-tells-types-apart)). A date column without "DATE" in its name and no time could print as a number. One-letter text (a Y/N flag) is corrected from the report's declared field type. |
| **Saved data with an unmapped layout** | Rows that cannot be mapped yield no table; the layout prints with placeholders. |

## Formulas

- **Custom functions** (the report's own function library) are not read.
- **Basic syntax** formulas are not evaluated.
- **Running totals** reset never or on change of group. A reset on change of a field or on a
  formula, and every evaluate condition other than "for every record", are read but not
  applied (none appears in the corpora).
- A formula's own **"Default Values for Nulls"** setting is read but not applied; the
  report-wide Convert Database NULL Values to Default is.
- Functions outside the subset in [Formulas](07-formulas.md) make the field print nothing.

## Parameters

Only date and string saved values are decoded. Default-value lists, pick lists, ranges,
multiple values and the optional/discrete/range flags are not read, so the parameter form is
simpler than with the Crystal engine ([Parameters](10-parameters.md)).

## Export

The native engine exports **PDF only**. Excel, Word, RTF, CSV and the other formats need the
Crystal engine.
