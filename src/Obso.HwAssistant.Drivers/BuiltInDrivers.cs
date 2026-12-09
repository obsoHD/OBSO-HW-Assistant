using Obso.HwAssistant.Drivers.Transport;
using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers;

/// <summary>
/// Every driver compiled into the app. Add new protocols here (one line each). Drivers get their
/// transports from here so tests can construct them with fakes instead.
/// </summary>
public static class BuiltInDrivers
{
    public static IReadOnlyList<IDeviceDriver> Create(IHidHost hid, II2cHost? i2c) =>
    [
        new Razer.RazerDriver(hid),
        // Drivers are added here as their protocols land.
        new Asus.AuraUsbDriver(hid),
    ];

    public static DriverRegistry CreateRegistry() => new(Create(new HidSharpHost(), null));
}
