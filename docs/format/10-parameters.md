# 10. Parameters

Code: `RptDefinition` (the 0x007A case, `ReadParameterValues`, `WithParameterValues`,
`JulianDayToDate`); `NativeRptEngine.GetReportInfoAsync`.

A parameter's definition lives in `Contents`; its current (last saved) values live in
`ReportParametersStream`. The two join on the parameter's **global index**.

## The definition (0x007A)

```
0x007A
  0x0071  named value: lp "?Year" (or "Year"), value type byte
          (with a long prompt the reader may not split it off as a child: the name is
          then read from the start of the raw payload)
  u16 BE  global parameter index     ← right after the nested name record
  3 bytes
  u8      prompt length
  ...     prompt text
```

## The saved values (`ReportParametersStream`)

The stream may start with the `Contents` header, and then decodes the same way; otherwise it
is plain TSLV. Each value is a **0x0031** record:

| Offset | Size | Field |
| --- | --- | --- |
| 0 | 32 **BE** | Global parameter index |
| 4 | 32 **LE** | Value type (Crystal's `FieldValueType`: 9 date, 11 string...) |
| 8 | 32 **LE** | Value count |
| 12 | … | The value(s) |

The index is big-endian and the type and count little-endian, in the same record.

| Type | Value layout |
| --- | --- |
| 9, date | A length byte, then the date as a 32-bit **BE Julian day**. The stored day is **one less** than the calendar day (checked against the designer's preview). |
| 11, string | A 32-bit LE byte count, then a length byte and the text. |

Other types (numbers, booleans, ranges, several values) are not decoded yet; those parameters
show no saved value.

## How the native engine uses them

`NativeRptEngine.GetReportInfoAsync` lists each parameter with its prompt, a type guessed from
its saved value (date, number or string) and that value as the current value. The viewer's
parameter form then offers it as the default. Values the caller supplies (from the browser or
`OnReportRequested`) override the saved ones by name.

Not read yet: default value lists, pick lists, ranges, multiple values, and the
discrete/range/optional flags the Crystal engine reports. With the Crystal engine all of these
work; with the native engine the form is simpler ([Known gaps](12-known-gaps.md)).
