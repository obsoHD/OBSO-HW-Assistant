using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Obso.HwAssistant.Sdk.Devices;

/// <summary>What this PC has, as far as lighting is concerned. Built by the host's scan.</summary>
/// <param name="Devices">USB and PCI devices.</param>
/// <param name="BoardMaker">Motherboard manufacturer, e.g. "ASRock".</param>
/// <param name="BoardModel">Motherboard model, e.g. "B450 Gaming K4".</param>
public sealed record SystemInventory(IReadOnlyList<DetectedDevice> Devices, string? BoardMaker, string? BoardModel);

/// <summary>How an entry recognises its device. Any one rule matching is enough.</summary>
public sealed class DeviceMatch
{
    /// <summary>USB ids as "VVVV:PPPP".</summary>
    public List<string>? Usb { get; set; }
    /// <summary>PCI devices; a subsystem narrows it to one card maker and model.</summary>
    public List<PciMatch>? Pci { get; set; }
    /// <summary>Motherboard maker and models, for SMBus controllers that have no USB id.</summary>
    public BoardMatch? Board { get; set; }
}

public sealed class PciMatch
{
    /// <summary>"VVVV:DDDD". The matcher understands "VVVV:*", but validation refuses it for I²C protocols, the only ones that use PCI rules today.</summary>
    public string Device { get; set; } = "";
    /// <summary>"VVVV:DDDD" subsystem (card maker : model). Required for I²C devices.</summary>
    public string? Subsystem { get; set; }
}

public sealed class BoardMatch
{
    public string Maker { get; set; } = "";
    public List<string> Models { get; set; } = [];
}

public sealed class ZoneSpec
{
    public string Name { get; set; } = "";
    public int Leds { get; set; }
}

/// <summary>
/// One device model in the database: how to recognise it, which protocol drives it and that
/// protocol's parameters. Plain data: it can only choose a compiled-in protocol and fill in numbers.
/// </summary>
public sealed class DeviceEntry
{
    public const int CurrentSchema = 1;

    public int Schema { get; set; } = CurrentSchema;
    public string Id { get; set; } = "";
    public string Vendor { get; set; } = "";
    public string Product { get; set; } = "";
    public DeviceKind Kind { get; set; } = DeviceKind.Other;
    public SupportLevel Support { get; set; } = SupportLevel.Planned;
    /// <summary>Protocol id, see <see cref="DeviceDatabase.Protocols"/>.</summary>
    public string Protocol { get; set; } = "";
    public DeviceMatch Match { get; set; } = new();
    /// <summary>Protocol parameters, e.g. "i2cAddress": "0x49". Numbers are written as text.</summary>
    public Dictionary<string, string>? Params { get; set; }
    public List<ZoneSpec>? Zones { get; set; }
    /// <summary>
    /// Key-geometry file for keyboards: the id of <c>devices/layouts/&lt;layout&gt;.json</c>
    /// (see <see cref="Lighting.KeyLayoutFile"/>). Optional.
    /// </summary>
    public string? Layout { get; set; }
    public string Notes { get; set; } = "";
    /// <summary>Issue or document the facts came from.</summary>
    public string? Source { get; set; }

    /// <summary>A numeric parameter (decimal or 0x hex), or null if missing.</summary>
    public int? Param(string name) =>
        Params is not null && Params.TryGetValue(name, out var s) && DeviceDatabase.TryParseNumber(s, out var v) ? v : null;
}

public sealed class DeviceDatabaseException(string message) : Exception(message);

/// <summary>The bus a protocol talks over, which limits how its devices may be matched.</summary>
public enum ProtocolBus
{
    /// <summary>A USB device: matched by USB id only.</summary>
    Usb,
    /// <summary>
    /// The graphics card's I²C bus. Writing to the wrong address can hurt other hardware, so these
    /// match only by PCI rules naming an exact chip and an exact subsystem (card maker and model).
    /// </summary>
    GpuI2c,
    /// <summary>The motherboard's SMBus: matched by board maker and model only.</summary>
    BoardSmbus,
}

/// <summary>Loads, validates and matches device entries.</summary>
public sealed partial class DeviceDatabase
{
    public const int MaxBytes = 64 * 1024;

    /// <summary>
    /// Protocols the app knows, keyed by id, with the bus each one talks over. The bus decides
    /// which match rules an entry may use, see <see cref="ProtocolBus"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, ProtocolBus> Protocols { get; } = new Dictionary<string, ProtocolBus>
    {
        ["razer-hid"] = ProtocolBus.Usb,
        ["corsair-bragi"] = ProtocolBus.Usb,
        ["asus-aura-usb"] = ProtocolBus.Usb,
        ["asrock-polychrome"] = ProtocolBus.BoardSmbus,
        ["gpu-i2c-pny"] = ProtocolBus.GpuI2c,
        ["gpu-i2c-gigabyte-vision"] = ProtocolBus.GpuI2c,
        ["gpu-i2c-gigabyte-master"] = ProtocolBus.GpuI2c,
    };

    static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 8,
        ReadCommentHandling = JsonCommentHandling.Skip,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,63}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^([0-9A-Fa-f]{4}):([0-9A-Fa-f]{4}|\\*)$")]
    private static partial Regex PairPattern();

    readonly List<DeviceEntry> _entries = [];
    public IReadOnlyList<DeviceEntry> Entries => _entries;

    public void Add(DeviceEntry e)
    {
        if (_entries.Any(x => x.Id == e.Id)) throw new DeviceDatabaseException($"Duplicate device id '{e.Id}'.");
        _entries.Add(e);
    }

    public static DeviceEntry Parse(byte[] utf8)
    {
        if (utf8.Length > MaxBytes) throw new DeviceDatabaseException("Device file is too large.");
        DeviceEntry? e;
        try { e = JsonSerializer.Deserialize<DeviceEntry>(utf8, Options); }
        catch (JsonException ex) { throw new DeviceDatabaseException($"Not a valid device file: {ex.Message}"); }
        if (e is null) throw new DeviceDatabaseException("Device file is empty.");
        Validate(e);
        return e;
    }

    public static DeviceEntry Parse(string json) => Parse(Encoding.UTF8.GetBytes(json));

    public static void Validate(DeviceEntry e)
    {
        [System.Diagnostics.CodeAnalysis.DoesNotReturn]
        void Fail(string m) => throw new DeviceDatabaseException($"{(e.Id is { Length: > 0 } id ? id : "device")}: {m}");
        if (e.Schema != DeviceEntry.CurrentSchema) Fail($"schema {e.Schema} isn't supported.");
        if (!IdPattern().IsMatch(e.Id ?? "")) Fail("id must be 2-64 characters: lowercase letters, digits and dashes.");
        if (string.IsNullOrWhiteSpace(e.Vendor) || string.IsNullOrWhiteSpace(e.Product)) Fail("vendor and product are required.");
        e.Notes ??= "";
        if (e.Vendor.Length > 40 || e.Product.Length > 80 || e.Notes.Length > 300) Fail("text is too long.");
        if (!Protocols.TryGetValue(e.Protocol ?? "", out var bus)) Fail($"unknown protocol '{e.Protocol}'. Known: {string.Join(", ", Protocols.Keys)}.");

        if (e.Match is not { } m) { Fail("needs a match section."); return; }
        // Each protocol may only be matched the way its bus allows: a USB protocol never lands on
        // a PCI card, and an I²C/SMBus protocol never writes to anything but its exact hardware.
        if (m.Usb is { Count: > 0 } && bus != ProtocolBus.Usb) Fail($"protocol '{e.Protocol}' can't use USB match rules.");
        if (m.Pci is { Count: > 0 } && bus != ProtocolBus.GpuI2c) Fail($"protocol '{e.Protocol}' can't use PCI match rules.");
        if (m.Board is not null && bus != ProtocolBus.BoardSmbus) Fail($"protocol '{e.Protocol}' can't use a board match rule.");
        int rules = 0;
        foreach (var u in m.Usb ?? [])
        {
            if (u is null || !PairPattern().IsMatch(u) || u.EndsWith('*')) Fail($"USB id '{u}' must be VVVV:PPPP.");
            rules++;
        }
        foreach (var p in m.Pci ?? [])
        {
            if (p is null) Fail("PCI rule is empty.");
            // GpuI2c writes to an I²C address: only ever on an exactly identified card.
            if (p.Device is null || !PairPattern().IsMatch(p.Device) || p.Device.EndsWith('*')) Fail($"PCI device '{p.Device}' must be an exact VVVV:DDDD.");
            if (p.Subsystem is null) Fail("I²C devices must name the exact PCI subsystem.");
            if (!PairPattern().IsMatch(p.Subsystem) || p.Subsystem.EndsWith('*')) Fail($"PCI subsystem '{p.Subsystem}' must be VVVV:DDDD.");
            rules++;
        }
        if (m.Board is { } b)
        {
            if (string.IsNullOrWhiteSpace(b.Maker) || b.Models is not { Count: > 0 } || b.Models.Any(string.IsNullOrWhiteSpace)) Fail("board match needs a maker and at least one model.");
            rules++;
        }
        if (rules == 0) Fail("needs at least one match rule.");

        if (e.Params is { } ps)
        {
            if (ps.Count > 32) Fail("too many parameters.");
            foreach (var (k, v) in ps)
                if (k.Length is 0 or > 40 || v is null || v.Length > 80 || v.Any(char.IsControl)) Fail($"parameter '{k}' is invalid.");
        }
        if (e.Layout is not null && !Lighting.KeyLayoutFile.IsValidId(e.Layout)) Fail($"layout '{e.Layout}' must be a layout id: lowercase letters, digits and dashes.");
        foreach (var z in e.Zones ?? [])
            if (z is null || string.IsNullOrWhiteSpace(z.Name) || z.Leds is < 1 or > 1024) Fail($"zone '{z?.Name}' needs a name and 1-1024 LEDs.");
    }

    internal static bool TryParseNumber(string s, out int value)
    {
        s = s.Trim();
        return s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            : int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    static (ushort, ushort?) Pair(string s)
    {
        var m = PairPattern().Match(s);
        ushort a = ushort.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        ushort? b = m.Groups[2].Value == "*" ? null : ushort.Parse(m.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (a, b);
    }

    static string Normalise(string s) => string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    /// <summary>Every entry that matches something on this PC, with the device it matched.</summary>
    public List<(DeviceEntry Entry, DetectedDevice Device)> Match(SystemInventory inv)
    {
        var found = new List<(DeviceEntry, DetectedDevice)>();
        foreach (var e in _entries)
        {
            DetectedDevice? hit = null;
            foreach (var u in e.Match.Usb ?? [])
            {
                var (v, p) = Pair(u);
                hit ??= inv.Devices.FirstOrDefault(d => d.Id.Bus == Bus.Usb && d.Id.VendorId == v && d.Id.ProductId == p);
            }
            foreach (var pm in e.Match.Pci ?? [])
            {
                var (v, p) = Pair(pm.Device);
                (ushort sv, ushort? sd)? sub = pm.Subsystem is null ? null : Pair(pm.Subsystem);
                hit ??= inv.Devices.FirstOrDefault(d => d.Id.Bus == Bus.Pci && d.Id.VendorId == v && (p is null || d.Id.ProductId == p)
                    && (sub is null || (d.Subsystem is { } s && s.VendorId == sub.Value.sv && s.DeviceId == sub.Value.sd)));
            }
            if (hit is null && e.Match.Board is { } b && inv.BoardMaker is { } maker && inv.BoardModel is { } model
                && Normalise(maker).Contains(Normalise(b.Maker), StringComparison.Ordinal)
                && b.Models.Any(x => Normalise(x) == Normalise(model)))
                hit = new DetectedDevice(new HardwareId(Bus.Smbus, 0, 0), $"{maker} {model}", "");
            if (hit is not null) found.Add((e, hit));
        }
        return found;
    }
}
