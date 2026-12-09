namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>
/// Another program that talks to RGB hardware. Two programs writing to the same device fight: colours
/// flicker or the device locks up. So instead of fighting, we tell the user which program to close.
/// </summary>
/// <param name="Name">What the user knows it as.</param>
/// <param name="Processes">Process names (no .exe), matched case-insensitively.</param>
/// <param name="Brands">Device vendors (as in the device database) it controls; empty = any device.</param>
/// <param name="Advice">What to do about it.</param>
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
            "Quit SignalRGB from its tray icon and turn off \"Start with Windows\" in its settings."),
        new("OpenRGB", ["OpenRGB"], [], "Close OpenRGB, or stop its SDK server."),
        new("Razer Synapse", ["RazerAppEngine", "Razer Synapse 3", "Razer Synapse Service", "RazerSynapse"], ["Razer"],
            "Quit Razer Synapse, or turn off its lighting (Chroma) for the device."),
        new("Corsair iCUE", ["iCUE", "Corsair.Service", "CorsairService"], ["Corsair"],
            "Quit iCUE, or turn off its control of the device."),
        new("ASUS Armoury Crate / Aura", ["ArmouryCrate", "ArmouryCrate.Service", "ArmouryCrate.UserSessionHelper", "AuraService", "Aac3572MbHal_x86", "Aac3572MbHal_x64", "AacKingstonDramHal_x86", "AacKingstonDramHal_x64", "Aac3572DramHal_x86"], ["ASUS"],
            "In Armoury Crate, turn Aura Sync lighting off, or uninstall its Aura component."),
        new("ASRock Polychrome RGB", ["PolychromeRGB", "ASRPolychromeRGB", "AsrPolychrome"], ["ASRock"],
            "Close ASRock Polychrome RGB and stop it starting with Windows."),
        new("Gigabyte RGB Fusion / Control Center", ["RGBFusion", "AorusEngine", "GigabyteUpdateService"], ["Gigabyte"],
            "Close RGB Fusion / Gigabyte Control Center, or turn off its lighting control."),
        new("Gainward EXPERTool", ["EXPERTool"], ["Gainward"], "Close EXPERTool."),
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
