using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace WebReportViewer.Worker
{
    /// <summary>
    /// Hosts the Crystal Reports engine out of process. Reads one JSON request per line from stdin
    /// and writes one JSON response per line to stdout. Exits when stdin is closed.
    /// </summary>
    internal static class Program
    {
        private const string TestOpsVariable = "RPTWORKER_ENABLE_TEST_OPS";

        // The engine is COM based and expects a single-threaded apartment.
        [STAThread]
        private static int Main(string[] args)
        {
            // Never show crash or "insert disk" dialogs: nobody is there to dismiss them.
            SetErrorMode(SemFailCriticalErrors | SemNoGpFaultErrorBox | SemNoOpenFileErrorBox);

            var utf8 = new UTF8Encoding(false);
            var input = new StreamReader(Console.OpenStandardInput(), utf8);
            var output = new StreamWriter(Console.OpenStandardOutput(), utf8) { NewLine = "\n" };

            // stdout carries the protocol, so anything a library prints must go elsewhere.
            Console.SetOut(Console.Error);
            Console.SetIn(TextReader.Null);

            CrystalRuntime.InstallAssemblyResolver();
            if (args.Length > 0 && args[0] == "--export")
            {
                return ExportFromCommandLine(args);
            }

            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

            string line;
            while ((line = input.ReadLine()) != null)
            {
                if (line.Length == 0)
                {
                    continue;
                }

                WorkerResponse response = Handle(json, line);
                output.WriteLine(json.Serialize(response));
                output.Flush();
            }

            return 0;
        }

        private static WorkerResponse Handle(JavaScriptSerializer json, string line)
        {
            WorkerRequest request;
            try
            {
                request = json.Deserialize<WorkerRequest>(line);
            }
            catch (Exception ex)
            {
                return Failure(null, ErrorCodes.BadRequest, "Malformed request.", ex);
            }

            if (request == null)
            {
                return Failure(null, ErrorCodes.BadRequest, "Empty request.", null);
            }

            try
            {
                switch (request.Op)
                {
                    case "ping":
                        return new WorkerResponse { Id = request.Id, Ok = true, Runtime = CrystalRuntime.GetStatus() };

                    case "info":
                        RequireReport(request);
                        return new WorkerResponse { Id = request.Id, Ok = true, Info = CrystalEngine.GetInfo(request) };

                    case "export":
                        RequireReport(request);
                        if (string.IsNullOrEmpty(request.OutputPath))
                        {
                            return Failure(request.Id, ErrorCodes.BadRequest, "outputPath is required.", null);
                        }

                        CrystalEngine.Export(request);
                        return new WorkerResponse { Id = request.Id, Ok = true };

                    case "sleep":
                        if (Environment.GetEnvironmentVariable(TestOpsVariable) != "1")
                        {
                            goto default;
                        }

                        Thread.Sleep(request.DelayMs);
                        return new WorkerResponse { Id = request.Id, Ok = true };

                    case "crash":
                        if (Environment.GetEnvironmentVariable(TestOpsVariable) != "1")
                        {
                            goto default;
                        }

                        Environment.Exit(3);
                        return null;

                    default:
                        return Failure(request.Id, ErrorCodes.BadRequest, "Unknown operation '" + request.Op + "'.", null);
                }
            }
            catch (Exception ex)
            {
                return Classify(request.Id, ex);
            }
        }

        private static void RequireReport(WorkerRequest request)
        {
            if (string.IsNullOrEmpty(request.ReportPath))
            {
                throw new ArgumentException("reportPath is required.");
            }

            if (!File.Exists(request.ReportPath))
            {
                throw new FileNotFoundException("Report file not found.", request.ReportPath);
            }
        }

        /// <summary>
        /// Converts one report from the command line:
        /// <c>RptWorker.exe --export &lt;report.rpt&gt; &lt;out.pdf&gt; [--param name=value]...</c>
        /// </summary>
        private static int ExportFromCommandLine(string[] args)
        {
            if (args.Length < 3)
            {
                Console.Error.WriteLine("usage: RptWorker.exe --export <report.rpt> <out.pdf> [--param name=value]...");
                return 2;
            }

            var parameters = new Dictionary<string, object>();
            for (int i = 3; i + 1 < args.Length; i += 2)
            {
                if (args[i] != "--param")
                {
                    Console.Error.WriteLine("unknown option '" + args[i] + "' (expected --param name=value)");
                    return 2;
                }

                int equals = args[i + 1].IndexOf('=');
                if (equals <= 0)
                {
                    Console.Error.WriteLine("parameter '" + args[i + 1] + "' is not name=value");
                    return 2;
                }

                parameters[args[i + 1].Substring(0, equals)] = args[i + 1].Substring(equals + 1);
            }

            var request = new WorkerRequest
            {
                Id = "cli",
                Op = "export",
                ReportPath = Path.GetFullPath(args[1]),
                OutputPath = Path.GetFullPath(args[2]),
                Format = "pdf",
                Parameters = parameters,
            };

            try
            {
                RequireReport(request);
                CrystalEngine.Export(request);
                Console.Error.WriteLine("wrote " + request.OutputPath);
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
                for (Exception inner = ex.InnerException; inner != null; inner = inner.InnerException)
                {
                    Console.Error.WriteLine("  " + inner.GetType().Name + ": " + inner.Message);
                }

                return 1;
            }
        }

        /// <summary>
        /// Maps an exception to a stable error code. Crystal exception types are matched by name so
        /// this method never forces the Crystal assemblies to load.
        /// </summary>
        private static WorkerResponse Classify(string id, Exception exception)
        {
            for (Exception ex = exception; ex != null; ex = ex.InnerException)
            {
                string typeName = ex.GetType().Name;
                string message = ex.Message ?? string.Empty;

                if (IsRuntimeLoadFailure(ex))
                {
                    return Failure(id, ErrorCodes.RuntimeNotAvailable, CrystalRuntime.NotAvailableMessage(), exception);
                }

                if (ex is ParameterFormatException)
                {
                    return Failure(id, ErrorCodes.InvalidParameter, message, exception);
                }

                if (typeName == "ParameterFieldCurrentValueException" || Contains(message, "Missing parameter value"))
                {
                    return Failure(id, ErrorCodes.MissingParameters, "The report needs parameter values that were not supplied.", exception);
                }

                if (typeName == "LogOnException" || Contains(message, "logon failed"))
                {
                    return Failure(id, ErrorCodes.LogonFailed, "The report could not log on to its database.", exception);
                }

                if (typeName == "OutOfLicenseException")
                {
                    return Failure(id, ErrorCodes.LicenseLimit, "The Crystal Reports license limit was reached.", exception);
                }

                if (typeName == "LoadSaveReportException" || Contains(message, "Load report failed"))
                {
                    return Failure(id, ErrorCodes.LoadFailed, "The report file could not be loaded.", exception);
                }

                if (typeName == "DataSourceException")
                {
                    return Failure(id, ErrorCodes.DataSourceError, "The report could not read its data source.", exception);
                }

                if (typeName == "ParameterFieldException" || typeName == "InvalidArgumentException")
                {
                    return Failure(id, ErrorCodes.InvalidParameter, "A parameter value was rejected by the report.", exception);
                }

                if (typeName == "ExportException")
                {
                    return Failure(id, ErrorCodes.ExportFailed, "The report could not be exported.", exception);
                }
            }

            if (exception is FileNotFoundException)
            {
                return Failure(id, ErrorCodes.ReportNotFound, "Report file not found.", exception);
            }

            if (exception is ArgumentException)
            {
                return Failure(id, ErrorCodes.BadRequest, exception.Message, exception);
            }

            return Failure(id, ErrorCodes.EngineError, "The report engine failed.", exception);
        }

        private static bool IsRuntimeLoadFailure(Exception ex)
        {
            var notFound = ex as FileNotFoundException;
            if (notFound != null)
            {
                return Contains(notFound.FileName, "CrystalDecisions");
            }

            var loadFailed = ex as FileLoadException;
            if (loadFailed != null)
            {
                return Contains(loadFailed.FileName, "CrystalDecisions");
            }

            var badImage = ex as BadImageFormatException;
            if (badImage != null)
            {
                return true;
            }

            var typeInit = ex as TypeInitializationException;
            if (typeInit != null)
            {
                return Contains(typeInit.TypeName, "CrystalDecisions");
            }

            return ex is DllNotFoundException;
        }

        private static bool Contains(string text, string value)
        {
            return text != null && text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static WorkerResponse Failure(string id, string code, string message, Exception exception)
        {
            return new WorkerResponse
            {
                Id = id,
                Ok = false,
                Error = new WorkerError { Code = code, Message = message, Detail = exception == null ? null : exception.ToString() },
            };
        }

        private const uint SemFailCriticalErrors = 0x0001;
        private const uint SemNoGpFaultErrorBox = 0x0002;
        private const uint SemNoOpenFileErrorBox = 0x8000;

        [DllImport("kernel32.dll")]
        private static extern uint SetErrorMode(uint mode);
    }
}
