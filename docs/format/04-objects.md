# 4. Objects

Code: `RptDefinition.ReadPayload` (the object cases), `SizeOf`, `FontOf`, `ObjectFormatOf`,
`BorderOf`, `TextOf`, `ResolveImages`; drawing in `RptPdfRenderer.Draw`.

Every object has a **core** record (0x009E) with its name and size, a **position** record
(0x00BE), a **font** (0x0008), **properties** (0x00FD/0x00FC) and an **adornment** (0x00ED/0x00EC)
for its border. What differs between kinds is how these are wrapped and in what order they come.

## The common records

| Record | Layout |
| --- | --- |
| **0x009E** object core | The first two 32-bit BE values are the **width** and **height** in twips. The object's name (`"POSTINGDATE1"`, `"Text20"`) is the first lp string. |
| **0x00BE** position | Two BE values: **left**, then **top**, in twips. Each is 16 bits, or 32 bits when its top bit is set (the bit is not part of the value): a position past 32,767 twips on a wide page, e.g. `80 00 A0 C8 00 78` is left 41,160, top 120. Top is relative to the section. |
| **0x0008** font | A 4-byte prefix, the face name as **NUL-terminated** UTF-8 (not an lp string). After the name's terminator: charset flags (4 bytes), the size in points (1 byte), one byte, the **italic** flag (1 byte), four bytes, the **weight** (16-bit BE: 400 regular, 700 bold), then the size in **twips** (32-bit BE; it keeps fractional sizes such as 8.5 pt, so the parser prefers it when it agrees with the point byte). Bold means weight 600 or more. |
| **0x00FD** → **0x00FC** object format | 16-bit values: **visible** (0 when the Suppress box is ticked), then the horizontal alignment (narrowing: 0 default, 1 left, 2 centre, 3 right, 4 justified), the vertical alignment (narrowing), keep together, split adornment, then **Can Grow** (16 bits). |
| **0x00ED** → **0x00EC** border | The left, right, top and bottom line styles (narrowing: 0 none, 1 single, 2 double, 3 dash, 4 dot), tight-horizontal and drop-shadow flags (16 bits each), the border colour and background colour, the line width in twips (32 bits each), the fill style (narrowing), a 16-bit word, then the **shape** (narrowing: 1 box, 2 line). |

## Field objects

```
0x009F  object
  0x009E  core: width, height, name
  lp reference name, kind byte, filler byte, index u16 LE     (see Fields)
0x00BE  position          ← follows the object
0x0008  font
0x00FD  properties → 0x00FC
0x00F3/0x00F5/0x00F7/0x00F9  typed formats (date, date-time, time, number ×2)
0x00ED  adornment → 0x00EC
```

A suppressed object does not print, unless it has a Suppress formula, which decides instead
(as for sections). A suppressed **formula field is still evaluated** where it would have
printed, before the section's other fields: reports hide a formula that sets a variable
(`WhilePrintingRecords; NumberVar total := ...`) and print the variable elsewhere, as Crystal
evaluates it all the same.

A field object's position, formats and border **follow** it. The parser keeps a "current
object" and attaches each of these to it until the next object starts. What the field prints
is the reference in its payload; see [Fields and value types](05-fields.md).

## Text objects

```
0x00A5  text core wrapper
  0x009E  core: width, height, name ("Text20")
0x00BE  position
0x00FD  properties → 0x00FC
0x00ED  adornment → 0x00EC
0x00C0  text format: byte 12 is the alignment (1 left, 2 centre, 3 right, 4 justified)
0x00C2  text: the literal text as an lp string
```

For text, everything comes **before** the 0x00C2 record that holds the text. The parser
collects them as *pending* attributes and applies them when the text arrives. A 0x00BE
position after a field belongs to the field, but one after a text core belongs to the next
text. Text objects keep their alignment in 0x00C0, not 0x00FC.

When the payload of 0x00C2 does not decode as an lp string, the longest ASCII run is used.

A text can **embed fields** ("Date: {Print Date}"). After the 0x00C2 of the text before it
comes an empty **0x00C3**, then **0x00C4** naming the field the way a field object's reference
does (`?branchCode`, `@formula`, `Table.Field`, or a special field such as `Print Date`),
then its font and, for dates and numbers, its format records. More text after the field is
another 0x00C2. The field prints as a field object would, with those formats.
Decoding the prefix matters: a printable length byte would otherwise be read as part of the
text, and non-ASCII text has no ASCII run at all.

## Lines and boxes

```
0x00AA  line or box
  0x00A9 → 0x009E  core: width, height
0x00BE  position
0x00ED  adornment → 0x00EC: shape 1 box, 2 line; line style and width
```

A line has one of its width and height equal to zero. A **vertical line** in Crystal reaches
the bottom of the page body when printed, though its stored height is shorter; the renderer
draws it that way. Pen: width in twips (0 = hairline), dashes 11 on 5 off, dots 1 on 3 off
(in points).

## Pictures

```
0x00AF  picture wrapper
  ...0x009E  core, one level deeper than for other objects
0x00BE  position
0x00BD  OLE reference: 32-bit BE index N
```

The image bytes are in the storage **`Embedding N/CONTENTS`**. BMP (24/32-bit, either row
order) is decoded by `BmpImage`; JPEG is passed to the PDF as it is. A position record after
the picture's 0x00BD belongs to the next object.

## Borders on fields and text

A text or field object with a border shape draws a box around itself (shape 1), or a rule
along its bottom edge, or right edge for tall objects (shape 2). It uses the first visible
edge's style.
