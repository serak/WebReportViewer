# WebReportViewer.RptFormat

Reads Crystal Reports (`.rpt`) files in plain .NET, on any OS, without the SAP Crystal Reports
runtime: the OLE2 compound-file container, the report definition (sections, objects, formulas,
parameters, groups, summaries, database tables and SQL commands), the data saved with the
report, and a native PDF renderer.

```csharp
using WebReportViewer.RptFormat;

RptDefinition report = RptDefinition.Read("Sales.rpt");
foreach (RptParameter parameter in report.Parameters)
    Console.WriteLine(parameter.Name);

byte[] pdf = RptPdfRenderer.RenderPages(report);
File.WriteAllBytes("Sales.pdf", pdf);
```

To show reports in an ASP.NET Core site, use **WebReportViewer.AspNetCore**, which builds on
this package. Not affiliated with or endorsed by SAP; Crystal Reports is a trademark of SAP SE.
