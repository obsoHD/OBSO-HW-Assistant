using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Drivers.Tests;

public class RegistryTests
{
    [Fact]
    public void Every_registered_driver_implements_a_known_protocol_once()
    {
        var drivers = BuiltInDrivers.Create(new FakeHidHost(), new FakeI2cHost(new FakeI2c()));
        Assert.All(drivers, d => Assert.True(DeviceDatabase.Protocols.ContainsKey(d.Protocol), d.Protocol));
        Assert.Equal(drivers.Count, drivers.Select(d => d.Protocol).Distinct().Count());
    }
}
