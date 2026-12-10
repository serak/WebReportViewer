using System.Runtime.Versioning;
using Microsoft.Win32;

namespace WebReportViewer.Engine;

/// <summary>Finds the RptWorker.exe build that matches the installed Crystal Reports runtime.</summary>
internal static class WorkerLocator
{
    private const string RuntimeKey = @"SOFTWARE\SAP BusinessObjects\Crystal Reports for .NET Framework 4.0";

    public static string Resolve(RptEngineOptions options)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new RptEngineException(
                RptErrorCodes.EngineNotConfigured,
                "Reports are rendered by the SAP Crystal Reports runtime, which only runs on Windows. " +
                "Set RptEngineOptions.RemoteUrl to a render node running on Windows.");
        }

        string directory = options.WorkerDirectory ?? Path.Combine(AppContext.BaseDirectory, "rptworker");
        string arch = options.WorkerBitness switch
        {
            RptWorkerBitness.X64 => "x64",
            RptWorkerBitness.X86 => "x86",
            _ => DetectArch(),
        };

        string path = Path.GetFullPath(Path.Combine(directory, arch, "RptWorker.exe"));
        if (!File.Exists(path))
        {
            throw new RptEngineException(
                RptErrorCodes.EngineNotConfigured,
                "The report worker process (RptWorker.exe) was not found.",
                $"Expected at: {path}");
        }

        return path;
    }

    [SupportedOSPlatform("windows")]
    private static string DetectArch()
    {
        if (Environment.Is64BitOperatingSystem && IsRuntimeRegistered(RegistryView.Registry64))
        {
            return "x64";
        }

        if (IsRuntimeRegistered(RegistryView.Registry32))
        {
            return "x86";
        }

        return Environment.Is64BitOperatingSystem ? "x64" : "x86";
    }

    [SupportedOSPlatform("windows")]
    private static bool IsRuntimeRegistered(RegistryView view)
    {
        try
        {
            using RegistryKey root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using RegistryKey? key = root.OpenSubKey(RuntimeKey);
            return key is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
