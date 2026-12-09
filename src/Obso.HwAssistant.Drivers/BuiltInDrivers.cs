using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers;

/// <summary>
/// Every driver compiled into the app. Add new protocols here (one line each). Drivers get their
/// transports from here so tests can construct them with fakes instead.
/// </summary>
public static class BuiltInDrivers
{
    /// <param name="hid">USB HID devices.</param>
    /// <param name="i2c">Graphics cards' I²C buses, or null.</param>
    /// <param name="smbus">The motherboard's SMBus, or null (the app has none yet).</param>
    /// <param name="allowUntested">The developer setting <c>lighting.allowUntestedDrivers</c>, read when a device is opened; null for off.</param>
    public static IReadOnlyList<IDeviceDriver> Create(IHidHost hid, II2cHost? i2c, ISmbusHost? smbus = null, Func<bool>? allowUntested = null) =>
    [
        // One line per protocol.
        new Razer.RazerDriver(hid),
        new Asus.AuraUsbDriver(hid),
        new Gpu.PnyGpuDriver(i2c),
        new Gpu.GigabyteVisionDriver(i2c),
        new Gpu.GigabyteMasterDriver(i2c),
        new Corsair.LinkHubDriver(hid, allowUntested),
        new Asrock.PolychromeDriver(smbus),
    ];

    /// <summary>
    /// The app's drivers. There is no SMBus host yet (docs/research/asrock-polychrome.md), so the
    /// motherboard SMBus driver is registered but never opens anything.
    /// </summary>
    /// <param name="allowUntested">The developer setting <c>lighting.allowUntestedDrivers</c>, read when a device is opened; null for off.</param>
    public static DriverRegistry CreateRegistry(Func<bool>? allowUntested = null) =>
        new(Create(new HidSharpHost(), new Nvidia.NvApiI2cHost(), smbus: null, allowUntested));
}
