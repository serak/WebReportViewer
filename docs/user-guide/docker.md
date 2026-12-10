# Running in Docker on Linux, Windows or macOS

With the [native renderer](choosing-an-engine.md) your report site is a plain .NET 10 app. It
needs no Crystal runtime, no Windows, no fonts and no native libraries, so one Linux container
image runs unchanged on:

| Host | Runs the image with |
| --- | --- |
| **Linux** (x64 or Arm64) | Docker Engine or Podman |
| **Windows 10/11, Windows Server** | Docker Desktop, Linux containers (the default, on WSL 2) |
| **macOS** (Intel or Apple silicon) | Docker Desktop, OrbStack, Colima or Podman |

The .NET images are multi-architecture, so the same Dockerfile builds a native Arm64 image on
an Apple-silicon Mac and an x64 image on a PC.

- [Try the sample in one command](#try-the-sample)
- [Containerize your own app](#containerize-your-own-app)
- [Reports: in the image or mounted](#reports-in-the-image-or-mounted)
- [Fonts](#fonts)
- [Dates, numbers and culture](#dates-numbers-and-culture)
- [Data and configuration](#data-and-configuration)
- [Running on each OS](#running-on-each-os)
- [Production notes](#production-notes)
- [Crystal from a container](#crystal-from-a-container)
- [Troubleshooting](#troubleshooting)

## Try the sample

From the repository root:

```powershell
docker compose up --build
```

Open <http://localhost:8080>. The sample lists the reports in `samples/SampleSite/Reports`
(copy a few `.rpt` files saved with data there first) and shows the one you pick. The files
involved are [`compose.yaml`](../../compose.yaml) and
[`samples/SampleSite/Dockerfile`](../../samples/SampleSite/Dockerfile).

To point it at another folder of reports, without changing any file:

```powershell
docker build -f samples/SampleSite/Dockerfile -t rpt-sample .
docker run --rm -p 8080:8080 -v "C:\Reports:/reports:ro" rpt-sample
```

## Containerize your own app

Your app registers the native engine ([Getting started](getting-started.md)):

```csharp
builder.Services.AddNativeRptEngine();
builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = builder.Configuration["Reports:Path"] ?? "Reports";
    options.ExportFormats = ["pdf"];
});
```

Then a two-stage Dockerfile next to your `.csproj`. If you reference the **package**
(`WebReportViewer.AspNetCore`), this is all:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY nuget.config* *.csproj ./
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV LANG=en_US.UTF-8
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MyReports.dll"]
```

If the package comes from a local folder, copy that folder into the build stage and list it
in `nuget.config`, or publish it to your own feed (Azure Artifacts, GitHub Packages, a file
share the build can reach).

If you reference the library **project** instead, the build context must contain both
repositories. Build from their common parent folder and copy both, as
`samples/SampleSite/Dockerfile` does:

```dockerfile
COPY WebReportViewer/src/ WebReportViewer/src/
COPY WebReportViewer/Directory.Build.props WebReportViewer/
COPY MyReports/ MyReports/
RUN dotnet publish MyReports/MyReports.csproj -c Release -o /app
```

Add a `.dockerignore` with `**/bin/` and `**/obj/` so local build output does not end up in the
image.

Build and run:

```powershell
docker build -t my-reports .
docker run --rm -p 8080:8080 my-reports
```

The `aspnet` image listens on port **8080** and runs as the non-root user `app`.

## Reports: in the image or mounted

**In the image.** With `<Content Include="Reports\**\*.rpt" CopyToOutputDirectory="PreserveNewest" />`
in the `.csproj`, `dotnet publish` copies the reports and they ship with each image. Good when
reports change with the code.

**Mounted.** Keep reports outside the image and change them without a rebuild:

```powershell
docker run -p 8080:8080 -e Reports__Path=/reports -v "C:\Reports:/reports:ro" my-reports
```

Mount read-only (`:ro`): the viewer only reads reports. The `app` user must be able to read the
files; on Linux hosts check their permissions (`chmod -R a+rX`).

File names are **case-sensitive** inside a Linux container: `report="orders"` does not find
`Orders.rpt`.

## Fonts

The image needs no fonts. For each font a report uses, the renderer looks for the face in the
container's font folders (`/usr/share/fonts`, `/usr/local/share/fonts`, `~/.fonts`) and in the
folders listed in the `RPT_FONTS` environment variable:

- **Face found**: it is embedded in the PDF (only the characters used), and text looks exactly
  like the designer's.
- **Face not found**: the text is drawn with the PDF standard font of the same kind (Helvetica
  for Arial and other sans-serif faces, Times for serif, Courier for monospaced), **positioned
  and wrapped with Crystal's own Arial, Times or Courier metrics**. The layout is the same;
  only the letter shapes differ slightly.

To embed the real faces, give the container the `.ttf` files your reports use. Microsoft's
fonts (Arial, Tahoma, Verdana...) are licensed with Windows and may not be redistributed in an
image you publish, so mount them at run time from a machine licensed to use them:

```powershell
docker run -p 8080:8080 -e RPT_FONTS=/fonts -v "C:\Windows\Fonts:/fonts:ro" my-reports
```

or bake fonts you are allowed to distribute into a private image:

```dockerfile
COPY fonts/ /usr/local/share/fonts/
```

Fonts whose licence forbids embedding are never embedded; the standard font stands in.

## Dates, numbers and culture

Date fields set to "Windows default" format follow the server's culture, as Crystal follows
the Windows regional settings. In a container the culture comes from `LANG` (or `LC_ALL`):

```dockerfile
ENV LANG=en_GB.UTF-8     # 31/01/2024
ENV LANG=en_US.UTF-8     # 1/31/2024
```

Without `LANG`, .NET uses the invariant culture (`01/31/2024`). The `aspnet` images include ICU,
so any culture works without installing locales. Do not set
`DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`.

Number and currency formats come from the report itself and do not depend on the culture.

## Data and configuration

The native renderer runs a report's SQL commands when it needs fresh rows, and otherwise prints
the data saved in the report ([Embedding, Database logon and data](embedding.md#database-logon-and-data)).
By default it connects over **ODBC**, which the `aspnet` image does not include: add unixODBC
and your database's ODBC driver to the image, or set `NativeRptEngineOptions.ConnectionFactory`
to an ADO.NET provider that needs no ODBC. For DB2 that is IBM's `Net.IBM.Data.Db2-lnx`; set
`ENV LD_LIBRARY_PATH=/app/clidriver/lib` in the Dockerfile so it finds its client libraries
([Embedding](embedding.md#with-the-native-renderer) has an example). Pass the logon as configuration, for example
`-e Reports__Connection__Password=...` with the sample site.

You can also pass a `DataSet` in `OnReportRequested`
([Getting started, step 5](getting-started.md#5-feed-it-your-own-data)), loaded with whatever data
access your app already uses; connection strings come from configuration as usual:

```powershell
docker run -p 8080:8080 `
  -e ConnectionStrings__Sales="Server=sql01;Database=Sales;User Id=reports;Password=..." `
  my-reports
```

Every ASP.NET Core setting can be given as an environment variable, with `__` for `:`. The
ones this library and the sample read:

| Variable | Meaning |
| --- | --- |
| `Reports__Path` | Folder of reports (sample site). |
| `Reports__Engine` | `native` or `crystal` (sample site). |
| `Reports__Connection__Server`, `__UserId`, `__Password` | Database logon for the reports (sample site). |
| `RPT_FONTS` | Extra font folders, separated by `:`. |
| `LANG` | Culture for "Windows default" dates. |
| `ASPNETCORE_HTTP_PORTS` | Port to listen on (default 8080). |
| `ASPNETCORE_ENVIRONMENT` | `Development` sends error details to the browser. |

## Running on each OS

**Linux**

```bash
docker run -d --name reports -p 8080:8080 \
  -v /srv/reports:/reports:ro -e Reports__Path=/reports \
  --restart unless-stopped my-reports
```

**Windows** (PowerShell, Docker Desktop with Linux containers)

```powershell
docker run -d --name reports -p 8080:8080 `
  -v "D:\Reports:/reports:ro" -e Reports__Path=/reports `
  --restart unless-stopped my-reports
```

If Docker Desktop is set to Windows containers, switch it back (tray icon › *Switch to Linux
containers*): the image is a Linux image.

**macOS**

```bash
docker run -d --name reports -p 8080:8080 \
  -v "$HOME/Reports:/reports:ro" -e Reports__Path=/reports \
  --restart unless-stopped my-reports
```

On Apple silicon the build produces an Arm64 image. To build an x64 image for a Linux server
from a Mac, add `--platform linux/amd64` to `docker build`.

## Production notes

- **Several replicas.** A rendered report is kept in the memory of the instance that rendered
  it (for `DocumentLifetime`, 20 minutes by default), and the viewer fetches pages and downloads
  from there. Behind a load balancer, enable **sticky sessions** for the viewer's path
  (`/rpt-viewer`).
- **Health check.** Map an endpoint on `IRptEngine.GetStatusAsync()`
  ([Embedding, Checking the engine](embedding.md#checking-the-engine)) and point the container
  orchestrator's probe at it.
- **Behind a reverse proxy** on a sub-path, call `app.UsePathBase("/reports")`; the component
  finds its endpoints relative to its own script URL.
- **Authorization** works as in any ASP.NET Core app: `app.MapRptViewer().RequireAuthorization()`
  ([Embedding, Authorization](embedding.md#authorization)).
- **Memory.** Rendering holds one report's rows and its PDF in memory. Size the container for
  your largest report.

## Crystal from a container

The SAP Crystal runtime is Windows-only and does not run in a Linux container. If some reports
need it ([Choosing an engine](choosing-an-engine.md#when-you-need-crystal)), keep the site in
its container and render on a Windows **render node**:

```powershell
docker run -p 8080:8080 `
  -e RptEngine__RemoteUrl=http://reports-win01.internal:5080/rpt-engine/ `
  -e RptEngine__RemoteApiKey=... `
  my-reports
```

and register `AddRptEngine` instead of `AddNativeRptEngine`. Setting up the node is described
in [Embedding, Linux, macOS and containers](embedding.md#linux-macos-and-containers). Running the
Crystal runtime itself in a Windows container has not been tested.

## Troubleshooting

| Symptom | Cause and fix |
| --- | --- |
| The report list is empty / `report_not_found` | The volume is not mounted where `Reports__Path` points, or the name's case differs from the file's. `docker exec reports ls /reports` shows what the container sees. |
| `user declined directory sharing` or an empty mount (Docker Desktop) | Docker Desktop must be allowed to share the folder: accept its prompt, or add the folder under *Settings › Resources › File sharing*. |
| `Permission denied` reading a report | The files are not readable by the container's `app` user. Make them world-readable, or run with `--user` matching their owner. |
| Fields print `[FieldName]` | The report has no saved data and no `DataSet` was passed. Save the report with data, or call `SetDataSource`. |
| `data_source_error`, "ODBC is not available" | unixODBC is not in the image. Install it and the database's ODBC driver, or set a `ConnectionFactory`. |
| `logon_failed`, "Data source name not found" | No ODBC data source is named like the report's database. Define it in the image's `odbc.ini`, set `Connection.Server` to one that exists, or set a `ConnectionFactory`. |
| Dates print as `01/31/2024` but should be `31/01/2024` | Set `LANG` to your culture. |
| Text looks slightly different from the designer | The report's fonts are not in the container. Mount them (see [Fonts](#fonts)). |
| Export offers Excel but it fails | Set `ExportFormats = ["pdf"]`; the native renderer exports PDF only. |
| `exec format error` | The image was built for another CPU. Build on the target, or with `--platform`. |
