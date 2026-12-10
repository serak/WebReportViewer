# Architecture

This document explains how WebReportViewer is put together and why. To add it to a site, read
the [user guide](user-guide/README.md).

## The constraint that shapes everything

A `.rpt` file is a proprietary binary format. SAP's Crystal Reports engine renders it, and SAP
ships that engine for .NET as a **Windows-only, .NET Framework 4.x-only** runtime that is partly
COM based. It cannot be loaded into a .NET 10 process, on any platform.

So the design has one rule: **an engine sits behind a narrow interface (`IRptEngine`), and
nothing else depends on it.** The website, the library and the browser component are plain .NET
10 and JavaScript. There are three implementations:

- `NativeRptEngine`: this project's own reader and PDF renderer (`WebReportViewer.RptFormat`),
  in process, on any OS. It covers the common report features, not all of them
  ([Known gaps](format/12-known-gaps.md)).
- `LocalRptEngine`: SAP's engine in a worker process on the same Windows machine.
- `RemoteRptEngine`: SAP's engine on a Windows render node elsewhere.

## The parts

```
 Browser                      Your ASP.NET Core site (.NET 10, any OS)
+----------------+           +---------------------------------------------------+
| <rpt-viewer>   |   HTTP    | WebReportViewer.AspNetCore                        |
|  toolbar       | <-------> |   viewer endpoints   /rpt-viewer/...              |
|  parameter form|           |   ReportLocator      name -> file in Reports      |
|  PDF.js pages  |           |   DocumentStore      rendered output, per viewer  |
+----------------+           |   IRptEngine --------------------+                |
                             +----------------------------------|----------------+
                                                                |
        +------------------------+------------------------------+-----------------------+
        | native, any OS         | Crystal, site on Windows                             | Crystal, site elsewhere
        v                        v                                                      v
  NativeRptEngine          LocalRptEngine                                       RemoteRptEngine
  in process               pool of worker processes                             HTTP + API key
        |                        |                                                      |
        v                        | stdin/stdout, JSON lines                             v
  WebReportViewer.RptFormat      v                                       Render node (Windows, .NET 10)
  .rpt reader, layout,     RptWorker.exe (.NET Framework 4.8)            WebReportViewer.EngineHost
  PDF writer                     |                                       MapRptEngineHost -> LocalRptEngine
                                 v                                                      |
                           SAP Crystal Reports runtime (13.0.x)                         v
                                                                         RptWorker.exe -> SAP runtime
```

| Part | Project | Runs on | Role |
| --- | --- | --- | --- |
| `<rpt-viewer>` | `src/WebReportViewer.AspNetCore/assets/rpt-viewer.js` | Browser | The user interface. Asks the server to run a report, then draws the resulting PDF with PDF.js. |
| Viewer endpoints | `src/WebReportViewer.AspNetCore` | .NET 10, any OS | Serve the component, resolve report names, call your code for authorization and data, keep rendered output. |
| `IRptEngine` | `src/WebReportViewer.AspNetCore/Engine` | .NET 10, any OS | "Read a report's parameters" and "export a report to a file". Everything above it is engine-agnostic. |
| `NativeRptEngine` | `src/WebReportViewer.AspNetCore/Native`, `src/WebReportViewer.RptFormat` | .NET 10, any OS | Reads the `.rpt` file itself, runs its SQL commands (ODBC by default) or reads its saved data, and writes PDF. See [the format docs](format/README.md). |
| `LocalRptEngine` | `src/WebReportViewer.AspNetCore/Engine` | Windows | Manages a pool of `RptWorker.exe` processes. |
| `RemoteRptEngine` | same | Any OS | Sends the report file and request to a render node over HTTP. |
| `RptWorker.exe` | `src/WebReportViewer.Worker` | Windows, .NET Framework 4.8 | The only code that touches Crystal. Loads the `.rpt`, applies logon/data/parameters, exports. |
| Render node | `src/WebReportViewer.EngineHost` | Windows, .NET 10 | Exposes a `LocalRptEngine` over HTTP for sites on other machines. |

The library chooses the engine from configuration: `NativeRptEngine` when you call
`AddNativeRptEngine()`, otherwise `RemoteRptEngine` when `RptEngineOptions.RemoteUrl` is set,
otherwise `LocalRptEngine`. You can also register your own `IRptEngine` before calling
`AddRptViewer`; the tests and the [demo app](https://github.com/OWNER/WebReportViewer.Demo) do this with a fake.

## Why PDF

The engine can export a report to PDF with full fidelity (fonts, charts, subreports, page breaks),
and every browser can draw a PDF through PDF.js. The viewer therefore renders a report **once** to
PDF on the server and does paging, zoom, text selection and search in the browser, with no further
server round trips. Other formats (Excel, Word, CSV...) are produced on demand by running the
report again with the same inputs.

The trade-off is that the viewer is a document viewer, not an interactive Crystal session. See
[Limits](#limits).

## How a request flows

```
Browser                         Site                          Engine
   |  GET  /info?report=X         |                              |
   |----------------------------->|  resolve X inside Reports    |
   |                              |  OnReportRequested(Info)     |
   |                              |  GetReportInfoAsync -------->|  load .rpt, read parameters
   |   parameters to prompt for   |<-----------------------------|
   |<-----------------------------|                              |
   |                              |                              |
   |  (user fills in the form)    |                              |
   |                              |                              |
   |  POST /render {report,       |                              |
   |        parameters, refresh}  |  resolve X again             |
   |----------------------------->|  OnReportRequested(Render)   |
   |                              |  write DataSets to disk      |
   |                              |  ExportAsync(pdf) ---------->|  logon, data, parameters, export
   |   { documentId }             |<-----------------------------|
   |<-----------------------------|  DocumentStore.Add           |
   |                              |                              |
   |  GET /documents/{id}/pdf     |                              |
   |----------------------------->|  stream the stored file      |
   |   PDF (range requests)       |                              |
   |<-----------------------------|                              |
   |                              |                              |
   |  GET /documents/{id}/export/xlsx                            |
   |----------------------------->|  ExportAsync(xlsx) --------->|  same inputs, other format
   |   file download              |<-----------------------------|
   |<-----------------------------|  (kept for repeat downloads) |
```

1. **Info.** The component asks which parameters the report needs. The site resolves the report
   name to a file, runs your `OnReportRequested` callback, and asks the engine for the report's
   parameter definitions. It returns only the parameters a user must supply: not ones the report
   does not use, not linked subreport parameters, and not ones your callback already set.
   Parameter definitions are cached per file until the file changes.
2. **Prompt.** If a required parameter has no value, the component shows its parameter form.
   Otherwise it goes straight to rendering.
3. **Render.** The site runs the callback again (now with the browser's values, which it may
   override), writes any DataSets you supplied to disk, and has the engine export a PDF. The result
   is stored as a *document* with a random id.
4. **Display.** PDF.js loads the document by id. Pages are drawn lazily as they scroll into view
   and released when they scroll away, so long reports do not exhaust browser memory.
5. **Export.** Another format is produced by replaying the stored request with a different format
   key. Each format is generated once per document.

### Endpoints

All are relative to the path passed to `MapRptViewer` (default `/rpt-viewer`).

| Method and path | Purpose |
| --- | --- |
| `GET /assets/{file}` | The component and PDF.js, embedded in the library assembly. |
| `GET /info?report={name}` | Title, parameters to prompt for, enabled export formats. |
| `POST /render` | Body `{ report, parameters, refresh }`. Renders and returns `{ documentId, fileName }`. |
| `GET /documents/{id}/pdf` | The rendered PDF, with HTTP range support. |
| `GET /documents/{id}/export/{format}` | The report in another format, as a download. |

Errors are JSON: `{ "code": "...", "message": "...", "detail": "..." }`. See
[Error codes](#error-codes).

## The worker process

`RptWorker.exe` is a console program with no dependencies beyond .NET Framework and the Crystal
runtime. The site talks to it over its standard input and output, one JSON document per line:

```
-> {"id":"a1","op":"export","reportPath":"C:\\site\\Reports\\Sales.rpt","outputPath":"C:\\...\\report.pdf",
    "format":"pdf","parameters":{"Year":2024},"connection":{"server":"sql01","database":"Sales",...}}
<- {"Id":"a1","Ok":true,...}
```

Operations: `ping` (is the runtime installed, which version, which bitness), `info` (summary and
parameters), `export`. Files are passed by path, never through the pipe.

Inside the worker, the order of operations matters and is fixed: load the report, set DataSets,
apply the database logon to every table (including subreports), refresh if asked, **then** apply
parameters, then export. Changing the data source or refreshing would discard parameters applied
earlier.

Design points:

- **Why a separate process.** Besides being the only way to host a .NET Framework component, it
  contains the engine's failure modes. Crystal is native code that can leak, hang or crash; none
  of that can take the website down.
- **Pooling.** `LocalRptEngine` keeps up to `MaxWorkers` processes (default 2). A process handles
  one request at a time and is reused. Requests beyond the pool size wait.
- **Recycling.** A process is replaced after `RecycleAfter` requests (default 50) to keep engine
  leaks bounded, and shut down after `IdleTimeout` (default 5 minutes) without work.
- **Timeouts and cancellation.** If a request exceeds `Timeout` (default 2 minutes), or the
  browser disconnects during rendering, the process is killed; that is the only reliable way to
  stop the engine. The next request gets a fresh process.
- **No orphans.** The worker exits when its standard input closes, which happens when the site
  stops for any reason, including a crash.
- **Bitness.** The Crystal runtime comes in 32-bit and 64-bit editions and the worker must match
  the one installed. Both builds ship with the library (`rptworker/x64`, `rptworker/x86`). With
  `WorkerBitness = Auto` the library looks for the runtime's registry key and prefers 64-bit; set
  it explicitly if detection picks wrong. The website's own bitness does not matter.
- **Where the worker files come from.** The Worker project can only be built on Windows. Building
  the library on Windows builds both worker flavors and copies them in. On any other OS the
  library uses the prebuilt copies kept in `src/WebReportViewer.AspNetCore/tools/rptworker`, so
  it builds and packs anywhere; such sites render through a render node anyway.
- **Runtime version.** The worker is compiled against Crystal assembly version 13.0.4000.0 but
  does not ship those assemblies. At run time they load from the GAC, where SAP's installer puts
  them; if the installed service pack carries a different assembly version, the worker binds to
  whatever 13.x version is there.
- **Clear failure when the runtime is missing.** All Crystal types are confined to one class
  (`CrystalEngine`), so the worker starts and answers `ping` without the runtime, and reports
  `runtime_not_available` with an explanation instead of crashing.

## The render node

For a site that does not run on Windows, `RemoteRptEngine` performs the same two operations over
HTTP against a render node:

| Method and path | Request | Response |
| --- | --- | --- |
| `GET /rpt-engine/status` | | Engine status JSON. |
| `POST /rpt-engine/info` | multipart: `report` (the .rpt file) | Report information JSON. |
| `POST /rpt-engine/export` | multipart: `request` (JSON: format, refresh, connection, parameters, data sources), `report`, one file part per DataSet | The exported file. |

Every request must carry the API key in the `X-Rpt-Engine-Key` header.

The node is **stateless**: the report file and its DataSets travel with each request, are written
to a scratch folder, and are deleted once the response has been sent. Reports therefore live only
with the site, and any number of sites can share one node. `WebReportViewer.EngineHost` is a
ready-made node (it can run as a Windows service); `MapRptEngineHost` adds the same endpoints to
any .NET 10 app on Windows.

## Rendered documents

`DocumentStore` keeps each rendered report in its own folder under the system temp path
(`<temp>/WebReportViewer/documents/<instance>/<document id>/`): the PDF, the DataSet XML files, and
any other formats exported so far. The request that produced the document is kept in memory so it
can be replayed for exports.

- A document expires `DocumentLifetime` (default 20 minutes) after it was last used, and its folder
  is deleted. If the browser then asks for an export, the component renders the report again and
  retries by itself.
- Everything is deleted when the site shuts down normally. Folders left behind by a crash are
  removed by a later start, once they are more than six hours old.
- The store is **per site instance**. Behind a load balancer with several instances, a viewer's
  requests must reach the instance that rendered its document, so enable session affinity (sticky
  sessions) for the viewer path.

## Security model

The viewer exposes report execution to browsers, so these rules are enforced on the server:

- **Reports folder confinement.** A report name is a path *relative to* `ReportsPath`. Names with
  `..`, absolute paths, drive letters, alternate data streams or control characters are rejected,
  and the resolved path must still be inside the folder. The browser can never name a file
  elsewhere.
- **Your callback has the last word.** `OnReportRequested` runs on every info and render request.
  It can deny the request, and any parameter it sets replaces what the browser sent and is not
  shown in the prompt. Use it for values a user must not choose, such as a tenant or user id.
- **Documents belong to their viewer.** Document ids are 128-bit random values. A document
  rendered by a signed-in user is served only to that same user.
- **Credentials stay on the server.** Database logons are set in server code and are never sent to
  the browser.
- **Engine details stay on the server.** Engine error text can name servers, tables and paths. It
  is always logged, but sent to the browser only when `DetailedErrors` is on (by default: in the
  Development environment only). Browsers otherwise get a fixed message per error code.
- **Rendered reports are not cached.** Document responses are sent with
  `Cache-Control: private, no-store`.
- **The render node requires an API key** and refuses to start without one. The key is compared in
  constant time. The node accepts arbitrary report files and database credentials, so it should
  also be reachable only from your sites (firewall, private network) and use HTTPS when traffic
  leaves a trusted network.

The library does not authenticate users itself. `MapRptViewer` returns the route group so you can
apply your own policy with `RequireAuthorization()`.

## Error codes

| Code | HTTP | Meaning |
| --- | --- | --- |
| `bad_request` | 400 | Malformed request. |
| `missing_parameters` | 400 | The report needs values that were not supplied. The component opens the parameter form. |
| `invalid_parameter` | 400 | A value has the wrong type or was rejected by the report. |
| `unsupported_format` | 400 | Unknown export format, or one not enabled in `ExportFormats`. |
| `forbidden` | 403 | `OnReportRequested` denied the request. (A render node answers 401 for a bad API key.) |
| `report_not_found` | 404 | No such report in the reports folder, or the rendered document expired. |
| `load_failed` | 500 | The file is not a report the engine can open. |
| `logon_failed` | 500 | The report could not log on to its database. |
| `data_source_error` | 500 | The report could not read its data. |
| `export_failed` | 500 | The export itself failed. |
| `engine_error` | 500 | Any other engine failure. |
| `runtime_not_available` | 503 | The SAP runtime is not installed, or its bitness does not match the worker. |
| `engine_not_configured` | 503 | Not on Windows and no `RemoteUrl` set, or the worker files are missing. |
| `engine_unreachable` | 503 | The render node could not be reached. |
| `worker_crashed` | 503 | The worker process exited unexpectedly. |
| `license_limit` | 503 | The Crystal Reports license limit was reached. |
| `timeout` | 504 | Rendering exceeded `Timeout` and was cancelled. |

## Limits

- **Not an interactive Crystal session.** There is no drill-down into groups, no group tree, and
  no report-part navigation. The viewer shows the report as it prints.
- **Dynamic and cascading prompts** (lists of values read from the database) are not populated;
  such parameters appear as plain inputs. Static pick lists defined in the report are shown.
- **Each render and each export format runs the report again.** There is no shared engine session
  between them, so a report whose data changes between two runs can differ between the PDF and a
  later export.
- **The engine is the bottleneck.** Throughput is bounded by `MaxWorkers` and by SAP's license
  limits on concurrent processing.
- **Crystal needs Windows somewhere.** With SAP's engine, cross-platform means the site, not the
  engine. The native renderer needs no Windows, but does not cover every report feature
  ([Known gaps](format/12-known-gaps.md)).

## Testing

`tests/WebReportViewer.Tests` covers:

- the viewer endpoints against a fake engine (name resolution and traversal attempts, prompting
  rules, callback overrides, DataSet hand-over, exports, document ownership, error mapping,
  `RequireAuthorization`);
- the real `RptWorker.exe` process (status, both bitnesses, timeout, cancellation, crash recovery,
  pooling), on Windows only;
- the render-node protocol, with the real `RemoteRptEngine` talking to an in-memory node.

- the native reader and renderer: every record decoder, with records built byte by byte as
  Crystal writes them, plus layout, formats, summaries, groups and PDF output.

The suite runs on Linux and macOS as well, where the worker-process tests are skipped. It does
not need the Crystal runtime and does not exercise Crystal's own rendering.

The [demo app](https://github.com/OWNER/WebReportViewer.Demo) is a workbench site for the browser component (with a fake
engine) and the native renderer (with real reports), on any machine. How the native renderer was
checked against Crystal is in [Verification](format/13-verification.md).
