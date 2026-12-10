using WebReportViewer;

var builder = WebApplication.CreateBuilder(args);

// "Reports:Engine" picks how reports are rendered:
//   "crystal" (default)  the SAP Crystal Reports runtime: on this Windows machine, or on a render
//                        node when the "RptEngine" section sets RemoteUrl/RemoteApiKey.
//   "native"             the built-in renderer: any OS, no Crystal runtime, PDF only. Reports
//                        run their SQL commands over ODBC (the DSN they were saved with), or
//                        print their saved data, or a DataSet you pass with SetDataSource.
bool native = string.Equals(builder.Configuration["Reports:Engine"], "native", StringComparison.OrdinalIgnoreCase);
string reportsPath = builder.Configuration["Reports:Path"] ?? "Reports";

if (native)
{
    builder.Services.AddNativeRptEngine();
}
else
{
    builder.Services.AddRptEngine(options => builder.Configuration.GetSection("RptEngine").Bind(options));
}

builder.Services.AddRptViewer(options =>
{
    options.ReportsPath = reportsPath;
    if (native)
    {
        options.ExportFormats = ["pdf"];
    }

    // Database logon for every report, from "Reports:Connection" (Server, Database, UserId,
    // Password). Keep the password in user secrets or the environment:
    //   Reports__Connection__Password=...
    options.Connection = builder.Configuration.GetSection("Reports:Connection").Get<RptConnection>();

    options.OnReportRequested = context =>
    {
        // Examples of what belongs here:
        //   if (!context.HttpContext.User.IsInRole("Finance")) context.Deny();
        //   context.Parameters["TenantId"] = tenantId;        // forced; the user is never asked
        //   context.SetDataSource(dataSet);                   // feed the report from a DataSet
        return ValueTask.CompletedTask;
    };
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

// Add .RequireAuthorization() to restrict who can view reports.
app.MapRptViewer();

// Used by the sample page only: the report list and whether the engine is ready.
app.MapGet("/api/reports", string[] (IWebHostEnvironment environment) =>
{
    string root = Path.Combine(environment.ContentRootPath, reportsPath);
    if (!Directory.Exists(root))
    {
        return [];
    }

    return Directory.EnumerateFiles(root, "*.rpt", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToArray();
});
app.MapGet("/api/engine", (IRptEngine engine, CancellationToken cancellationToken) => engine.GetStatusAsync(cancellationToken));

app.Run();
