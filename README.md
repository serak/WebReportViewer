# WebReportViewer

Show Crystal Reports (`.rpt`) in ASP.NET Core apps on .NET 10, on Windows, Linux, macOS or in
Docker.

The old `CrystalReportViewer` control only exists for ASP.NET Web Forms on .NET Framework. This
project replaces it with:

- **`<rpt-viewer>`**, a browser component with parameter prompts, paging, zoom, text search, print
  and export.
- **`WebReportViewer.AspNetCore`**, a .NET 10 library that serves the component and renders the
  reports with one of two engines:
  - a **native renderer** that reads `.rpt` files itself, runs their SQL commands, and writes
    PDF, on any OS, without the Crystal runtime;
  - **SAP's Crystal engine**, on a Windows machine with the Crystal runtime, for exact output,
    table-based database queries and every export format.

```powershell
dotnet add package WebReportViewer.AspNetCore
```

```csharp
builder.Services.AddNativeRptEngine();
builder.Services.AddRptViewer(options => options.ExportFormats = ["pdf"]);
// ...
app.MapRptViewer();
```

```html
<script type="module" src="/rpt-viewer/assets/rpt-viewer.js"></script>
<rpt-viewer report="Sales/Monthly" style="height: 80vh"></rpt-viewer>
```

## Which engine?

| | Native renderer | SAP Crystal engine |
| --- | --- | --- |
| Runs on | Windows, Linux, macOS, Docker | Windows with the Crystal runtime 13.0.x (or a Windows render node for sites elsewhere) |
| Data | The report's SQL commands (ODBC or any ADO.NET provider), saved data, or a `DataSet` you pass | Also reports that query database tables directly |
| Output | PDF | PDF, Excel, Word, RTF, CSV and more |
| Not yet | Subreports, charts, cross-tabs, conditional formatting, table-based queries | — |

Details in [Choosing an engine](docs/user-guide/choosing-an-engine.md).

## Try it in Docker

```powershell
docker compose up --build
```

then open <http://localhost:8080>. Put `.rpt` files saved with data in
`samples/SampleSite/Reports` first. See [Running in Docker](docs/user-guide/docker.md).

## Documentation

**Using the library** ([`docs/user-guide`](docs/user-guide/README.md))

- [Getting started](docs/user-guide/getting-started.md): a report on a page in ten minutes.
- [Choosing an engine](docs/user-guide/choosing-an-engine.md): native or Crystal.
- [Embedding guide](docs/user-guide/embedding.md): Razor, Blazor and JavaScript frameworks,
  parameters, data, authorization, the component's API and styling, options, deployment,
  troubleshooting.
- [Running in Docker](docs/user-guide/docker.md): one image for Linux, Windows and macOS.

**How it works**

- [Architecture](docs/architecture.md): the parts, how a request flows, the process model,
  security, limits.
- [The `.rpt` file format](docs/format/README.md): everything the native renderer knows about
  the format, chapter by chapter, with a tag catalog.

## Repository layout

| Path | What it is |
| --- | --- |
| `src/WebReportViewer.AspNetCore` | The library (.NET 10): endpoints, engines, the browser component (`assets/`) and the prebuilt Crystal worker (`tools/`). |
| `src/WebReportViewer.RptFormat` | The native `.rpt` reader and PDF renderer. |
| `src/WebReportViewer.Worker` | `RptWorker.exe` (.NET Framework 4.8), the process that hosts SAP's engine. Builds on Windows only. |
| `src/WebReportViewer.EngineHost` | A ready-made Windows render node for sites that do not run on Windows. |
| `samples/SampleSite` | A site that lists and shows the reports in a folder, with a Dockerfile. |
| `tests/WebReportViewer.Tests` | Automated tests. They do not need the Crystal runtime. |
| `tools/` | `rpt-inspect` (a study tool for `.rpt` files), PDF comparison and font-metric scripts. |

## Building and testing

```powershell
dotnet build WebReportViewer.slnx
dotnet test tests/WebReportViewer.Tests
```

Everything except the Worker builds and runs on Linux and macOS too.

**The demo app** lives in its own repository, [WebReportViewer.Demo](https://github.com/OWNER/WebReportViewer.Demo): a
workbench for the viewer and the native renderer with a report library shown as a folder
tree, report uploads, a Database panel for trying connections (ODBC, IBM Db2, PostgreSQL,
SQL Server, MySQL/MariaDB, Oracle, SQLite), engine status and an event log. It uses the
packages this repository builds.

**Packages** for use from a local folder (the demo app picks them up from here):

```powershell
dotnet pack WebReportViewer.slnx -c Release -o artifacts/packages
```

Releases go to nuget.org from GitHub Actions; see [docs/releasing.md](docs/releasing.md).

## Third-party software

The browser component includes [PDF.js](https://github.com/mozilla/pdf.js) (Apache-2.0). The SAP
Crystal Reports runtime is not included and is subject to SAP's licence terms. The native
renderer's understanding of the format builds on work published by
[Majorsilence.Crystal](https://github.com/majorsilence/majorsilence.crystal) and
[rpt-rs](https://github.com/MrSrsen/rpt-rs); see [the format docs](docs/format/README.md#acknowledgements).

## Licence

[Mozilla Public License 2.0](LICENSE). You can use the packages in closed-source and commercial
apps; changes to this library's own files must be shared under the same licence.

WebReportViewer is not affiliated with or endorsed by SAP. Crystal Reports is a trademark of SAP SE.
