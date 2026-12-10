# 2. Records

Code: `Tslv.cs`; primitive readers in `RptDefinition.cs` (`Mutf8`, `NameOf`), `RptDateFormat.cs`
(`Narrowing`, `String`) and `RptNumberFormat.cs`.

Once decoded, `Contents`, `DataSourceManager`, `ReportParametersStream` and `QESession` are
sequences of **TSLV** records: Tag, Schema, Length, Value.

## The record header

Two header bytes start every record. Call them `n2` and `n3`.

```
n2:  bit 7-6  length width: 0 none, 1 → 1 byte, 2 → 2 bytes, 3 → 4 bytes
     bit 5    a 2-byte schema follows
     bit 2    the tag is a separate 2-byte field
     bit 1-0  high two bits of a packed tag
n3:           low byte of a packed tag
```

Then, in this order and only when present:

1. **Tag**, 2 bytes big-endian, when bit 2 is set. Otherwise the tag is packed:
   `((n2 & 0x03) << 8) | n3`.
2. **Schema**, 2 bytes big-endian, when bit 5 is set. It versions the record layout
   (`0x0701` and `0x0702` are common; `0x0702` widens some fields from 16 to 32 bits).
3. **Length**, 0, 1, 2 or 4 bytes big-endian, per bits 7-6.
4. **Payload**, `Length` bytes, each **XORed with the low byte of the tag**.

A record with no length field has an empty payload. A length that runs past the end of the
stream marks a truncated stream; the reader keeps what is there.

## The XOR mask

Every payload byte is XORed with `tag & 0xFF`, at every nesting level. A record nested
inside another was XORed with its parent's mask when the parent was read, and its own payload
is XORed again with its own tag's low byte. `Tslv.Read` undoes one level; the tree reader
below undoes each level as it descends.

## The record tree

Records nest: a payload is often itself a sequence of records followed by a few scalar bytes.
Nothing in the header says so, so `Tslv.ReadTree` decides by trying. A payload is a child
sequence when:

- it parses as at least one complete record with no truncation,
- the records carry some real data (a run of zeros parses as endless empty records), and
- at most 64 bytes are left over after the last record (records commonly end with scalars
  after their nested content).

Otherwise the payload is a leaf. Nesting deeper than 32 levels is treated as data.

This guess is usually right, and the parser is written to survive when it is not: a record
whose nested name is followed by a long text (a formula) can stay undivided, so readers look
for their value both as a child and at the start of the raw payload (see
`RptDefinition.NamedValueOf`).

## Order matters

The definition is a **flat walk** of the tree in file order, not a set of self-contained
objects. Many facts are carried by *position*:

- Sections follow their area as siblings, so a section belongs to the most recent area.
- A field object's position (0x00BE), formats and border **follow** the object, but a text
  object's core, position, properties and border **precede** its text record.
- The first format record (0x00FF) after an area belongs to the area; the one after a
  section's 0x009D header belongs to that section.

[Objects](04-objects.md) and [Report layout](03-report-layout.md) give the rule for each.

## Primitive encodings

| Name | Encoding | Used for |
| --- | --- | --- |
| **lp string** | 32-bit BE length *including* the NUL, then MUTF-8 bytes, then NUL. Length 0 = null. | Names, formula text, format symbols, separators. |
| **MUTF-8** | UTF-8 except that NUL and 4-byte sequences are encoded the Java way. Names never use those, so UTF-8 decoding is enough. | Inside lp strings. |
| **narrowing integer** | `b0` when `b0 < 0x80`, else `((b0 & 0x7F) << 8) \| b1`. | Enum values in format records. |
| **twips** | 1/1440 inch; 20 per point. 16- or 32-bit BE. | All positions and sizes. |
| **Julian day** | Day number counted from 4713 BC (JD 2451545 = 2000-01-01), as a 32-bit integer. Big-endian in parameter values, little-endian in saved rows. | Dates. |

Older reports (and saved rows) store strings as UTF-16LE or single-byte Windows-1252
instead; [Saved data](09-saved-data.md) says when.

## Unidentified bytes

Many records still have bytes with no known meaning. The parser reads the offsets it
understands and ignores the rest. When a record's layout varies between files (by schema, or
because a field widened), readers scan a few candidate offsets and keep the one that
validates, as `SavedData.ReadBatches` does.
