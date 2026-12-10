# 3. Report layout

Code: `RptDefinition.ReadPayload`, `PageSetupOf`, `SectionOf`, `SectionSuppressed`, `AreaHidden`,
`RptArea.KindOf`; layout in `RptPageLayout.cs`.

A Crystal report is a stack of **areas** (Report Header, Page Header, Group Header,
Details, Group Footer, Report Footer, Page Footer). Each area has one or more **sections**
(the designer's "Details a", "Details b"...). Objects sit in sections.

## Page

| Record | Layout |
| --- | --- |
| **0x018E** paper rectangle (schema 0x0700) | Width, then height: 32-bit BE twips. Already turned for landscape. |
| **0x0066** page setup (schema 0x0700) | Three narrowing integers (report kind, style and one more), then the left, right, top and bottom margins as 32-bit BE twips. `int.MinValue` (or a value out of range) means the default of a quarter inch (360 twips). |

| **0x0007** printer settings (schema 0x0700) | The fields of a Windows DEVMODE, big-endian: a 32-bit mask of the fields set, the orientation (16 bits: 1 portrait, 2 landscape), the paper size (16 bits, a `DMPAPER` code: 1 Letter, 5 Legal, 8 A3, 9 A4...), then, when mask bits 0x04 and 0x08 are set, the paper length and width in tenths of a millimetre. |

All three sit deep in the tree; the parser takes the first one with schema 0x0700. The paper
rectangle wins; a report without one gets its paper and orientation from the printer settings
(a landscape Letter report printed portrait until this was read).

## Areas

**0x008A** opens an area. Its name is the first lp string in the payload: `"ReportHeaderArea1"`,
`"DetailArea1"`, `"GroupHeaderArea1"`... What kind of area it is comes from, in order:

1. A **band record** wrapping one of its sections: 0x008D Report Header, 0x008F Report Footer,
   0x0091 Page Header, 0x0093 Page Footer, 0x0095 Details, 0x0097 Group Header, 0x0099
   Group Footer. This wins, because a group area is often named after its field.
2. The name's prefix (`ReportHeader…`, `PageFooter…`, `Detail…` and so on).
3. Older reports name the five fixed areas `Area1` to `Area5`, in print order: Report
   Header, Page Header, Details, Report Footer, Page Footer.

Group areas pair up by nesting: the first Group Header area is the outermost group (level 0)
and its footer is the last Group Footer.

### Hide (Drill-Down OK)

The first **0x00FF** format record after an area, before any of its sections, is the area's
format. Its values are in its first child, a **0x00FE** record, read as 16-bit BE values.
The **fifth** value (bytes 8–9) is **0 when the area is hidden** ("Hide (Drill-Down OK)"),
1 otherwise. A hidden area does not print, but its rows still count in totals. *Verified* on
1,124 areas, 15 of them hidden (`AreaFormat.EnableHideForDrillDown`).

### New Page Before, New Page After, Keep Together

The next three values of the same record are the area's paging options, **nonzero when
set**: bytes 10–11 **New Page Before**, 12–13 **New Page After**, 14–15 **Keep Together**.
*Verified* on all 1,829 areas of the test corpora against `AreaFormat.EnableNewPageBefore`,
`EnableNewPageAfter` and `EnableKeepTogether` (266, 503 and 534 of them set).

A new page before an area starts only when the page already holds body content; a new page
after one starts only when it printed and more follows. A group footer with New Page After
starts every group on its own page (a report of 116 branches over 12,062 pages matches
Crystal page for page). The break happens **even when every section of the area is
suppressed**: reports use an empty, suppressed group footer only to start each group on a new
page. A report header with New Page After ends the first page. After the last record, the report footer still prints that record
in its page header and fields.

## Sections

**0x008C** is a section: a 2-byte prefix, the **height** as a 16-bit BE twips value, flags,
then the name (`"DetailSection1"`). A section belongs to the most recent area, since sections
follow their area as siblings, often wrapped in other records.

### Suppress (No Drill-Down)

After a section comes a **0x009D** header and then the section's **0x00FF** format record.
Its 0x00FE child, read the same way, holds the suppress flag in its **fourth** value (bytes
6–7): **0 when the section is suppressed**, 1 otherwise. A suppressed section prints nothing
and takes no room. *Verified* on 1,173 sections (`SectionFormat.EnableSuppress`).

Both flags are the *fixed* settings. A formula that suppresses conditionally (the `x+2`
button in the designer) is named from the format record and, when there is one, decides
instead of the flag ([Condition formulas](07-formulas.md#condition-formulas)).

## Print order and coordinates

`RptPageLayout` stacks areas in Crystal's order:

```
Report Header           once, at the top of page 1
Page Header             top of every page
  Group Header 1        per group value, outermost first
    Group Header 2
      Details           once per row in the group
    Group Footer 2
  Group Footer 1
Report Footer           once, after the last row
Page Footer             bottom of every page
```

- Within an area, sections stack in file order, each taking its height unless suppressed.
- An object's **Top is relative to its own section**, not to the area.
- A section stretches when one of its **Can Grow** objects needs more lines than its box
  holds; objects below the growing one move down by as much as it grew. Page headers and
  footers never grow.
- When the next block does not fit above the page footer, the page breaks and the page
  header repeats.
