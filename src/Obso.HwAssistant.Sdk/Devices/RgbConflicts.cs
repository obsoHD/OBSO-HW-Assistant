namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>
/// Another program that talks to RGB hardware. Two programs writing to the same device fight: colours
/// flicker or the device locks up. So instead of fighting, we tell the user which program to close.
/// </summary>
/// <param name="Name">What the user knows it as.</param>
/// <param name="Processes">Process names (no .exe), matched case-insensitively.</param>
/// <param name="Brands">Device vendors (as in the device database) it controls; empty = any device.</param>
/// <param name="Advice">
/// Exactly what to do so the program lets go: which menu or service, in the user's words. Detection
/// is by running process, so the advice must end with those processes gone (switching an effect off
/// inside the program isn't enough).
/// </param>
public sealed record RgbApp(string Name, string[] Processes, string[] Brands, string Advice)
{
    public bool Controls(DeviceEntry device) =>
        Brands.Length == 0 || Brands.Contains(device.Vendor, StringComparer.OrdinalIgnoreCase);
}

public static class RgbConflicts
{
    /// <summary>
    /// Known RGB software. Names for SignalRGB, Razer, ASUS were seen running on a real PC; the others
    /// come from vendor documentation and community reports and may need adding to.
    /// </summary>
    public static IReadOnlyList<RgbApp> Known { get; } =
    [
        new("SignalRGB", ["SignalRgb", "SignalRgbService", "SignalRgbLauncher"], [],
            "Right-click the SignalRGB icon in the tray and choose Exit (closing its window only hides it). " +
            "To keep it from coming back, turn off \"Start with Windows\" in SignalRGB's settings. If SignalRgbService still " +
            "runs, stop the SignalRGB service in Services (Win+R, services.msc) and set it to Manual."),
        new("OpenRGB", ["OpenRGB"], [],
            "Close OpenRGB: right-click its tray icon and choose Quit, or close its window if it has no tray icon. " +
            "If it starts with Windows, remove it in Task Manager → Startup apps."),
        new("Razer Synapse", ["RazerAppEngine", "Razer Synapse 3", "Razer Synapse Service", "RazerSynapse"], ["Razer"],
            "Quit Razer Synapse from its tray icon. Turning Chroma effects off isn't enough: Razer devices stay with Synapse " +
            "while it runs, and part of it is a service. Open Services (Win+R, services.msc), stop \"Razer Synapse Service\" " +
            "(and \"Razer Chroma SDK Service\" if it's listed) and set them to Manual."),
        new("Corsair iCUE", ["iCUE", "Corsair.Service", "CorsairService"], ["Corsair"],
            "Right-click the iCUE icon in the tray and choose Quit. If it comes back, stop the \"Corsair Service\" " +
            "in Services (Win+R, services.msc) and set it to Manual."),
        new("ASUS Armoury Crate / Aura", ["ArmouryCrate", "ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "AuraService", "Aac3572MbHal_x86", "Aac3572MbHal_x64", "AacKingstonDramHal_x86", "AacKingstonDramHal_x64", "Aac3572DramHal_x86"], ["ASUS"],
            "Closing the Armoury Crate window isn't enough: its lighting runs as a service. In Armoury Crate, turn off Aura Sync, " +
            "then open Services (Win+R, services.msc), stop \"LightingService\" (and \"ARMOURY CRATE Service\" if it's listed) " +
            "and set them to Manual. To remove it for good, uninstall the Aura component with ASUS's Armoury Crate Uninstall Tool."),
        new("ASRock Polychrome RGB", ["PolychromeRGB", "ASRPolychromeRGB", "AsrPolychrome"], ["ASRock"],
            "Close ASRock Polychrome RGB from its tray icon, and turn it off in Task Manager → Startup apps so it doesn't start again."),
        new("Gigabyte RGB Fusion / Control Center", ["RGBFusion", "AorusEngine", "GigabyteUpdateService"], ["Gigabyte"],
            "Close RGB Fusion or Gigabyte Control Center from its tray icon and turn it off in Task Manager → Startup apps. " +
            "If GigabyteUpdateService still runs, stop it in Services (Win+R, services.msc) and set it to Manual."),
        new("Gainward EXPERTool", ["EXPERTool"], ["Gainward"],
            "Close EXPERTool from its tray icon, and turn it off in Task Manager → Startup apps so it doesn't start again."),
    ];

    /// <summary>Which known RGB programs are running, given the names of running processes.</summary>
    public static IReadOnlyList<RgbApp> Running(IEnumerable<string> processNames)
    {
        var names = new HashSet<string>(processNames.Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n), StringComparer.OrdinalIgnoreCase);
        return Known.Where(a => a.Processes.Any(names.Contains)).ToList();
    }

    /// <summary>The running programs that would fight over this device.</summary>
    public static IReadOnlyList<RgbApp> For(DeviceEntry device, IEnumerable<RgbApp> running) =>
        running.Where(a => a.Controls(device)).ToList();
}
