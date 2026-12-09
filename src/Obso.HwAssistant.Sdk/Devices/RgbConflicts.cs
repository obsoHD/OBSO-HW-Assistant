namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>
/// Another program that talks to RGB hardware. Two programs writing to the same device fight: colours
/// flicker or the device locks up. So OBSO leaves the device alone while the program's lighting part
/// runs, tells the user how to close it, and can close it for them (<see cref="TakeoverPlan"/>).
/// </summary>
/// <param name="Id">Stable id, saved in takeover records; never change it once shipped.</param>
/// <param name="Name">What the user knows it as.</param>
/// <param name="Processes">
/// The program's <b>lighting components</b>, by process name (no .exe), matched case-insensitively; a
/// single <c>*</c> matches any run of characters (see <see cref="RgbConflicts.NameMatches"/>). Only
/// these count for detection: a suite's other parts (ASUS's ArmouryCrate.Service, Razer Central…)
/// don't drive device lighting, so they don't block a device.
/// </param>
/// <param name="Brands">Device vendors (as in the device database) it controls; empty = any device.</param>
/// <param name="Advice">
/// Exactly what to do so the program lets go: which menu or service, in the user's words. Detection
/// is by running process, so the advice must end with those processes gone (switching an effect off
/// inside the program isn't enough).
/// </param>
public sealed record RgbApp(string Id, string Name, string[] Processes, string[] Brands, string Advice)
{
    /// <summary>
    /// Windows service <b>key</b> names (the "Service name" in a service's properties in services.msc,
    /// not the display name) that drive device lighting. A display name never matches. A takeover stops these and sets them to Manual; nothing else is ever touched.
    /// </summary>
    public string[] Services { get; init; } = [];

    /// <summary>
    /// User-mode lighting processes a takeover closes (gracefully, then killed after a timeout), by
    /// process name, wildcards as in <see cref="Processes"/>. Each must also be in <see cref="Processes"/>.
    /// </summary>
    public string[] Close { get; init; } = [];

    /// <summary>What a takeover leaves alone, in the user's words, for the confirmation dialog.</summary>
    public string Untouched { get; init; } = "";

    /// <summary>
    /// Service and process names in the lists above that come from vendor documentation or community
    /// reports and haven't been seen on a real PC yet (for services: assumed to be the key name). A name that doesn't exist on a PC is simply
    /// skipped, so a wrong guess costs nothing; this list is for the docs and for whoever verifies them.
    /// </summary>
    public string[] Unverified { get; init; } = [];

    public bool Controls(DeviceEntry device) =>
        Brands.Length == 0 || Brands.Contains(device.Vendor, StringComparer.OrdinalIgnoreCase);

    /// <summary>True if <paramref name="processName"/> is one of this program's lighting components.</summary>
    public bool IsLightingProcess(string processName) => Processes.Any(p => RgbConflicts.NameMatches(p, processName));

    /// <summary>True if a takeover may close <paramref name="processName"/>.</summary>
    public bool MayClose(string processName) => Close.Any(p => RgbConflicts.NameMatches(p, processName));

    /// <summary>True if a takeover may stop and reconfigure the service <paramref name="serviceName"/>.</summary>
    public bool MayControlService(string serviceName) => Services.Contains(serviceName, StringComparer.OrdinalIgnoreCase);

    /// <summary>True if a takeover has anything to stop or close for this program.</summary>
    public bool CanTakeOver => Services.Length > 0 || Close.Length > 0;
}

public static class RgbConflicts
{
    /// <summary>
    /// Known RGB software. Every name is in <see cref="RgbApp.Unverified"/> unless it was seen running on
    /// a real PC (SignalRGB's service, ASUS LightingService and its Aac…Hal helpers on our rig).
    /// </summary>
    public static IReadOnlyList<RgbApp> Known { get; } =
    [
        new("signalrgb", "SignalRGB", ["SignalRgb", "SignalRgbService", "SignalRgbLauncher"], [],
            "Right-click the SignalRGB icon in the tray and choose Exit (closing its window only hides it). " +
            "To keep it from coming back, turn off \"Start with Windows\" in SignalRGB's settings. If SignalRgbService still " +
            "runs, stop the SignalRGB service in Services (Win+R, services.msc) and set it to Manual. Or click Take over and OBSO does this for you.")
        {
            Services = ["SignalRgb.Service"],
            Close = ["SignalRgb", "SignalRgbLauncher"],
            Untouched = "SignalRGB stays installed. Its settings, effects and layouts are kept.",
            Unverified = ["SignalRgb", "SignalRgbLauncher"],
        },
        new("openrgb", "OpenRGB", ["OpenRGB"], [],
            "Close OpenRGB: right-click its tray icon and choose Quit, or close its window if it has no tray icon. " +
            "If it starts with Windows, remove it in Task Manager → Startup apps.")
        {
            Close = ["OpenRGB"],
            Untouched = "OpenRGB stays installed and its profiles are kept.",
        },
        new("razer-synapse", "Razer Synapse", ["RazerAppEngine", "Razer Synapse 3", "Razer Synapse Service", "RazerSynapse", "RzSDKService", "RzSDKServer"], ["Razer"],
            "Quit Razer Synapse from its tray icon. Turning Chroma effects off isn't enough: Razer devices stay with Synapse " +
            "while it runs, and part of it is a service. Open Services (Win+R, services.msc), stop \"Razer Synapse Service\" " +
            "(and \"Razer Chroma SDK Service\" and \"Razer Chroma SDK Server\" if they're listed) and set them to Manual. Or click Take over.")
        {
            Services = ["Razer Synapse Service", "Razer Chroma SDK Service", "Razer Chroma SDK Server"],
            Close = ["RazerAppEngine", "Razer Synapse 3", "RazerSynapse"],
            Untouched = "Razer Central, Razer Cortex, the Razer Elevation Service and the Game Manager service keep running. Synapse stays installed.",
            Unverified = ["Razer Synapse Service", "Razer Chroma SDK Service", "Razer Chroma SDK Server",
                "RazerAppEngine", "Razer Synapse 3", "RazerSynapse", "RzSDKService", "RzSDKServer"],
        },
        new("corsair-icue", "Corsair iCUE", ["iCUE", "Corsair.Service", "CorsairService", "iCUEDevicePluginHost"], ["Corsair"],
            "Right-click the iCUE icon in the tray and choose Quit. If it comes back, stop the \"Corsair Service\" " +
            "in Services (Win+R, services.msc) and set it to Manual. Or click Take over.")
        {
            Services = ["CorsairService", "CorsairLLAService"],
            Close = ["iCUE", "iCUEDevicePluginHost"],
            Untouched = "iCUE stays installed with its profiles. Note that iCUE's own fan curves stop with it; set up fans in OBSO's Fans page.",
            Unverified = ["CorsairService", "CorsairLLAService", "iCUE", "Corsair.Service", "iCUEDevicePluginHost"],
        },
        new("asus-aura", "ASUS Armoury Crate / Aura", ["LightingService", "Aac*Hal_x86", "Aac*Hal_x64"], ["ASUS"],
            "Closing the Armoury Crate window isn't enough: its lighting runs as a service and helper programs. In Armoury Crate, turn off Aura Sync, " +
            "then open Services (Win+R, services.msc), stop \"LightingService\" (shown as ASUS AURA SYNC lighting service) and set it to Manual. " +
            "Or click Take over. To remove it for good, uninstall the Aura component with ASUS's Armoury Crate Uninstall Tool.")
        {
            Services = ["LightingService"],
            Close = ["Aac*Hal_x86", "Aac*Hal_x64"],
            Untouched = "Armoury Crate stays installed and running: its own service, fan control, updates and the Aura wallpaper service aren't touched. " +
                "Only its Aura lighting service is stopped and its Aura hardware helpers (Aac…Hal) are closed.",
        },
        new("asrock-polychrome", "ASRock Polychrome RGB", ["PolychromeRGB", "ASRPolychromeRGB", "AsrPolychrome"], ["ASRock"],
            "Close ASRock Polychrome RGB from its tray icon, and turn it off in Task Manager → Startup apps so it doesn't start again.")
        {
            Close = ["PolychromeRGB", "ASRPolychromeRGB", "AsrPolychrome"],
            Untouched = "Polychrome RGB stays installed.",
            Unverified = ["PolychromeRGB", "ASRPolychromeRGB", "AsrPolychrome"],
        },
        new("gigabyte-rgb-fusion", "Gigabyte RGB Fusion / Control Center", ["RGBFusion", "AorusEngine"], ["Gigabyte"],
            "Close RGB Fusion or Gigabyte Control Center from its tray icon and turn it off in Task Manager → Startup apps.")
        {
            Close = ["RGBFusion", "AorusEngine"],
            Untouched = "Gigabyte's software stays installed; its update service isn't touched.",
            Unverified = ["RGBFusion", "AorusEngine"],
        },
        new("gainward-expertool", "Gainward EXPERTool", ["EXPERTool"], ["Gainward"],
            "Close EXPERTool from its tray icon, and turn it off in Task Manager → Startup apps so it doesn't start again.")
        {
            Close = ["EXPERTool"],
            Untouched = "EXPERTool stays installed; GPU clocks and fan settings it applied stay as they are.",
            Unverified = ["EXPERTool"],
        },
    ];

    /// <summary>The known program with this <see cref="RgbApp.Id"/>, or null.</summary>
    public static RgbApp? Find(string? id) => Known.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// Case-insensitive match of a process name against a pattern from the lists above. A pattern has
    /// at most one <c>*</c>, which matches one or more characters ("Aac*Hal_x86" matches
    /// "Aac3572MbHal_x86" but not "AacHal_x86"). A trailing ".exe" on the name is ignored.
    /// </summary>
    public static bool NameMatches(string pattern, string name)
    {
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        int star = pattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0) return string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase);
        var head = pattern[..star];
        var tail = pattern[(star + 1)..];
        return name.Length > head.Length + tail.Length
            && name.StartsWith(head, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(tail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Which known RGB programs have a lighting component running, given the names of running
    /// processes. A suite whose lighting part is stopped (Armoury Crate without LightingService or its
    /// Aura helpers) doesn't count.
    /// </summary>
    public static IReadOnlyList<RgbApp> Running(IEnumerable<string> processNames)
    {
        var names = processNames.ToList();
        return Known.Where(a => names.Any(a.IsLightingProcess)).ToList();
    }

    /// <summary>The running programs that would fight over this device.</summary>
    public static IReadOnlyList<RgbApp> For(DeviceEntry device, IEnumerable<RgbApp> running) =>
        running.Where(a => a.Controls(device)).ToList();
}
