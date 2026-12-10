# 8. Summaries, groups and sorts

Code: `RptDefinition.SummaryOf`, `GroupOf`, `SortFieldOf`; `RptPageLayout.Buckets` and `TopN`;
`RptPdfRenderer.SummaryValue`, `TryAggregate`.

## Summaries

Crystal has two kinds, stored under two tags with the same inner layout:

| Tag | Kind | Name | A field refers to it by |
| --- | --- | --- | --- |
| **0x007F** | Plain summary ("Sum of Orders.Amount", inserted with *Insert › Summary*) | Empty | Kind 2 and its index among the 0x007F records |
| **0x0080** | Running total (`{#name}`) | Its name | Kind 9 and its index among the 0x0080 records |

```
0x007F or 0x0080
  0x007E  base
    0x0071  named value: lp name (empty for a plain summary), value type byte
    i16 LE  aggregate code
    i16 BE  N (for Nth largest, Nth most frequent, percentile)
    lp      the summarised field: "Orders.Amount" or "@formula"
    ...     pool and index bytes
```

| Code | Aggregate | Code | Aggregate |
| --- | --- | --- | --- |
| 0 | Sum | 5 | Minimum |
| 1 | Average | 6 | Count |
| 4 | Maximum | 9 | Distinct count |

Other codes (sample/population variance and standard deviation, Nth largest, mode, median,
percentage) exist in Crystal's numbering; the renderer does not compute them yet.

**Every named summary is a running total.** *Verified* against `RunningTotalFields`: all
101 named records in both corpora. A byte after the summarised field that was once taken for
a "running" flag is 1 exactly when the summarised field is a formula.

**When a running total resets.** In a 0x0080 record, after the 0x007E base, come the reset
condition and then the evaluate condition. Each is a narrowing kind (0 none, 1 on change of
field, 2 on change of group, 3 on a formula), followed by a field reference (MUTF-8 name,
narrowing kind, u16) for kinds 1 and 3, or the group number (u16 BE, 1 = outermost) for kind
2. The corpora hold only "reset never" (655) and "reset on change of group" (413), each with
"evaluate for every record". A total that never resets adds every row from the first record
to the one it prints with, whatever group that is in; one that resets on a group adds the
rows from the start of that group.

**A plain summary does not store its group.** It totals the group whose header or footer it is
placed in, which is the only place Crystal lets it go; in a report header or footer it totals
every row. A Maximum or Minimum of a date gives the latest or earliest date.

## Groups

**0x00E5** is a group condition. Cross-tab and chart axes use the same tag, so only records that
are report groups count: those followed by the `"@Group #N Order"` and `"Group #N Name"`
names.

```
lp      "Table.Field" (or "@formula")
6 bytes byte 3: date interval (for date groups); byte 4: sort direction
lp      "Others"
u8
u16 BE  Top/Bottom N: how many groups to keep (0 = all)
00 01
lp      "Others"                     (the name of the "all others" group)
lp      "Group #1 Name"
lp      "@Group #1 Order"
```

Groups nest in file order: the first is the outermost. The layout splits the rows by the group
field (a column, or a formula evaluated per row), sorts the buckets as the group says, and
prints header, inner levels or detail rows, and footer for each.

## Sorts

**0x0029** is an explicit sort:

```
lp      the sorted field: "Command.POSTINGDATE", "Sum of Orders.Amount"
u8      kind: 0 database field, 1 formula, 2 plain summary
u16 BE  index (into the plain summaries, for kind 2)
u8      1 = descending
```

A sort of kind 2 sorts **groups** by a summary. Combined with a group's N it is Crystal's
**Top N** (descending) or **Bottom N** (ascending): `RptPageLayout.TopN` keeps the N groups with
the largest or smallest totals, in that order, ties in group-value order. A group with N = 0
keeps every group in group-value order. Checked against the sort fields and Top N settings
Crystal's API reports for the corpus.

Record sorts (kinds 0 and 1) are read but not applied yet: rows print in the order the data
supplies, within their groups ([Known gaps](12-known-gaps.md)).
