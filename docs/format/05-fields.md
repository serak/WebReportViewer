# 5. Fields and value types

Code: `RptDefinition.ReferenceCodeOf`, `ResolveValueTypes`, `NamedValueOf`, `GroupLevelOf`;
`RptNumberFormat.cs` (the `RptValueType` enum); values in `RptPdfRenderer` (`FieldValue`,
`SummaryValue`, `FormulaValue`, `SpecialValue`, `GroupNameValue`).

## The reference after the core

Inside a field object's 0x009F record, right after its 0x009E core, the payload says what the
field prints:

```
lp string   reference name     "Command.POSTINGDATE", "@Balance", "Sum of Orders.Amount"
u8          kind
u8          filler
u16 LE      index
```

| Kind | Meaning | Index |
| --- | --- | --- |
| 0 | Database field | — |
| 1 | Formula (`@name`) | — |
| 2 | **Plain summary** ("Sum of Orders.Amount") | Into the list of 0x007F records, in file order |
| 3 | Special field ("Page Number", "Print Date") | — |
| 4 | **Group name** ("Group #1 Name", or "Group #1") | — (the level comes from the name: `Group #N` is level N−1) |
| 5 | Parameter (`?name`) | — |
| 9 | **Running total** (`#name`) | Into the list of 0x0080 records, in file order |
| 10 | Seen, not identified | — |

*Verified* against Crystal's API on every field object of the corpus. Older reports may lack
the kind byte; the parser then falls back on the name's prefix: `?` parameter, `@` formula,
`#` summary, `Table.Field` database field.

## Value types

Each definition a field can refer to carries a **0x0071 named-value** record: an lp name, then
one byte, the **value type**, using Crystal's `FieldValueType` codes:

| Code | Type | Code | Type |
| --- | --- | --- | --- |
| 0 | Int8s | 8 | Boolean |
| 1 | Int8u | 9 | Date |
| 2 | Int16s | 10 | Time |
| 3 | Int16u | 11 | String |
| 4 | Int32s | 12 | TransientMemo |
| 5 | Int32u | 13 | PersistentMemo |
| 6 | Number | 14 | Blob |
| 7 | Currency | 15 | DateTime |

Where to find the 0x0071 record:

| Definition | Path | Joined to the field by |
| --- | --- | --- |
| Database field | 0x0073 → 0x0072 → 0x0071 | Column name |
| Formula | 0x0077 → 0x0076 → 0x0071 | Formula name |
| Plain summary | 0x007F → 0x007E → 0x0071 | Index (kind 2) |
| Running total | 0x0080 → 0x007E → 0x0071 | Index (kind 9) |
| Parameter | 0x007A → 0x0071 | Parameter name |

The 0x0071 record can be a child of the base, or the start of the base's own payload when the
tree left the base undivided (a formula's long text follows the name).

**Why the type matters.** It decides the format: a Currency field uses the field's currency
format, any other number its number format, and an **integer** type prints **no decimals**
whatever its number format stores (Crystal stores 2 for an integer running total and prints
`4,392`). See [Value formats](06-formats.md).

## Special fields

Stored under their display names: Page Number, Total Page Count, Page N of M, Record Number,
Group Number, Print Date, Print Time, Data Date, Data Time, Modification Date, Modification
Time, Report Title, Report Comments, File Path and Name, File Author, File Creation Date,
Record Selection Formula, Group Selection Formula. The object name usually repeats it without
spaces (`PageNumber1`).

The renderer prints Page Number, Total Page Count, Page N of M, Record Number, Print Date and
Print Time. Report Title and Report Comments come from the `SummaryInformation` property set,
which is not read yet.

## Group names

A kind-4 field prints the value of a group's field for the group it is placed in, formatted
as the object formats it. Older reports instead name a special field `GroupName<field>1`,
whose name continues with the group's field.

## Where the value comes from

| Kind | Value |
| --- | --- |
| Database | The row's column with the field's name (case-insensitive). |
| Formula | The formula evaluated for the row (and its group); see [Formulas](07-formulas.md). |
| Plain summary | The aggregate over the rows of the group whose header or footer holds the object, or every row in the report header or footer. |
| Running total | Accumulated row by row as the report prints. |
| Parameter | The value the caller supplied, else the value saved in the report. |
| Special | Page and record counters, print date and time. |

With no data at all, a field prints its name in brackets as a placeholder. A report saved with
no records (a field catalog but no `SavedRecordsStream`) prints like Crystal does: every band
once, as for one blank record, with database fields and totals blank.
