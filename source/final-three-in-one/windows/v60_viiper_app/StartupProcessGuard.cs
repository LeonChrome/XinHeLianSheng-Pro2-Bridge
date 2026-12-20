using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Y700Switch2V60Viiper;

public static class StartupProcessGuard
{
    private static readonly string[] ManagerNamePrefixes =
    [
        "XinHeLianSheng-VIIPER-aio-v",
        "新和联胜VIIPER版本-aio-v"
    ];

    public static string LastSummary { get; private set; } = "";

    public static string InspectConflictingProcesses()
    {
        int currentId = Environment.ProcessId;
        var detected = new List<string>();
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == currentId) continue;
                    string name = process.ProcessName;
                    if (IsConflictingManager(name) ||
                        (name.Equals("viiper-haptic", StringComparison.OrdinalIgnoreCase) &&
                         IsManagedViiperServer(name, SafeMainModulePath(process))))
                        detected.Add(name + "#" + process.Id);
                }
                catch (Exception) { /* The process may have exited during enumeration. */ }
            }
        }
        LastSummary = "[STARTUP_GUARD] read_only=true possible_conflicts=" +
            (detected.Count == 0 ? "none" : string.Join(" | ", detected));
        WriteStartupLog(LastSummary);
        return LastSummary;
    }

    private static bool IsConflictingManager(string processName)
    {
        if (processName.Equals("Y700Switch2V60Viiper", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("XinHeLianShengPro2Bridge", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("PRO2ControllerAssistant", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("PRO2手柄助手", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return ManagerNamePrefixes.Any(prefix =>
            processName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsManagedViiperServer(string processName, string? path)
    {
        if (!processName.Equals("viiper-haptic", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        return path.Contains(
                   @"PRO2WirelessReceiverControlBoard",
                   StringComparison.OrdinalIgnoreCase) ||
               path.Contains(
                   @"tools\viiper",
                   StringComparison.OrdinalIgnoreCase);
    }

    private static string? SafeMainModulePath(Process process)
    {
        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteStartupLog(string summary)
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PRO2WirelessReceiverControlBoard",
                "v6_logs");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(
                directory,
                "startup_guard_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
            File.WriteAllText(path, summary + Environment.NewLine);
        }
        catch
        {
        }
    }
}
