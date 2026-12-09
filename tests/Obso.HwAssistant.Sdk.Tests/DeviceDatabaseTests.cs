using Obso.HwAssistant.Sdk.Devices;

namespace Obso.HwAssistant.Sdk.Tests;

public class DeviceDatabaseTests
{
    static string DevicesDir => Path.Combine(AppContext.BaseDirectory, "devices");

    public static IEnumerable<object[]> ShippedDevices() =>
        Directory.GetFiles(DevicesDir, "*.json").Select(f => new object[] { Path.GetFileName(f) });

    static DeviceDatabase LoadShipped()
    {
        var db = new DeviceDatabase();
        foreach (var f in Directory.GetFiles(DevicesDir, "*.json")) db.Add(DeviceDatabase.Parse(File.ReadAllBytes(f)));
        return db;
    }

    [Theory]
    [MemberData(nameof(ShippedDevices))]
    public void Every_shipped_device_is_valid_and_named_after_its_id(string file)
    {
        var e = DeviceDatabase.Parse(File.ReadAllBytes(Path.Combine(DevicesDir, file)));
        Assert.Equal(Path.GetFileNameWithoutExtension(file), e.Id);
    }

    [Fact]
    public void Our_rig_is_recognised_including_the_exact_gpu()
    {
        var inv = new SystemInventory(
        [
            new(new(Bus.Usb, 0x1532, 0x0287), "BlackWidow", "x"),
            new(new(Bus.Usb, 0x1532, 0x0099), "Basilisk", "x"),
            new(new(Bus.Usb, 0x1B1C, 0x0C3F), "Hub", "x"),
            new(new(Bus.Usb, 0x0B05, 0x1939), "Aura", "x"),
            new(new(Bus.Pci, 0x10DE, 0x2C02), "RTX 5080", "x", new SubsystemId(0x10B0, 0xF323)),
        ], "ASUSTeK COMPUTER INC.", "TUF GAMING B550M-PLUS WIFI");
        var ids = LoadShipped().Match(inv).Select(m => m.Entry.Id).Order().ToList();
        Assert.Equal(["asus-aura-usb-aula3", "corsair-icue-link-hub", "gainward-rtx5080-phoenix", "razer-basilisk-v3", "razer-blackwidow-v4"], ids);
    }

    [Fact]
    public void Same_gpu_chip_from_another_maker_is_not_matched_to_an_i2c_driver()
    {
        // An RTX 5080 from a different card maker must not get Gainward's I²C address.
        var inv = new SystemInventory([new(new(Bus.Pci, 0x10DE, 0x2C02), "RTX 5080", "x", new SubsystemId(0x1458, 0x4100))], null, null);
        Assert.Empty(LoadShipped().Match(inv));
    }

    [Fact]
    public void Friends_pc_is_recognised_by_board_model_and_gpu_subsystem()
    {
        var inv = new SystemInventory([new(new(Bus.Pci, 0x10DE, 0x2489), "RTX 3060 Ti", "x", new SubsystemId(0x1458, 0x405A))],
            "ASRock", "  b450   gaming k4 ");
        var found = LoadShipped().Match(inv);
        Assert.Contains(found, m => m.Entry.Id == "asrock-b450-gaming-k4" && m.Device.Id.Bus == Bus.Smbus);
        var gpu = Assert.Single(found, m => m.Entry.Kind == DeviceKind.Gpu);
        Assert.Equal("0x32 0x62", gpu.Entry.Params!["i2cAddresses"]);
    }

    [Fact]
    public void I2c_entries_must_name_the_exact_card()
    {
        var ex = Assert.Throws<DeviceDatabaseException>(() => DeviceDatabase.Parse("""
            { "schema": 1, "id": "bad-gpu", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "pci": [ { "device": "10DE:2C02" } ] } }
            """));
        Assert.Contains("subsystem", ex.Message);
    }

    [Theory]
    // a GPU I²C protocol may only match an exact card by PCI chip and subsystem
    [InlineData("gpu with board rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "board": { "maker": "ASRock", "models": ["B450"] } } }""")]
    [InlineData("gpu with usb rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "usb": ["1234:5678"] } }""")]
    [InlineData("gpu with chip wildcard", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "pci": [ { "device": "10DE:*", "subsystem": "10B0:F323" } ] } }""")]
    [InlineData("gpu with pci and board", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "pci": [ { "device": "10DE:2C02", "subsystem": "10B0:F323" } ], "board": { "maker": "ASRock", "models": ["B450"] } } }""")]
    [InlineData("usb with pci rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "pci": [ { "device": "10DE:2C02", "subsystem": "10B0:F323" } ] } }""")]
    [InlineData("usb with board rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "board": { "maker": "ASRock", "models": ["B450"] } } }""")]
    [InlineData("board with usb rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "asrock-polychrome", "match": { "usb": ["1234:5678"] } }""")]
    [InlineData("board with pci rule", """{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "asrock-polychrome", "match": { "pci": [ { "device": "10DE:2C02", "subsystem": "10B0:F323" } ] } }""")]
    public void Protocols_only_accept_match_rules_for_their_bus(string because, string json)
    {
        var ex = Assert.Throws<DeviceDatabaseException>(() => DeviceDatabase.Parse(json));
        Assert.False(string.IsNullOrEmpty(ex.Message), because);
    }

    [Theory]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": [null] } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "pci": [null] } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "gpu-i2c-pny", "match": { "pci": [ { "device": null, "subsystem": "10B0:F323" } ] } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "asrock-polychrome", "match": { "board": { "maker": "ASRock", "models": null } } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "asrock-polychrome", "match": { "board": { "maker": null, "models": ["B450"] } } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": ["1234:5678"] }, "zones": [null] }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": null }""")]
    [InlineData("""{ "schema": 1, "id": null, "vendor": null, "product": "Y", "protocol": null, "match": { "usb": ["1234:5678"] } }""")]
    public void Null_entries_are_rejected_cleanly(string json) =>
        Assert.Throws<DeviceDatabaseException>(() => DeviceDatabase.Parse(json));

    [Theory]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "run-my-code", "match": { "usb": ["1234:5678"] } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": ["12345678"] } }""")]
    [InlineData("""{ "schema": 1, "id": "X!", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": ["1234:5678"] } }""")]
    [InlineData("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": ["1234:5678"] }, "zones": [ { "name": "a", "leds": 0 } ] }""")]
    public void Bad_device_files_are_rejected(string json) =>
        Assert.Throws<DeviceDatabaseException>(() => DeviceDatabase.Parse(json));

    [Fact]
    public void Numeric_params_accept_hex_and_decimal()
    {
        var e = DeviceDatabase.Parse("""{ "schema": 1, "id": "x1", "vendor": "X", "product": "Y", "protocol": "razer-hid", "match": { "usb": ["1234:5678"] }, "params": { "a": "0x49", "b": "23" } }""");
        Assert.Equal(0x49, e.Param("a"));
        Assert.Equal(23, e.Param("b"));
        Assert.Null(e.Param("missing"));
    }

    [Fact]
    public void Hardware_report_has_ids_but_no_paths_or_serials()
    {
        var inv = new SystemInventory(
        [
            new(new(Bus.Pci, 0x10DE, 0x2489), "NVIDIA GeForce RTX 3060 Ti", @"PCI\VEN_10DE&DEV_2489&SUBSYS_405A1458\4&SECRET123", new SubsystemId(0x1458, 0x405A), "Display"),
            new(new(Bus.Pci, 0x10DE, 0x228B), "NVIDIA High Definition Audio", @"PCI\VEN_10DE&DEV_228B\4&SECRET456", new SubsystemId(0x1458, 0x405A), "MEDIA"),
            new(new(Bus.Pci, 0x8086, 0x7A60), "Intel USB 3.2 eXtensible Host Controller", @"PCI\VEN_8086&DEV_7A60\3&SECRET789", null, "USB"),
            new(new(Bus.Usb, 0x1532, 0x0099), "Razer Basilisk V3", @"USB\VID_1532&PID_0099\SERIALXYZ"),
            new(new(Bus.Usb, 0x0781, 0x5581), "SanDisk USB stick", @"USB\VID_0781&PID_5581\SERIAL2"),
        ], "ASRock", "B450 Gaming K4");
        var text = HardwareReport.Build(inv, [], [RgbConflicts.Known[0]], "Windows 11 26100", "0.2.0");
        Assert.Contains("1458:405A", text);
        Assert.Contains("USB 1532:0099", text);
        Assert.Contains("B450 Gaming K4", text);
        Assert.Contains("SignalRGB", text);
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain("SERIAL", text);
        Assert.DoesNotContain("SanDisk", text);
        // only display adapters count as graphics cards, not the GPU's audio or the chipset's USB
        Assert.DoesNotContain("High Definition Audio", text);
        Assert.DoesNotContain("eXtensible", text);
    }

    [Fact]
    public void Conflicts_match_by_brand_so_smbus_devices_are_covered()
    {
        var db = LoadShipped();
        var asrock = db.Entries.Single(e => e.Id == "asrock-b450-gaming-k4");
        var razer = db.Entries.Single(e => e.Id == "razer-basilisk-v3");
        var running = RgbConflicts.Running(["PolychromeRGB.exe", "SignalRgbService"]);
        Assert.Equal(2, RgbConflicts.For(asrock, running).Count);
        Assert.Equal(["SignalRGB"], RgbConflicts.For(razer, running).Select(a => a.Name));
    }
}
