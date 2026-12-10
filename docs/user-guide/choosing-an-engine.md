# Choosing an engine

The viewer, its endpoints and the browser component are the same whatever renders the report.
What renders it is an `IRptEngine`, and there are three to choose from.

| | **Native renderer** | **Crystal, on this machine** | **Crystal, on a render node** |
| --- | --- | --- | --- |
| Register with | `AddNativeRptEngine()` | `AddRptViewer()` alone (the default) | `AddRptEngine(o => o.RemoteUrl = …)` |
| Your site runs on | Windows, Linux, macOS, containers | Windows | Any OS |
| Needs | Nothing | SAP Crystal Reports runtime 13.0.x, .NET Framework 4.8 | A Windows machine with the runtime, running `WebReportViewer.EngineHost` |
| Data | The report's SQL commands (over ODBC or any ADO.NET provider), saved data, or a `DataSet` | The report's own database connection, saved data, or a `DataSet` | Same as Crystal |
| Export formats | PDF | PDF, Excel, Word, RTF, CSV, text, XML, RPT | Same as Crystal |
| Fidelity | Close to Crystal for tabular reports; see the gaps below | Exact (it *is* Crystal) | Exact |
| Speed | Fast: in process, no worker | A worker process per concurrent report | Plus a network round trip |

## When the native renderer is the right choice

- You want to run in **Docker** or on **Linux or macOS** without a Windows machine.
- Your reports are **lists, statements, invoices and grouped summaries**: text, fields,
  lines, boxes, pictures, groups, totals, running totals, Top N, formulas, number and date
  formats.
- Your reports get their data from **SQL commands**, you already have the data in your
  application, or the reports are saved with data.
- PDF (view, print, download) is the output you need.

## When you need Crystal

The native renderer does not draw these yet ([full list](../format/12-known-gaps.md)):

- **subreports**, **charts** and **cross-tabs**;
- **conditional formatting** other than Suppress (formulas that start a new page or change a
  colour); conditional Suppress of sections and objects is applied;
- links that compare other than for equality (equal links are joined, in memory);
- record sorts and the group selection formula (the record selection formula is applied);
- export to Excel, Word or other non-PDF formats.

If some of your reports need Crystal and others do not, run Crystal: it renders all of them.

## Switching

Only the registration changes:

```csharp
// Native, any OS:
builder.Services.AddNativeRptEngine();

// Crystal on this Windows machine: nothing to add, AddRptViewer registers it.

// Crystal on a render node:
builder.Services.AddRptEngine(options =>
{
    options.RemoteUrl = new Uri("https://reports-win01.internal:5080/rpt-engine/");
    options.RemoteApiKey = builder.Configuration["RptEngine:RemoteApiKey"];
});
```

Keep `ExportFormats` to `["pdf"]` with the native renderer, so the Export menu offers only what
it can produce.

To decide at deployment time, read a setting, as the sample site does
(`samples/SampleSite/Program.cs`, setting `Reports:Engine`):

```csharp
if (builder.Configuration["Reports:Engine"] == "native")
{
    builder.Services.AddNativeRptEngine();
}
```

## Checking a report against Crystal

Render it both ways and compare. On a Windows machine with the Crystal runtime, run the sample
site twice, once with `Reports__Engine=native`, and look at the two PDFs side by side.
Contributors can compare them span by span with `tools/compare-pdf.py`
([Verification](../format/13-verification.md)).
