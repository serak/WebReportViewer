# Embedding in an ASP.NET Core application

This guide takes an existing ASP.NET Core site on .NET 10 and adds Crystal Reports viewing to it.
New to the library? [Getting started](getting-started.md) is the short version. For how the
pieces work, see [Architecture](../architecture.md).

- [Prerequisites](#prerequisites)
- [1. Add the library](#1-add-the-library)
- [2. Register and map it](#2-register-and-map-it)
- [3. Add your reports](#3-add-your-reports)
- [4. Put the viewer on a page](#4-put-the-viewer-on-a-page)
- [Parameters](#parameters)
- [Database logon and data](#database-logon-and-data)
- [Authorization](#authorization)
- [The `<rpt-viewer>` component](#the-rpt-viewer-component)
- [Options reference](#options-reference)
- [Deployment](#deployment)
- [Troubleshooting](#troubleshooting)

## Prerequisites

Your site needs .NET 10, on any OS. What else depends on the engine
([Choosing an engine](choosing-an-engine.md)):

- **Native renderer** (`AddNativeRptEngine`): nothing else. Runs on Windows, Linux, macOS and in
  containers. PDF only; does not query databases.
- **SAP Crystal engine**: the Crystal runtime on a Windows machine, as below.

| Where (Crystal engine) | What |
| --- | --- |
| Your site | .NET 10. Any OS. |
| The machine that renders (your site's server if it is Windows, otherwise a separate Windows machine) | **SAP Crystal Reports runtime engine for .NET Framework**, version 13.0.x. This is the `CRRuntime_64bit_13_0_xx.msi` (or `_32bit_`) download from SAP, the same runtime used by "Crystal Reports for Visual Studio". Installing it needs administrator rights. |
| Same machine | .NET Framework 4.8. Included in Windows 10 (1903 and later), Windows 11 and Windows Server 2022; installable on older versions. |

Use the 64-bit runtime unless your reports depend on 32-bit database drivers. The Crystal Reports
*designer* (the application used to create reports) does not include this runtime; it is a separate
install.

## 1. Add the library

The package is not published to nuget.org. Use one of these:

**Project reference**, if this repository sits next to your site:

```xml
<ItemGroup>
  <ProjectReference Include="..\WebReportViewer\src\WebReportViewer.AspNetCore\WebReportViewer.AspNetCore.csproj" />
</ItemGroup>
```

**NuGet package from a local folder.** Build the package once:

```
dotnet pack src/WebReportViewer.AspNetCore -c Release -o artifacts
```

then make the folder a package source for your site (in its `nuget.config`) and reference it:

```xml
<!-- nuget.config -->
<packageSources>
  <add key="local" value="C:\path\to\WebReportViewer\artifacts" />
</packageSources>
```

```xml
<!-- your .csproj -->
<PackageReference Include="WebReportViewer.AspNetCore" Version="0.1.0" />
```

Either way, building your site places the worker process in `rptworker\x64` and `rptworker\x86`
next to your application, and `dotnet publish` includes it. This also holds when you build on Linux
or macOS: the package carries prebuilt worker files, which your site deploys and which are used
when it runs on Windows.

## 2. Register and map it

In `Program.cs`:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = "Reports";   // relative to the content root, or an absolute path
});

var app = builder.Build();

app.MapRptViewer();                    // endpoints under /rpt-viewer

app.Run();
```

`MapRptViewer` takes the base path as an argument if `/rpt-viewer` does not suit you:
`app.MapRptViewer("/reports/viewer")`.

**To render with the native renderer** (any OS, no Crystal runtime), register it as well. It
replaces the Crystal engine, before or after `AddRptViewer`:

```csharp
builder.Services.AddNativeRptEngine();
builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = "Reports";
    options.ExportFormats = ["pdf"];   // the native renderer exports PDF only
});
```

**To render with Crystal on another machine** (your site is not on Windows), tell it where the
render node is (see [Deployment](#linux-macos-and-containers)):

```csharp
builder.Services.AddRptEngine(options =>
{
    options.RemoteUrl = new Uri("https://reports-win01.internal:5080/rpt-engine/");
    options.RemoteApiKey = builder.Configuration["RptEngine:RemoteApiKey"];
});
```

or bind the whole section from configuration, which lets the same build run in both modes:

```csharp
builder.Services.AddRptEngine(options => builder.Configuration.GetSection("RptEngine").Bind(options));
```

## 3. Add your reports

Create the `Reports` folder in your site project and copy your `.rpt` files into it. Subfolders are
allowed and become part of the report name (`Sales/Monthly`).

`.rpt` files are not published by default. Add this to your `.csproj`:

```xml
<ItemGroup>
  <Content Include="Reports\**\*.rpt" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Only files inside `ReportsPath` can be requested by a browser.

## 4. Put the viewer on a page

The viewer is a custom HTML element. Load its script once, then use the tag anywhere.

### Razor Pages and MVC

```cshtml
@page
@using System.Text.Json

<h1>Monthly sales</h1>

<rpt-viewer report="Sales/Monthly"
            parameters="@JsonSerializer.Serialize(new { Year = 2024, Region = new[] { "N", "S" } })"
            style="height: 80vh"></rpt-viewer>

@section Scripts {
    <script type="module" src="~/rpt-viewer/assets/rpt-viewer.js"></script>
}
```

Razor HTML-encodes the JSON in the attribute, which is what the browser expects. If your layout has
no `Scripts` section, put the `<script>` tag directly in the page or in `_Layout.cshtml`.

### Blazor

Load the script in `App.razor` (Blazor Web App) or `wwwroot/index.html` (WebAssembly):

```html
<script type="module" src="rpt-viewer/assets/rpt-viewer.js"></script>
```

and use the element in any component:

```razor
@using System.Text.Json

<rpt-viewer report="@Report" parameters="@JsonSerializer.Serialize(Parameters)" style="height: 80vh"></rpt-viewer>

@code {
    [Parameter] public string Report { get; set; } = "Sales/Monthly";
    private Dictionary<string, object> Parameters { get; } = new() { ["Year"] = 2024 };
}
```

`MapRptViewer()` goes in the server project, next to `MapRazorComponents`. For a standalone
WebAssembly app served from somewhere else, set the `endpoint` attribute to the server's viewer URL
and allow that origin with CORS.

### Plain HTML and JavaScript frameworks

```html
<script type="module" src="/rpt-viewer/assets/rpt-viewer.js"></script>

<rpt-viewer id="viewer" report="Sales/Monthly" style="height: 80vh"></rpt-viewer>

<script type="module">
  const viewer = document.getElementById('viewer');
  viewer.parameters = { Year: 2024, Region: ['N', 'S'] };     // same as the "parameters" attribute
  viewer.addEventListener('rpt-load', (e) => console.log(e.detail.pageCount, 'pages'));
  viewer.addEventListener('rpt-error', (e) => console.warn(e.detail.code, e.detail.message));
</script>
```

React, Vue, Angular and Svelte can use the element as-is. Pass `report` as an attribute and set
`parameters` as a property (or as a JSON string attribute).

### Sizing

The element is a block that is 640 pixels high by default. Give it a height with CSS: a fixed
value, `80vh`, or `flex: 1` inside a flex column. It fills the width of its container.

## Parameters

When a report has parameters, the viewer builds a form for them: text, number and date inputs,
yes/no lists, pick lists defined in the report, multiple values, and from/to ranges. Required
parameters must be filled in before the report runs.

You can supply values yourself, from the page or from the server. A parameter with a value is not
required from the user.

| Kind | JSON value | Example |
| --- | --- | --- |
| Text | string | `"Contoso"` |
| Number, currency | number | `2024`, `19.95` |
| Yes/no | boolean | `true` |
| Date | `"yyyy-MM-dd"` | `"2024-01-31"` |
| Date and time | `"yyyy-MM-ddTHH:mm:ss"` | `"2024-01-31T10:30:00"` |
| Time | `"HH:mm:ss"` | `"10:30:00"` |
| Several values | array | `["N", "S"]` |
| Range | object with `from` and `to` | `{ "from": "2024-01-01", "to": "2024-03-31" }` |

- Names are matched without regard to case.
- Dates are wall-clock values. Do not send UTC timestamps such as `toISOString()` output; any time
  zone offset is ignored, not converted.
- Leave out `from` or `to` for an open-ended range. Add `"includeFrom": false` or
  `"includeTo": false` to exclude a bound.
- A parameter of a subreport that is not linked to the main report is addressed as
  `"name@subreport"`. A plain `"name"` also applies to subreport parameters with that name.
- From server code, use .NET values: `int`, `decimal`, `string`, `bool`, `DateTime`, `DateOnly`,
  `TimeOnly`, arrays, and `new RptRange(from, to)`.

### Values the user must not choose

Set them on the server. They replace anything the browser sends, and the viewer does not ask for
them:

```csharp
builder.Services.AddRptViewer(options =>
{
    options.OnReportRequested = context =>
    {
        context.Parameters["TenantId"] = context.HttpContext.User.FindFirst("tenant")!.Value;
        return ValueTask.CompletedTask;
    };
});
```

`OnReportRequested` runs twice per viewing: once when the viewer asks which parameters to prompt
for (`context.Kind == RptRequestKind.Info`) and once when the report runs (`Render`). Set forced
parameters in both, which is what the code above does. Do expensive work, such as loading data,
only for `Render`.

## Database logon and data

A report stores the connection it was designed with, but not the password. Supply the logon on the
server. It is applied to every table of the report and its subreports.

```csharp
builder.Services.AddRptViewer(options =>
{
    // For all reports:
    options.Connection = new RptConnection
    {
        Server = "sql01",
        Database = "Sales",
        UserId = "report_reader",
        Password = builder.Configuration["Reports:DbPassword"],
    };

    // Or per request:
    options.OnReportRequested = context =>
    {
        if (context.ReportName.StartsWith("Finance/"))
        {
            context.Connection = new RptConnection { Server = "sql02", Database = "Finance", IntegratedSecurity = true };
        }
        return ValueTask.CompletedTask;
    };
});
```

Properties left `null` keep the value stored in the report. With `IntegratedSecurity`, the database
sees the Windows account that runs the worker process: your site's account, or the render node's.
`Server` is whatever the report's connection type expects (a server name for OLE DB, a DSN name
for ODBC), and that driver or DSN must exist on the machine that renders.

### With the native renderer

The native renderer runs the report's **SQL commands** (the ones added in the designer with
*Add Command*), with their `{?parameter}` placeholders filled from the parameter values. Numbers go into the
SQL as they are and text parameters as quoted literals (their quotes doubled), as Crystal's
server writes them; anything else is passed as a query parameter, so a value cannot change
the SQL.

It connects over **ODBC** by default: to the data source named like the report's database
(`Server` or `Database` above, else what the report stores), as `UserId` with `Password`. For
reports designed with Crystal's ODBC driver that is the same DSN Crystal used. For other
drivers, such as Crystal's own DB2 driver, either create an ODBC data source with the
database's name, or open the connection yourself with any ADO.NET provider:

```csharp
builder.Services.AddNativeRptEngine(options =>
{
    // Called for every report that needs fresh rows. logon holds the report's database and
    // user, with options.Connection applied on top.
    options.ConnectionFactory = logon => new OdbcConnection(new OdbcConnectionStringBuilder
    {
        Driver = "IBM DB2 ODBC DRIVER",
        ["Database"] = logon.Database,
        ["Hostname"] = "db2.internal",
        ["Port"] = "50000",
        ["UID"] = logon.UserId,
        ["PWD"] = logon.Password,
    }.ConnectionString);
});
```

ODBC needs a driver manager and the database's ODBC driver on the server, which on Linux means
unixODBC and some setup. A provider written for .NET avoids that. For DB2, IBM's own provider
comes in one package per operating system (`Net.IBM.Data.Db2` on Windows, `Net.IBM.Data.Db2-lnx`
on Linux, `Net.IBM.Data.Db2-osx` on macOS) and brings its client libraries with it:

```csharp
using IBM.Data.Db2;

builder.Services.AddNativeRptEngine(options =>
{
    options.ConnectionFactory = logon => new DB2Connection(new DB2ConnectionStringBuilder
    {
        Server = "db2.internal:50000",
        Database = logon.Database,
        UserID = logon.UserId,
        Password = logon.Password,
    }.ConnectionString);
});
```

On Linux, add the package's `clidriver/lib` folder (next to your app's DLLs) to
`LD_LIBRARY_PATH` before the app starts. PostgreSQL (Npgsql), SQL Server
(Microsoft.Data.SqlClient), MySQL (MySqlConnector) and Oracle (Oracle.ManagedDataAccess.Core)
work the same way, with nothing to install outside the app. The engine picks the parameter
markers each provider expects.

To try a connection before you write code, run the [demo app](https://github.com/serak/WebReportViewer.Demo) with the native
renderer and open its **Database** panel: pick a provider, enter a connection string and a password, press
**Test**, then **Use for reports** and **Fresh data**.

It queries when the user presses **Refresh**, when the report has no saved rows, or when the
user picks a command parameter value other than the one the rows were saved with. Otherwise it
prints the saved rows, like Crystal. A `DataSet` you pass with `SetDataSource` always wins.

Linked tables and commands are joined in memory the way their links say (inner, left, right or
full outer, on equal fields). Several that are not linked are joined as Crystal joins them:
every row of the first with every row of the others, which suits the common one-row lookup (a
business date, a bank name). A report that reads a database table directly, without a command,
gets `select <its columns> from <schema>.<table>`. Crystal would add the record selection
formula as a WHERE clause; the native engine reads every row and then keeps those the formula
selects ([Known gaps](../format/12-known-gaps.md#data)).

| `NativeRptEngineOptions` | Default | Meaning |
| --- | --- | --- |
| `ConnectionFactory` | ODBC, DSN = the report's database | Opens the connection for a report. |
| `PositionalParameters` | from the connection type | `?` markers (ODBC, OLE DB, IBM Db2); otherwise named ones, `:p0` for Oracle and `@p0` for the rest |
| `ConnectTimeout` | 30 seconds | Longest wait for the server to accept a connection, also for drivers that ignore their own timeout. |
| `CommandTimeout` | 2 minutes | Longest time one query may run. |

### Feeding a report from your own data

If your application already has the data, or the reports were designed against ADO.NET DataSets,
pass a `DataSet` instead of letting the report query a database:

```csharp
options.OnReportRequested = async context =>
{
    if (context.Kind == RptRequestKind.Render && context.ReportName == "Orders/Invoice.rpt")
    {
        // Reads browser and server values alike: the browser sends JSON, server code sends .NET values.
        int invoiceId = context.GetParameter<int>("InvoiceId");
        DataSet data = await invoices.LoadAsync(invoiceId);
        context.SetDataSource(data);
        // context.SetDataSource(lines, subreport: "Lines");   // a subreport's data
    }
};
```

Table names in the `DataSet` must match the table names the report was designed with.

### Saved data and refresh

A report saved with data renders from that data without touching the database, until the user
presses **Refresh** in the toolbar, which runs it against the data source again. Set
`context.Refresh = true` in `OnReportRequested` to always query fresh data.

## Authorization

The library does not decide who may view reports; your site does. There are two levels.

**Who can use the viewer at all.** `MapRptViewer` returns the route group, so the usual endpoint
conventions apply:

```csharp
app.MapRptViewer().RequireAuthorization();              // any signed-in user
app.MapRptViewer().RequireAuthorization("ReportUsers"); // a policy
```

**Who can view which report.** Decide in `OnReportRequested`:

```csharp
options.OnReportRequested = context =>
{
    if (context.ReportName.StartsWith("Finance/") && !context.HttpContext.User.IsInRole("Finance"))
    {
        context.Deny("You do not have access to finance reports.");
    }
    return ValueTask.CompletedTask;
};
```

A rendered report can only be fetched by the user who rendered it.

**Token-based sites.** With cookie authentication nothing more is needed. If your API expects an
`Authorization` header instead, give the viewer the headers to send:

```js
viewer.headers = () => ({ Authorization: 'Bearer ' + getAccessToken() });
```

The function is called for every request, so it can return a refreshed token, and may be `async`.
The component's script files stay reachable anonymously (they hold no report data), so
`RequireAuthorization()` works on a token-only site too.

## The `<rpt-viewer>` component

### Attributes

| Attribute | Meaning |
| --- | --- |
| `report` | The report to show: its path inside the reports folder. The `.rpt` extension is optional. Changing it loads the new report. |
| `parameters` | Parameter values as a JSON object. |
| `zoom` | `page-width` (default), `page-fit`, or a percentage such as `100`. |
| `page-theme` | How the report pages look on screen: `light` (default, as printed), `dark`, or `auto` (dark when the operating system is). Printing and export always use the report as printed. See [Dark pages](#dark-pages). |
| `endpoint` | Base URL of the viewer endpoints. Only needed when the script is not loaded from them; by default it is derived from the script's own URL, which also works under a path base. |

### Properties and methods

| Member | Meaning |
| --- | --- |
| `parameters` | Get or set the parameter values (an object). Setting it reloads the report. |
| `headers` | Extra request headers: an object, or a function returning one. |
| `labels` | Replace the built-in English texts, for example `viewer.labels = { print: 'Drucken', export: 'Exportieren' }`. |
| `page`, `pageCount` | The current page (settable) and the number of pages. |
| `zoom` | Same values as the attribute. |
| `pageTheme` | Same values as the `page-theme` attribute. |
| `goToPage(n)` | Scroll to a page. |
| `refresh()` | Run the report again against its data source. `refresh({ data: false })` reruns it without discarding saved data. |
| `print()` | Open the browser's print dialog for the report. |
| `export(format)` | Download the report in another format, for example `viewer.export('xlsx')`. |

### Events

| Event | `detail` | When |
| --- | --- | --- |
| `rpt-load` | `{ report, pageCount }` | A report has been rendered and is on screen. |
| `rpt-page` | `{ page, pageCount }` | The current page changed. |
| `rpt-error` | `{ code, message }` | Loading, rendering or exporting failed. Codes are listed in [Architecture](../architecture.md#error-codes). |

Events bubble, so you can listen on a container.

### Styling

The component uses a shadow root, so page styles do not leak in. Customize it with CSS custom
properties and parts:

```css
rpt-viewer {
  --rpt-accent: #0f766e;        /* buttons, focus rings, spinner (default #2563eb) */
  --rpt-surface: #ffffff;       /* toolbar, panels */
  --rpt-surface-alt: #f1f3f9;   /* control groups and inputs */
  --rpt-border: #e3e6ef;
  --rpt-text: #161a26;
  --rpt-muted: #6a7187;
  --rpt-canvas: #e7eaf2;        /* area behind the pages */
  --rpt-danger: #dc2f45;
  --rpt-radius: 8px;            /* corners of the viewer, controls and menus */
  --rpt-font: 14px/1.45 Inter, system-ui, sans-serif;   /* use your site's font */
  border: 0;
}
rpt-viewer::part(toolbar) { padding: 8px 12px; }
rpt-viewer::part(parameters) { flex-basis: 320px; }
rpt-viewer::part(viewport) { background: #111827; }
```

For a dark theme, set the colour variables to dark values; the [demo app](https://github.com/serak/WebReportViewer.Demo)
maps its light and dark themes this way.
As the viewer gets narrower its toolbar drops its button labels, then the search box, then
the zoom controls, so it stays on one row.

### Dark pages

The colour variables theme the viewer around the report; the pages themselves stay white
unless you set `page-theme`:

```html
<rpt-viewer report="Sales" page-theme="auto"></rpt-viewer>
```

```js
viewer.pageTheme = 'dark';   // e.g. when your site switches to its dark theme
```

With `dark` (or `auto` on a dark system) each page is drawn with its lightness inverted, so
white paper becomes near-black and black text becomes light grey, while colours keep their
hue. Pictures and logos are inverted too, so the toolbar then shows a **Show pages as printed**
button that switches the pages back to their real colours. Printing and export always use the
report as printed, whatever the setting. To tune the effect:

```css
rpt-viewer {
  --rpt-page-filter: invert(.9) hue-rotate(180deg);   /* the default; lower the invert for softer contrast */
  --rpt-page-dark: #1a1a1a;                            /* page colour while the page is still drawing */
}
```

### Content Security Policy

The component has not been tested under a strict CSP. It uses: ES module scripts and a module web
worker from the viewer's own origin, a `<style>` element inside its shadow root, and `blob:` URLs
for printing (in a hidden `<iframe>`) and for downloads.

## Options reference

### `RptViewerOptions` (`AddRptViewer`)

| Option | Default | Meaning |
| --- | --- | --- |
| `ReportsPath` | `"Reports"` | Folder with the `.rpt` files, relative to the content root or absolute. |
| `ExportFormats` | `pdf, xlsx, xls, doc, rtf, csv` | Formats offered in the Export menu, in order. Also available: `xlsx-paged`, `xls-data`, `rtf-editable`, `tsv`, `txt`, `xml`, `rpt`. Which ones work depends on the installed runtime's service pack. Set `["pdf"]` with the native renderer. |
| `Connection` | none | Database logon for every report. |
| `OnReportRequested` | none | Callback for authorization, forced parameters, logon and data. |
| `DocumentLifetime` | 20 minutes | How long a rendered report stays available after it was last used. |
| `DetailedErrors` | Development only | Send engine error details to the browser. They are always logged. |

### `RptEngineOptions` (`AddRptEngine`)

| Option | Default | Meaning |
| --- | --- | --- |
| `RemoteUrl` | none | URL of a render node. When set, reports are rendered there instead of locally. |
| `RemoteApiKey` | none | The API key the render node expects. |
| `WorkerBitness` | `Auto` | `X64` or `X86` to force the worker build; it must match the installed runtime. |
| `MaxWorkers` | 2 | How many reports render at the same time. Each uses one worker process. |
| `RecycleAfter` | 50 | A worker process is replaced after this many reports. |
| `Timeout` | 2 minutes | Longest time one report may take. |
| `IdleTimeout` | 5 minutes | An unused worker process is shut down after this long. |
| `WorkerDirectory` | `rptworker` next to the app | Where the worker builds are. |

From configuration, the same names apply:

```json
{
  "RptEngine": {
    "RemoteUrl": "https://reports-win01.internal:5080/rpt-engine/",
    "RemoteApiKey": "…",
    "MaxWorkers": 4,
    "Timeout": "00:05:00"
  }
}
```

### Checking the engine

Inject `IRptEngine` to find out whether reports can be rendered, for a health check or an admin
page:

```csharp
app.MapGet("/health/reports", async (IRptEngine engine) =>
{
    RptEngineStatus status = await engine.GetStatusAsync();
    return status.Available ? Results.Ok(status) : Results.Json(status, statusCode: 503);
});
```

## Deployment

### Docker, with the native renderer

One Linux image runs on Linux, Windows and macOS. See [Running in Docker](docker.md).

### Windows (IIS or Kestrel)

1. Install the SAP Crystal Reports runtime (13.0.x) on the server.
2. `dotnet publish` your site. The output contains `rptworker\x64` and `rptworker\x86`; deploy
   them with the rest.
3. Make sure the published output contains your `Reports` folder (step 3 above).

Notes:

- The worker is a separate process, so the bitness of your site or its IIS application pool does
  not matter. Only the worker has to match the installed runtime, and it is chosen automatically.
- The worker runs under the same Windows account as your site (the application pool identity
  under IIS). That account needs read access to the reports and, for integrated security, access
  to the database.
- Database drivers used by the reports (OLE DB providers, ODBC drivers and DSNs) must be installed
  on the server in the same bitness as the runtime.
- With several instances behind a load balancer, enable session affinity for the viewer path. A
  rendered report lives on the instance that rendered it.

### Linux, macOS and containers

With the native renderer, nothing more is needed: publish and run, or use
[Docker](docker.md). With the Crystal engine, the site runs anywhere and rendering happens on a
Windows machine running the render node:

**On the Windows machine:**

1. Install the SAP Crystal Reports runtime (13.0.x) and the .NET 10 ASP.NET Core runtime.
2. Publish and copy the render node:

   ```
   dotnet publish src/WebReportViewer.EngineHost -c Release -o C:\Services\RptEngineHost
   ```

3. Configure it, in `appsettings.json` or with environment variables:

   ```json
   {
     "Urls": "http://0.0.0.0:5080",
     "RptEngineHost": { "ApiKey": "a long random secret" },
     "RptEngine": { "MaxWorkers": 4 }
   }
   ```

   It refuses to start without an API key.

4. Run it. As a Windows service:

   ```
   sc.exe create RptEngineHost binPath= "C:\Services\RptEngineHost\WebReportViewer.EngineHost.exe" start= auto
   sc.exe start RptEngineHost
   ```

5. Allow the port through the firewall **for your site's servers only**. The node accepts report
   files and database credentials. Put it behind HTTPS (a reverse proxy, or a Kestrel certificate)
   if the traffic crosses a network you do not control.

**On the site:** set `RptEngine:RemoteUrl` and `RptEngine:RemoteApiKey` as shown in step 2. With
environment variables, for example in a container:

```
RptEngine__RemoteUrl=http://reports-win01.internal:5080/rpt-engine/
RptEngine__RemoteApiKey=a long random secret
```

The report files stay with the site and are uploaded with each request, so the node needs no
copies of them. It does need the database drivers and network access to the databases the reports
query, and when reports use integrated security, the service account must have access.

To add the node's endpoints to an existing .NET 10 app on Windows instead of running the separate
host:

```csharp
builder.Services.AddRptEngineHost(options => options.ApiKey = builder.Configuration["RptEngineHost:ApiKey"]);
app.MapRptEngineHost();   // endpoints under /rpt-engine
```

## Troubleshooting

The viewer shows a short message; the full engine error is in the site's log, and in the browser
under **Details** when `DetailedErrors` is on.

| Symptom or code | Likely cause and fix |
| --- | --- |
| `runtime_not_available`, "runtime ... is not installed" | The SAP Crystal Reports runtime for .NET Framework is not installed on the rendering machine. The Crystal Reports designer does not count. |
| `runtime_not_available`, "could not be initialized" | The worker's bitness does not match the installed runtime. Set `RptEngineOptions.WorkerBitness` to `X64` or `X86`. |
| `engine_not_configured` on Linux or macOS | No engine for this OS. Call `AddNativeRptEngine()`, or set `RptEngineOptions.RemoteUrl` to a render node. |
| `unsupported_format` | The native renderer was asked for a format other than PDF. Set `ExportFormats = ["pdf"]`. |
| Fields show `[FieldName]` placeholders (native) | The report was not saved with data and no `DataSet` was passed. |
| `engine_not_configured`, "RptWorker.exe was not found" | The `rptworker` folder was not deployed with the site. |
| `engine_unreachable` | The site cannot reach the render node: wrong URL, firewall, or the node is not running. |
| `forbidden` from a render node | `RemoteApiKey` does not match the node's `ApiKey`. |
| `report_not_found` | The file is not inside `ReportsPath`, or was not published (step 3). On Linux, file names are case-sensitive. |
| `logon_failed` | Missing or wrong database logon. Set `Connection`; check that the driver or DSN exists on the rendering machine in the right bitness. With the native renderer, the detail names the ODBC error; "Data source name not found" means no DSN is named like the report's database (see [With the native renderer](#with-the-native-renderer)). |
| `data_source_error` with the native renderer | A command or table read failed (the detail has the database's message), or the report links its tables or commands, which the native renderer does not query yet. |
| `missing_parameters` | A required parameter has no value. If it should not be asked, set it in `OnReportRequested`. |
| `timeout` | The report takes longer than `Timeout`. Raise it, or make the report's query faster. |
| `license_limit` | Too many reports processed at once for the runtime's license. Lower `MaxWorkers`. |
| A report renders slowly or its layout shifts on the server | Reports saved against a specific printer can behave differently where that printer does not exist. Selecting **No Printer** in the report's page setup is the usual remedy. |
| Export to a format fails while PDF works | Not every format is available in every runtime service pack. Remove it from `ExportFormats` or update the runtime. |

To see whether the engine is ready without opening a report, call `IRptEngine.GetStatusAsync()`
(see [Checking the engine](#checking-the-engine)); the sample site shows the result at the top of
its page.
