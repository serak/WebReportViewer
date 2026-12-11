# Getting started

Show a Crystal Reports `.rpt` file in an ASP.NET Core app on .NET 10, in about ten minutes.
This walkthrough uses the **native renderer**, which runs on Windows, Linux and macOS with
nothing else installed. [Choosing an engine](choosing-an-engine.md) explains when you want the
SAP Crystal engine instead; switching later is one line.

## What you need

- The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- A clone of this repository (the package is not on nuget.org yet).
- A report **saved with data** (*File › Save Data with Report* in the Crystal designer), or data
  of your own to feed it (step 5).

## 1. Create the app

```powershell
dotnet new web -o MyReports
cd MyReports
```

## 2. Reference the library

Install the package from nuget.org:

```powershell
dotnet add package WebReportViewer.AspNetCore
```

or reference the project directly:

```powershell
dotnet add reference ..\WebReportViewer\src\WebReportViewer.AspNetCore\WebReportViewer.AspNetCore.csproj
```

or build a package once and install it from a folder:

```powershell
dotnet pack ..\WebReportViewer\src\WebReportViewer.AspNetCore -c Release -o C:\packages
dotnet add package WebReportViewer.AspNetCore --version 0.1.0 --source C:\packages
```

## 3. Register the viewer

Replace `Program.cs` with:

```csharp
using WebReportViewer;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddNativeRptEngine();      // render with the built-in renderer: any OS, PDF
builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = "Reports";        // relative to the content root, or absolute
    options.ExportFormats = ["pdf"];        // the native renderer exports PDF
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapRptViewer();                         // endpoints and the component under /rpt-viewer

app.Run();
```

## 4. Add a report and a page

Create a `Reports` folder and copy your `.rpt` file into it, for example `Reports/Orders.rpt`.
Tell the build to publish reports, in `MyReports.csproj`:

```xml
<ItemGroup>
  <Content Include="Reports\**\*.rpt" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

Create `wwwroot/index.html`:

```html
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>Orders</title>
  <script type="module" src="/rpt-viewer/assets/rpt-viewer.js"></script>
  <style>
    body { margin: 0; height: 100vh; display: flex; flex-direction: column; }
    rpt-viewer { flex: 1; }
  </style>
</head>
<body>
  <rpt-viewer report="Orders"></rpt-viewer>
</body>
</html>
```

Run it:

```powershell
dotnet run
```

Open the URL it prints. The viewer renders the report to PDF on the server and shows its pages,
with a toolbar for paging, zoom, print and export, and a form for any parameters.

## 5. Feed it your own data

A report saved with data prints that data. To print current data, pass a `DataSet` whose table
and column names match the ones the report was designed with:

```csharp
using System.Data;   // at the top of Program.cs

builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = "Reports";
    options.ExportFormats = ["pdf"];
    options.OnReportRequested = async context =>
    {
        if (context.Kind == RptRequestKind.Render && context.ReportName == "Orders.rpt")
        {
            int year = context.GetParameter<int>("Year");
            DataSet data = await orders.LoadAsync(year);   // your own data access
            context.SetDataSource(data);
        }
    };
});
```

The native renderer uses the first table that has rows. Columns are matched to the report's
field names, ignoring case.

## Next

- [Embedding guide](embedding.md): Razor, Blazor and JavaScript frameworks, parameters,
  authorization, styling, every option.
- [Running in Docker](docker.md): one image for Linux, Windows and macOS.
- [Choosing an engine](choosing-an-engine.md): native or SAP Crystal, and what each can do.
