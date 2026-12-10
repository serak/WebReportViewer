// A render node: run this on a Windows machine that has the SAP Crystal Reports runtime, and point
// sites on other machines (Linux, containers, macOS) at it with RptEngineOptions.RemoteUrl.
//
// Configuration (appsettings.json, environment variables or command line):
//   RptEngineHost:ApiKey   required; callers must send the same value as RptEngineOptions.RemoteApiKey
//   RptEngine:*            optional worker settings, e.g. RptEngine:MaxWorkers, RptEngine:WorkerBitness
//   Urls                   where to listen, e.g. http://0.0.0.0:5080

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService();

builder.Services.AddRptEngine(options => builder.Configuration.GetSection("RptEngine").Bind(options));
builder.Services.AddRptEngineHost(options => options.ApiKey = builder.Configuration["RptEngineHost:ApiKey"]);

var app = builder.Build();
app.MapRptEngineHost();
app.Run();
