# 9. Saved data

Code: `SavedData.cs` (`SavedDataReader`).

A report saved "with data" carries the rows it last printed, so it can render without its
database. Three streams hold them: `DataSourceManager` (the directory and field catalog),
`SavedRecordsStream` (the rows) and `MemoValuesStream` (long text).

## The directory

`DataSourceManager` decodes like `Contents` ([Container](01-container.md)). Its **0x002D**
record is the saved-records directory:

| Offset | Field |
| --- | --- |
| 0 | **In-memory record width**: 16-bit BE (schema 0x0701) or 32-bit BE (schema 0x0702) |
| 88 | Batch count, 16-bit BE |
| 96 | The chain of **0x006D** batch headers (a few bytes earlier or later when fields widen; the reader tries nearby offsets and keeps the chain that validates) |

Each **0x006D** batch header:

| Offset | Field |
| --- | --- |
| 0 | Item (record) count, 32-bit BE |
| 4 | **On-disk record width**, 32-bit BE (0 for a memo heap) |
| 8 | Offset in `SavedRecordsStream`, 32-bit BE (the first batch starts at 0) |
| 12 | Length in bytes, 32-bit BE |
| 16 | Column-table entry count, 16-bit BE |
| 18 | Column table: 32-bit BE values, three per compacted string column |

## Batches: cipher and IV

Each batch is `Length` bytes at `Offset`, encrypted with the `Contents` key (word-reversed
AES-128-CFB) and an IV **built from the batch's metadata**, not read from the file:

```
IV (16 bytes, little-endian):
  0   u32  batch size        1000 for record batches
  4   u32  item count
  8   u32  item size         the IN-MEMORY record width from 0x002D, not the on-disk one
  12  u16  sequence          0, 1, 2... across all batches, decodable or not
  14  u16  0
```

Decrypted, a batch is a zlib stream. Inflated, it is a header followed by `count × width`
records.

*Measured on the corpus*: the IV uses the in-memory width; the records use the on-disk width.
Using the on-disk width for the IV, as one would expect, decrypts nothing.

## Records

Fields sit at the in-memory offsets the [catalog](#the-field-catalog) gives, shifted by
compaction (below). A record starts with a **null bitmap** of *n* / 8 + 1 bytes for *n* fields
(the first field's offset is never smaller): bit *i* of byte *i* / 8 is set when the *i*-th field,
in offset order, has a value. A null field's slot holds zeros, which would otherwise read as 0
or an empty text. Bits past the last field are clear; where they are not, the bytes are not a
bitmap and every field is read. *Measured on the corpus*: 165 reports, both formats; for
example FF33 in a 14-field statement marks its two address lines null.

| Type | Stored as |
| --- | --- |
| Number, currency | Little-endian **double holding the value × 100** |
| Integer | 32-bit little-endian |
| Date | 32-bit little-endian **Julian day** |
| Date-time | Julian day, then the seconds since midnight (32-bit LE each) |
| String | **UTF-16LE**, NUL-terminated, in a slot that is compacted (below) |
| Memo | A slot that only refers to the value in `MemoValuesStream` |

### Compaction

On disk each inline string column keeps only the width the batch needs, so every field after
it shifts left by the difference. The column table rebuilds the shift: per compacted string
column, three values, of which the second is the bytes left after the *following* field and
the third is that field's on-disk offset. The first is not identified. A string column that
needed no compaction has no entry; it is recognised because its whole slot reads as text, its
terminator and NUL padding in every record, which no numeric field does. (A slot always has
room for the terminator, so eight bytes of a number that happen to read as four characters
are not text.)

### The record trailer

Every record ends with a 4-byte number of its own, after the last field: it changes from
record to record and is not in the catalog. The last field's slot stops before it. Read as
part of that slot, it turns a date into a date and time (the number becomes the seconds) and a
short text into a number.

## The field catalog

Which field sits at which in-memory offset comes from the catalog in `DataSourceManager`:
**0x0041** records, each with a **0x0040** descriptor:

```
0x0041
  0x0040  lp "Table.Column", narrowing pool code (0 = database field),
          u16 BE field index, u16 BE marker (0xFFFF = memo)
  ...     2 bytes, then the in-memory offset (u16 BE, or u32 BE for schema 0x0702)
```

Formulas (`@`), summaries (`#`), parameters (`?`) and special fields are computed, so they
are not in the saved rows.

## Memo values

When a report has memo fields, `SavedRecordsStream` ends with one **descriptor batch** per memo
heap, and the 0x006D chain ends with the **heaps** themselves (record width 0):

- A descriptor record is one 12-byte cell per memo field, little-endian:
  `[u16 field index | u16 | u32 heap offset | u32 byte length]`.
- Descriptor batches hold as many records as fit 10,224 bytes; the k-th one's IV uses
  `10224 / record size` as batch size and k as sequence.
- The k-th heap in `MemoValuesStream` belongs to the k-th descriptor batch. Every heap's IV is
  built from the memo column count: batch size = columns, count = columns × 12, size = 12,
  sequence 0.
- The offset points at a heap entry's 32-bit length; the value (UTF-16LE) follows it.

If any memo batch fails to decode, all memo values are dropped: a lost batch would shift every
later row onto the wrong record.

## The older format

Older reports use the same directory and batch layout, but:

- each batch is **plain zlib, not encrypted**, and
- strings are **single-byte Windows-1252**, not UTF-16.

A batch that inflates directly as zlib (and holds at least its records) is the marker. An
encrypted batch passes zlib's two-byte header check about once in 8,000 tries and then fails
to inflate, so the test is safe.

## How the reader tells types apart

The reader does not yet join the catalog to the field value types
([Fields](05-fields.md#value-types)); it tells a slot's type from its bytes. A slot that reads
as text in every record is a string; a Julian-day value followed by a seconds count below
86,400 is a date-time; a Julian-day value in a field whose name contains `DATE` is a date; an
8-byte slot that reads as a normal double is a number; anything else is an integer. This is
right on the corpus but is a heuristic ([Known gaps](12-known-gaps.md)).

Crystal reuses its record buffers, so a text slot can hold leftover bytes after the
terminating NUL. Leftovers are allowed in slots wider than 8 bytes; in an 8-byte slot they
would make a double look like text. After the bytes decide, the field types the report
declares (on its objects and in its field definitions) correct text that only looked
numeric, such as a zero-padded branch code.

## Failure behaviour

A batch that will not decrypt or inflate is skipped and the sequence still advances, so the
batches after it still decode. A saved-data stream that cannot be mapped at all yields no
table; the report then renders its layout with placeholders, and a caller can always supply
data instead. A report with a field catalog but no `SavedRecordsStream` was saved with no
records: it yields a table with the catalog's columns and no rows.

## Credit

The batch layout and the metadata IV were first published by
[rpt-rs](https://github.com/MrSrsen/rpt-rs). The in-memory/on-disk width split, compaction,
memo heaps, the catalog offsets and the older format were worked out here.
