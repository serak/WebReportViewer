using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;

namespace WebReportViewer.Worker
{
    /// <summary>
    /// Locates the SAP Crystal Reports runtime assemblies in the GAC. This class must not
    /// reference any Crystal type, so it can run when the runtime is not installed.
    /// </summary>
    internal static class CrystalRuntime
    {
        private const string EngineAssembly = "CrystalDecisions.CrystalReports.Engine";
        private const string PublicKeyToken = "692fbea5521e1304";

        /// <summary>
        /// The worker is compiled against assembly version 13.0.4000.0. If the installed runtime
        /// carries a different assembly version, bind to whichever version is in the GAC.
        /// </summary>
        public static void InstallAssemblyResolver()
        {
            AppDomain.CurrentDomain.AssemblyResolve += (sender, e) =>
            {
                var name = new AssemblyName(e.Name);
                if (!name.Name.StartsWith("CrystalDecisions.", StringComparison.OrdinalIgnoreCase) ||
                    name.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string path = FindInGac(name.Name);
                return path == null ? null : Assembly.LoadFrom(path);
            };
        }

        public static RuntimeStatus GetStatus()
        {
            string path = FindInGac(EngineAssembly);
            return new RuntimeStatus
            {
                Installed = path != null,
                Version = path == null ? null : FileVersionInfo.GetVersionInfo(path).FileVersion,
                Is64BitProcess = Environment.Is64BitProcess,
            };
        }

        public static string NotAvailableMessage()
        {
            string bitness = Environment.Is64BitProcess ? "64-bit" : "32-bit";
            return FindInGac(EngineAssembly) == null
                ? "The SAP Crystal Reports runtime engine for .NET Framework is not installed on this server. " +
                  "Install the " + bitness + " runtime (CRRuntime MSI, version 13.0.x) from SAP."
                : "The SAP Crystal Reports runtime could not be initialized in this " + bitness + " worker process. " +
                  "Make sure the " + bitness + " runtime (CRRuntime MSI, version 13.0.x) is installed, " +
                  "or switch the worker bitness to match the installed runtime.";
        }

        private static string FindInGac(string assemblyName)
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string gac = Path.Combine(windows, "Microsoft.NET", "assembly");
            foreach (string flavor in new[] { "GAC_MSIL", Environment.Is64BitProcess ? "GAC_64" : "GAC_32" })
            {
                string dir = Path.Combine(gac, flavor, assemblyName);
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                // Version folders look like "v4.0_13.0.4000.0__692fbea5521e1304".
                string best = Directory.GetDirectories(dir, "v4.0_*__" + PublicKeyToken)
                    .Select(d => new { Dir = d, Version = ParseVersion(Path.GetFileName(d)) })
                    .Where(x => x.Version != null)
                    .OrderByDescending(x => x.Version)
                    .Select(x => Path.Combine(x.Dir, assemblyName + ".dll"))
                    .FirstOrDefault(File.Exists);
                if (best != null)
                {
                    return best;
                }
            }

            return null;
        }

        private static Version ParseVersion(string folderName)
        {
            string[] parts = folderName.Split('_');
            Version version;
            return parts.Length > 1 && Version.TryParse(parts[1], out version) ? version : null;
        }
    }
}
