using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;
using Obso.HwAssistant.Sdk.Devices;

namespace ObsoHwAssistant.Services;

/// <summary>
/// <see cref="IServiceControl"/> on the real Service Control Manager. Status, stop and start go through
/// <see cref="ServiceController"/>. The start type is changed with the SCM's own ChangeServiceConfig /
/// ChangeServiceConfig2 (what services.msc uses): ServiceController can't change it, sc.exe would mean
/// building and parsing command lines, and writing the registry's Start value directly bypasses the SCM
/// and only takes effect after a reboot. Only called with names from an <see cref="RgbApp.Services"/>
/// allow-list (see <see cref="TakeoverRunner"/>).
/// </summary>
public sealed class WindowsServiceControl : IServiceControl
{
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    static void CheckName(string name)
    {
        // Service names never contain slashes; refusing them keeps the registry read below inside the services key.
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\\', '/']) >= 0) throw new ArgumentException("Not a service name.", nameof(name));
    }

    public ServiceState? Query(string name)
    {
        CheckName(name);
        using var sc = new ServiceController(name);
        ServiceControllerStatus status;
        ServiceStartMode mode;
        try
        {
            status = sc.Status;
            mode = sc.StartType;
        }
        catch (InvalidOperationException) { return null; } // not installed
        var start = mode switch
        {
            ServiceStartMode.Automatic => IsDelayed(name) ? ServiceStart.AutomaticDelayed : ServiceStart.Automatic,
            ServiceStartMode.Manual => ServiceStart.Manual,
            ServiceStartMode.Disabled => ServiceStart.Disabled,
            _ => ServiceStart.Other,
        };
        return new ServiceState(status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending), start);
    }

    /// <summary>Read-only: the SCM keeps "delayed start" as the service key's DelayedAutostart value.</summary>
    static bool IsDelayed(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return key?.GetValue("DelayedAutostart") is int v && v != 0;
    }

    public void StopService(string name)
    {
        CheckName(name);
        using var sc = new ServiceController(name);
        if (sc.Status is ServiceControllerStatus.Stopped) return;
        if (sc.Status is not ServiceControllerStatus.StopPending) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
    }

    public void StartService(string name)
    {
        CheckName(name);
        using var sc = new ServiceController(name);
        if (sc.Status is ServiceControllerStatus.Running) return;
        if (sc.Status is not ServiceControllerStatus.StartPending) sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, Wait);
    }

    public void SetStart(string name, ServiceStart start)
    {
        CheckName(name);
        uint type = start switch
        {
            ServiceStart.Automatic or ServiceStart.AutomaticDelayed => SERVICE_AUTO_START,
            ServiceStart.Manual => SERVICE_DEMAND_START,
            _ => throw new ArgumentOutOfRangeException(nameof(start), "Only Automatic, Automatic (Delayed Start) and Manual are ever set."),
        };
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var svc = OpenServiceW(scm, name, SERVICE_CHANGE_CONFIG | SERVICE_QUERY_CONFIG);
            if (svc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, type, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (type == SERVICE_AUTO_START)
                {
                    var info = new ServiceDelayedAutoStartInfo { DelayedAutostart = start == ServiceStart.AutomaticDelayed ? 1 : 0 };
                    if (!ChangeServiceConfig2W(svc, SERVICE_CONFIG_DELAYED_AUTO_START_INFO, ref info))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    const uint SC_MANAGER_CONNECT = 0x0001;
    const uint SERVICE_QUERY_CONFIG = 0x0001;
    const uint SERVICE_CHANGE_CONFIG = 0x0002;
    const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    const uint SERVICE_AUTO_START = 2;
    const uint SERVICE_DEMAND_START = 3;
    const uint SERVICE_CONFIG_DELAYED_AUTO_START_INFO = 3;

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceDelayedAutoStartInfo { public int DelayedAutostart; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint start, uint errorControl, string? binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? account, string? password, string? displayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, ref ServiceDelayedAutoStartInfo info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary><see cref="IProcessControl"/> on the real process list.</summary>
public sealed class WindowsProcessControl : IProcessControl
{
    /// <summary>How long a program gets to close on its own before it's ended.</summary>
    static readonly TimeSpan Grace = TimeSpan.FromSeconds(4);

    public IReadOnlyList<RunningProcess> List()
    {
        var procs = Process.GetProcesses();
        try { return procs.Select(p => new RunningProcess(p.Id, p.ProcessName)).ToList(); }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    /// <summary>From the process's own main module, never from input. Null for processes we can't read (64/32-bit, protected).</summary>
    public string? ExePath(int id)
    {
        try
        {
            using var p = Process.GetProcessById(id);
            return p.MainModule?.FileName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException) { return null; }
    }

    /// <summary>Asks its window to close (tray apps usually exit on that), then ends it after <see cref="Grace"/>.</summary>
    public bool Close(int id)
    {
        Process p;
        try { p = Process.GetProcessById(id); }
        catch (ArgumentException) { return true; } // already gone
        using (p)
        {
            try
            {
                if (p.HasExited) return true;
                if (p.CloseMainWindow() && p.WaitForExit(Grace)) return true;
                p.Kill();
                return p.WaitForExit(Grace);
            }
            catch (InvalidOperationException) { return true; } // exited meanwhile
        }
    }

    /// <summary>
    /// Starts a program through Explorer, so it runs as the signed-in user without our admin rights,
    /// the way it ran before it was closed.
    /// </summary>
    public void Launch(string exePath)
    {
        if (!File.Exists(exePath)) throw new FileNotFoundException("The program isn't there any more.", exePath);
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using var _ = Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = false, ArgumentList = { exePath } });
    }
}

/// <summary>
/// Windows' "Use Dynamic Lighting on my devices" switch: HKCU\Software\Microsoft\Lighting, DWORD
/// AmbientLightingEnabled (1 on, 0 off), with a value of the same name per device under Devices.
/// Not a documented API: the Settings app keeps it there (seen on our rig, and in public guides).
/// </summary>
public sealed class DynamicLightingRegistry : IDynamicLightingSwitch
{
    const string KeyPath = @"Software\Microsoft\Lighting";
    const string ValueName = "AmbientLightingEnabled";

    public int? Read()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
        return key?.GetValue(ValueName) is int v ? v : null;
    }

    public void Write(int value)
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, writable: true) ?? throw new InvalidOperationException("Windows has no Dynamic Lighting settings here.");
        key.SetValue(ValueName, value is 0 ? 0 : 1, RegistryValueKind.DWord);
    }

    /// <summary>Each device Windows drives with Dynamic Lighting: its key name (holds VID/PID) and own switch.</summary>
    public static IReadOnlyList<(string Key, int? Enabled)> Devices()
    {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath + @"\Devices");
        if (key is null) return [];
        var list = new List<(string, int?)>();
        foreach (var name in key.GetSubKeyNames())
        {
            using var dev = key.OpenSubKey(name);
            list.Add((name, dev?.GetValue(ValueName) is int v ? v : null));
        }
        return list;
    }
}
