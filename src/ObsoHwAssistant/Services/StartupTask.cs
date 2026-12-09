using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;

namespace ObsoHwAssistant.Services;

/// <summary>
/// "Start with Windows". The app needs admin for sensors, and the Startup folder can't launch
/// elevated apps silently, so this uses a logon scheduled task with highest privileges.
/// Only created/removed when the user flips the toggle in Settings; <see cref="RepairIfNeeded"/>
/// fixes up an existing task.
///
/// The task is defined in XML because plain `schtasks /Create` gives every task a 72-hour
/// execution limit (the scheduler then kills the app) and below-normal priority. The XML is handed
/// to the Task Scheduler as a string over COM, never through a file: a file the elevated app writes
/// and `schtasks` then reads could be swapped in between by a program running as the user.
/// </summary>
public static class StartupTask
{
    const string TaskName = "ObsoHwAssistant";
    const string LegacyTaskName = "CpuMode";

    public static bool IsEnabled() => Run(out _, "/Query", "/TN", TaskName) == 0;

    /// <summary>Registers or deletes the task. Throws (with the scheduler's reason) if it can't.</summary>
    public static void SetEnabled(bool on)
    {
        if (on) { Register(); return; }
        if (Run(out var output, "/Delete", "/TN", TaskName, "/F") != 0 && IsEnabled())
            throw new InvalidOperationException(output.Trim().Length > 0 ? output.Trim() : "schtasks couldn't delete the task.");
    }

    /// <summary>ITaskFolder.RegisterTask(name, xml, TASK_CREATE_OR_UPDATE, userId, password, TASK_LOGON_INTERACTIVE_TOKEN, sddl), late-bound.</summary>
    static void Register()
    {
        const int CreateOrUpdate = 6, LogonInteractiveToken = 3;
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("The Windows Task Scheduler isn't available.");
        dynamic service = Activator.CreateInstance(type) ?? throw new InvalidOperationException("The Windows Task Scheduler isn't available.");
        try
        {
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            folder.RegisterTask(TaskName, TaskXml(), CreateOrUpdate, null, null, LogonInteractiveToken, null);
        }
        catch (COMException e) { throw new InvalidOperationException(e.Message, e); }
        finally { Marshal.FinalReleaseComObject(service); }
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
            SetEnabled(true); // throws if it can't: the old task then stays, so start-with-Windows keeps working
            Run(out _, "/Delete", "/TN", LegacyTaskName, "/F");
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
        var error = p.StandardError.ReadToEndAsync();
        output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10000);
        if (p.ExitCode != 0) output = error.Result + output; // the reason, for the message
        return p.ExitCode;
    }
}
