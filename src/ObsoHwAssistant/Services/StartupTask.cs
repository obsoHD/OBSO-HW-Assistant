using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;
using Obso.HwAssistant.Sdk.IO;

namespace ObsoHwAssistant.Services;

/// <summary>
/// "Start with Windows". The app needs admin for sensors, and the Startup folder can't launch
/// elevated apps silently, so this uses a logon scheduled task with highest privileges.
/// Only created/removed when the user flips the toggle in Settings; <see cref="RepairIfNeeded"/>
/// fixes up an existing task.
///
/// The task is registered from XML because plain `schtasks /Create` gives every task a 72-hour
/// execution limit (the scheduler then kills the app) and below-normal priority.
/// </summary>
public static class StartupTask
{
    const string TaskName = "ObsoHwAssistant";
    const string LegacyTaskName = "CpuMode";

    public static bool IsEnabled() => Run(out _, "/Query", "/TN", TaskName) == 0;

    public static bool SetEnabled(bool on)
    {
        if (!on) return Run(out _, "/Delete", "/TN", TaskName, "/F") == 0;
        // Not %TEMP%: a program running as the user could plant a link at a fixed name there, or swap the
        // XML before schtasks reads it and register its own elevated task. The admin-only machine folder
        // can't be changed by non-admins, and the name is random besides.
        string xmlPath;
        try
        {
            xmlPath = Path.Combine(MachineState.EnsureFolder(), $"task-{Path.GetRandomFileName()}.xml");
            SafeFile.WriteAllTextAtomic(MachineState.Root, xmlPath, TaskXml(), Encoding.Unicode); // schtasks expects UTF-16
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Couldn't write the startup task definition: {0}", e.Message);
            return false;
        }
        try { return Run(out _, "/Create", "/TN", TaskName, "/XML", xmlPath, "/F") == 0; }
        finally { SafeFile.Delete(MachineState.Root, xmlPath); }
    }

    /// <summary>
    /// Re-registers an existing task if it was made by an older version (72 h limit, low priority)
    /// or points at a different exe. Does nothing when start-with-Windows is off.
    /// </summary>
    public static void RepairIfNeeded()
    {
        // A development build must never take over the real startup task
        if (Environment.ProcessPath!.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)) return;
        // Renamed from CPU Mode: move its start-with-Windows task over to the new name
        if (Run(out _, "/Query", "/TN", LegacyTaskName) == 0)
        {
            Run(out _, "/Delete", "/TN", LegacyTaskName, "/F");
            SetEnabled(true);
            return;
        }
        if (Run(out var xml, "/Query", "/TN", TaskName, "/XML") != 0) return;
        bool ok = xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>")
                  && xml.Contains(SecurityElement.Escape(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase);
        if (!ok) SetEnabled(true);
    }

    static string TaskXml()
    {
        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var exe = SecurityElement.Escape(Environment.ProcessPath!);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts OBSO HW Assistant in the tray at sign-in.</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT10S</Delay></LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{exe}</Command><Arguments>--tray</Arguments></Exec>
              </Actions>
            </Task>
            """;
    }

    static int Run(out string output, params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks.exe") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        return p.ExitCode;
    }
}
