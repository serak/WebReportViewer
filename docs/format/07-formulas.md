# 7. Formulas

Code: `RptDefinition.FormulaOf`, `FormulaEvaluator.cs`.

## The record

```
0x0077  formula definition
  0x0076  base
    0x0071  named value: lp "@Balance", value type byte
    u16 BE  dependency count
    n ×     lp dependency ("Command.AMOUNT", "@Opening"), then three filler bytes
    MUTF-8  the formula text
    narrowing  formula kind, then the format property it conditions
    7 x i16 BE
    narrowing  syntax (0 Crystal, 1 Basic)
    narrowing  null treatment (0 exception for nulls, 1 default values for nulls)
    i16 BE
```

The last three are written only while the record has content left. No formula in the
corpora uses "Default Values for Nulls"; `RptFormula.NullsAsDefault` is read but the
evaluator does not act on it yet ([Known gaps](12-known-gaps.md)).

The tree reader splits a record into children only when little data trails them. A long
formula text after the name record keeps the base undivided, so the reader looks for the
name and text in the raw base payload as well as among its children.

The text is stored as typed in the designer. The evaluator understands Crystal syntax, not
Basic syntax.

## The evaluator

`FormulaEvaluator` tokenises and parses a formula once into a tree, then evaluates it per row,
taking only the branches its conditions choose. It runs this subset:

- **Literals**: numbers, strings in `"..."` or `'...'`, dates `#2024-01-31#`, `true`/`false`,
  arrays `[1, 2, 3]`, ranges `1 to 5`, `1 _to 5`, `1 to_ 5`.
- **References**: `{Table.Field}`, `{?parameter}`, `{@formula}`, `{#running total}`, and a summary
  written as a function call.
- **Operators**: arithmetic, `&` and `+` on strings, comparison, `and`, `or`, `not`, `in`,
  `like`, `startswith`.
- **Control flow**: `if … then … else`, `select … case … default`, `while … do`, `for … to … step
  … do`, statement sequences with `;`. An `if` without `else` whose condition fails gives the
  default of its `then` value's type, as in Crystal: 0 for a number (so
  `{@income} + {@expenses}` adds up when only one applies), "" for text, false for a boolean.
- **Evaluated once per row**: when no formula of the report assigns a variable, a formula's
  value depends only on its row, so the renderer works it out once per row and shares it
  between grouping, totals and the formulas that refer to it.
- **Variables**: `local`, `global` and `shared` declarations and `:=` assignment. Global and
  shared variables live in a store that spans the run, so values carry from row to row as
  they do in Crystal.
- **Print state**: `PageNumber`, `TotalPageCount`, `RecordNumber`,
  `OnFirstRecord`, `OnLastRecord`, `Previous`, `Next`, `PreviousIsNull`, `NextIsNull`,
  `CurrentFieldValue`, `GroupName`.
- **Functions**: aggregates (`Sum`, `Average`, `Maximum`, `Minimum`, `Count`,
  `DistinctCount`, with an optional group field), strings (`Mid`, `Left`, `Right`, `Len`,
  `UpperCase`, `LowerCase`, `ProperCase`, `Trim`, `Replace`, `InStr`, `InStrRev`, `Split`,
  `Join`, `Space`, `ReplicateString`, `StrReverse`, `Chr`, `Asc`, `Val`, `ToText`,
  `ToNumber`, `IsNumeric`...), maths (`Abs`, `Round`, `Truncate`, `Int`, `Remainder`, `Sgn`,
  `Sqr`, `Exp`, `Log`), dates (`Date`, `DateTime`, `Time`, `DateSerial`, `TimeSerial`,
  `Year`…`Second`, `DayOfWeek`, `WeekdayName`, `MonthName`, `DateAdd`, `DateDiff`,
  `CurrentDate`, `CurrentDateTime`), and `IIf`, `Choose`, `Switch`, `IsNull`, `Color`/`RGB`,
  `EvaluateAfter`.

### Null values

A database field that is null makes most expressions null, and the field prints nothing. A
report with **File › Report Options › Convert Database NULL Values to Default** ticked reads
a null field as its type's default instead: 0 for a number, "" for text, false for a
boolean (dates stay null). The option is the third value of the report options record
**0x0160** (schema 0x0700): a 16-bit value, a narrowing value, then the option as 16 bits,
nonzero when set. *Verified* against `ReportClientDocument.ReportOptions` on the 43 reports of a banking
corpus (2 set). It applies in formulas and to database fields printed directly, so a null
rate prints 0.00.

A formula whose text is only comments prints its type's default (0.00 for a number), as
Crystal does.

A formula outside the subset throws `FormatException`; the renderer then prints nothing for
that field rather than failing the page. A reference cycle between formulas is detected and
stops.

## Where formulas are used

- **Formula fields** print their value.
- **Groups** can group on a formula (`@cardStatus`): it is evaluated per row to form the groups.
- **Summaries and running totals** can summarise a formula.

- **Record selection** (the formula named "Record Selection") keeps the rows where it gives
  true, before grouping and totals. A row whose formula cannot be evaluated is kept. It
  applies to rows the native engine queries or the caller supplies, **not to saved rows**:
  Crystal selected those when it saved them and prints them all until the report is
  refreshed (it has a separate "Saved Data Selection" formula for filtering them). Selecting
  them again dropped rows Crystal prints, where the formula compares with a range parameter
  the native engine does not decode (`{Orders.Order Date} = {?Date Range}`).
  `RptRenderOptions.DataIsSelected` marks saved rows.
- **Conditional Suppress** of sections and objects (below).

The group selection formula ("Group Selection") and the other formatting formulas (colours,
New Page Before/After) are read but not applied ([Known gaps](12-known-gaps.md)).

## Condition formulas

A formula attached to a format property is an ordinary formula record whose name is the
property's reserved name: "Section_Visibility" (a section's Suppress), "Object_Visibility" (an
object's Suppress), "Font_Color", "New_Page_After", ... The record selection is named "Record
Selection", the group selection "Group Selection".

The owner's format record (0x00FF for a section, 0x00FD for an object) holds a slot per
property:

```
u32 BE   length of the name, counting the NUL
string   "@Section_Visibility\0"
u8       1 (a formula)
u16 BE   the formula's index: its position among all 0x0076 records, in file order
```

An empty slot has the index 0xFFFF. `RptDefinition.ConditionIndex` reads a slot; the section's
`SuppressFormula` and the object's `SuppressFormula` carry the text.

When a Suppress formula exists it decides on its own, whether or not the Suppress box is ticked,
as in Crystal: a section with the box ticked and a formula prints wherever the formula gives
false. A suppressed section takes no room; a suppressed object leaves its section as it is. A
formula that cannot be evaluated counts as false (printed).
