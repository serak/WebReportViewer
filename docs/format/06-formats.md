# 6. Value formats

Code: `RptNumberFormat.cs`, `RptDateFormat.cs`; applied by `RptPdfRenderer.FormatFor`.

A field object is followed by its typed formats, each in a **wrapper** whose tag is one more
than the value record's:

| Wrapper | Value record | Format |
| --- | --- | --- |
| 0x00F3 | 0x00F2 | Date |
| 0x00F5 | 0x00F4 | Date-time |
| 0x00F7 | 0x00F6 | Time |
| 0x00F9 | 0x00F8 | Number. **Two per field**: the first for currency values, the second for other numbers. |

Which one applies depends on the field's [value type](05-fields.md#value-types).

## Number format (0x00F8)

Fixed part, by byte offset:

| Offset | Size | Field | Values |
| --- | --- | --- | --- |
| 0–1 | 16 | Suppress if zero | ≠ 0: a zero prints nothing |
| 2 | 8 | Negative format | 0 none, 1 leading minus `-1.00`, 2 trailing minus `1.00-`, 3 bracketed `(1.00)` |
| 3–4 | 16 | Thousands separator | ≠ 0: on |
| 5–6 | 16 | Leading zero | ≠ 0: `0.50`, else `.50` |
| 7–8 | 16 BE | Decimal places | |
| 9 | 8 | Rounding | Decimals rounded to = 11 − value (9 → hundredths, 11 → units, 12 → tens); 0 = none |
| 10 | 8 | Currency symbol format | 0 none, 1 fixed (at the field's left edge), 2 floating (next to the number) |
| 11–12 | 16 | One symbol per page | ≠ 0: only the field's first value on a page shows the symbol |
| 13 | 8 | Symbol position | 0 leading inside `-$1`, 1 leading outside `$-1`, 2 trailing inside `-1$`, 3 trailing outside `1-$` |

Then three lp strings: the **thousands**, **decimal** and **currency** symbols; then six bytes
and the zero-value string (`"<Default Format>"`).

Rounding is half away from zero, first to the rounding digit and then to the decimal places.
A value that rounds to zero loses its sign. *Verified* against `NumericFieldFormat` and
`CurrencyFieldFormat` on the corpus.

Crystal's default currency format, `$(1,234.50)`: bracketed, thousands on, 2 decimals,
rounding 9, floating symbol, leading outside.

## Date format (0x00F2)

Narrowing integers, then lp strings:

| # | Field | Values |
| --- | --- | --- |
| 1 | Order | 0 year-month-day, 1 day-month-year, 2 month-day-year |
| 2 | Year | 0 short `24`, 1 long `2024`, 2 none |
| 3 | Month | 0 numeric `3`, 1 leading zero `03`, 2 short `Mar`, 3 long `March`, 4 none |
| 4 | Day | 0 numeric, 1 leading zero, 2 none |
| 5 | Day of week | 0 short `Tue`, 1 long `Tuesday`, 2 none |
| 6 | System default | 0 Windows long date, 1 Windows short date, 2 custom (the elements above) |
| 7 | Era | not used |
| 8 | Calendar | not used |
| s1–s5 | Strings | prefix, first separator, second separator, suffix, day-of-week separator |
| 9 | Day-of-week position | 1: after the date |

With system default 0 or 1, the host's Windows pattern replaces the elements. Crystal uses the
rendering machine's culture; the renderer uses `RptRenderOptions.Culture` (the current culture
by default).

## Time format (0x00F6)

Narrowing integers: clock base (1 = 24-hour), AM/PM placement (0 = before), hour, minute,
second (each 0 leading zero, 1 numeric, 2 none). Then lp strings: the AM and PM designators
(as stored, with any leading space), the hour-minute and minute-second separators.

## Date-time format (0x00F4)

One narrowing integer, the order (0 date then time, 1 time then date, 2 date only, 3 time only),
then the separator between the parts as an lp string.

A plain Date field often carries an order that shows both parts. The file does not say which
a field is, so the renderer looks at the values: a column whose values all lack a time of day
prints the date only.

## Without a format

A field with no stored format prints numbers with two decimals and thousands separators, and
dates in the host's short date pattern, which is also what `ToText` gives with no format
argument.
