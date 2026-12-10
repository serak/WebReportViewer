# 13. Verification

Every rule in these notes was checked in one of three ways, from strongest to weakest:

1. **Against Crystal's API.** The SAP Crystal Reports runtime for .NET exposes most settings
   (`ReportDocument`, `ReportDefinition.Sections`, `FieldObject.FieldFormat`, `DataDefinition`,
   `RunningTotalFields`...). A small PowerShell script loads each corpus report through it and
   prints the setting; the same report goes through the parser; the two lists must match for
   every file. Claims marked *verified* passed this test.
2. **Against Crystal's output.** The report is exported to PDF by Crystal and rendered by the
   native renderer, and the two PDFs are compared text span by text span (below). This is how
   layout, text metrics, formats and totals were tuned.
3. **Consistency across files.** A layout that decodes every file in the corpus and yields
   sensible values (dates in range, names that resolve, offsets that stay in the stream).

## Corpora

- **rpt-rs fixtures**: 126 small reports from [rpt-rs](https://github.com/MrSrsen/rpt-rs), each
  exercising one feature (fonts, borders, groups, summaries, formats...), most saved with data.
- **A private corpus** of about 40 production reports, saved with data, with real fonts,
  printers and layouts. It is not in the repository.

## Tools

| Tool | Does |
| --- | --- |
| `tools/RptInspector` (`rpt-inspect`) | Lists streams; decodes, dumps and tree-prints any stream; prints the decoded definition, parameters, saved rows and catalog; renders a PDF; `--timings` times each stage of a render (reading rows, layout, drawing) and the memory it holds. Run with no arguments for its usage. |
| `tools/compare-pdf.py native.pdf crystal.pdf [--tolerance 1]` | Matches text spans between two PDFs by text and reports how many agree on position, moved, are missing or are extra; then the same for rules. Needs PyMuPDF. |
| `tools/parity.py DIR [DIR...]` | The parity check: renders every report in the folders through both engines and compares them word by word ([below](#the-parity-check)). Needs the Crystal runtime and PyMuPDF. |
| `tools/gen-font-metrics.py` | Regenerates `CrystalFontMetrics.Data.cs` from GDI. Windows only. |
| `tests/WebReportViewer.Tests` | Unit tests for every decoder and layout rule, with records built byte by byte as Crystal writes them. |

## Scores

The strict score is the share of pages where **every** text span matches Crystal's position
within 1 point, over the 126 fixtures. It moved as each feature landed:

| Change | Score |
| --- | --- |
| Text metrics, fonts, saved data, dates, formulas | 23.9% |
| Number and currency formats | 27.6% |
| Plain summaries and group names | 28.2% |
| Top/Bottom N groups | 28.8% |
| Hide (Drill-Down OK) areas | 30.4% |

These scores count text spans. The parity check ([below](#the-parity-check)) counts words,
which is stricter (a word's position also depends on the width of the spaces before it), so
its figures are not comparable with this table.

Most remaining failures are reports that use a feature in [Known gaps](12-known-gaps.md) (charts,
conditional suppress, subreports), where whole blocks are missing or extra. On the private
corpus, the two reports tracked page by page (an account statement and a dormant-accounts
list) have 98.4% and 100% of their text spans in place.

## The parity check

`tools/parity.py` measures how close the native renderer is to Crystal on whole folders of
reports, and catches a change that makes a report worse:

```powershell
python tools/parity.py "D:\Reports" "D:\rpt-rs\tests\fixtures\reports"   # first run: about 10 s a report
python tools/parity.py "D:\Reports" --accept                                # keep this run as the baseline
python tools/parity.py "D:\Reports" --only Statement                        # later: just some reports
```

Each report is exported from its saved data twice: by Crystal through `RptWorker.exe`, and by
the native renderer through `rpt-inspect`. Crystal's PDFs are cached and exported again only
when the report file changes, so reruns take seconds. The two PDFs are compared word by word on
each page, and each report gets a status:

| Status | Means |
| --- | --- |
| match | Same page count, at least 99% of the words found on both sides |
| close | At least 90% of the words found on both sides |
| differs | Less than that |
| crystal failed, native failed | One side could not render the report |

`.parity/parity.md` lists every report with its page counts, text score (words found on both
sides), words in place (within `--tolerance`, 1 point by default), missing and extra words, and
`[field]` placeholders, then the most frequent missing and extra words of each report that is
not a match: usually enough to see which feature is behind the gap. `--accept` saves the run as
the baseline; every later run lists what got worse or better than it, and exits with 1 when
anything got worse.

The output holds the reports' data, so `.parity/` is not committed.

## Re-running a check by hand

```powershell
# Render one report natively, with its saved data
dotnet run --project tools/RptInspector -- "C:\reports\Orders.rpt" --pdf native.pdf saved

# Export the same report from Crystal (designer: File › Export › PDF, or the parity check's
# cached .parity/crystal/<name>.pdf), then compare
python tools/compare-pdf.py native.pdf crystal.pdf --tolerance 1
```

When you change a decoder, run it over a whole corpus, not one file: a layout that fits one
report often shifts on the next schema or field width.
