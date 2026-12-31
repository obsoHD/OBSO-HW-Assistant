# Lighting themes

A theme is a small JSON file: a palette, an effect and a few settings. Themes are **data only**, so
a theme you download can't run anything on your PC.

## Example

```json
{
  "schema": 1,
  "id": "obso-violet",
  "name": "OBSO Violet",
  "author": "OBSO Digital",
  "description": "The OBSO shield glow: deep violet flowing into ultraviolet.",
  "palette": ["#3A0CA3", "#7B2CFF", "#B57BFF", "#7B2CFF"],
  "effect": "wave",
  "speed": 0.35,
  "brightness": 1
}
```

## Fields

| Field | Required | Rules |
|---|---|---|
| `schema` | yes | Always `1` for now. |
| `id` | yes | 2–48 characters: `a-z`, `0-9`, `-`. Also the file name. Can't reuse a built-in id. |
| `name` | yes | Up to 60 characters. |
| `author` | no | Up to 60 characters. |
| `description` | no | Up to 240 characters. |
| `palette` | yes | 1–16 colours as `#RRGGBB`. |
| `effect` | yes | One of the effects below. |
| `speed` | no | `0` (slowest) to `1` (fastest). Default `0.5`. |
| `brightness` | no | `0` to `1`. Default `1`. |
| `intensity` | no | `0` to `1`, the effect's own extra knob (see the table below). Default `0.5`. |
| `direction` | no | Degrees, for effects that move across your devices: `0` to the right, `90` up, `180` left, `270` down. Default `0`. |
| `category` | no | Gallery group: `signature`, `nature`, `ambient`, `party`, `neon`, `seasonal` or `sensor`. |
| `sensor` | for `sensor` | `cpu.temp`, `cpu.load`, `cpu.power`, `gpu.temp`, `gpu.load` or `fan.max`. |
| `parts` | no | Different looks for different devices; see below. |
| `layers` | no | Several effects stacked and blended; see below. Can't be combined with `parts`. |
| `sensorMin` / `sensorMax` | for `sensor` | Reading shown as the first / last palette colour. Defaults `35` / `85`. |

Files over 64 KB are rejected. Unknown fields are ignored, so a theme written for a newer version still
loads in an older one.

## Parts: not every device has to match

A theme can give each kind of device its own look. Each part may set `palette`, `effect`, `speed`,
`brightness`, `intensity` and `direction`; anything it leaves out comes from the theme. Devices without a part use
the theme itself.

Parts: `keyboard`, `mouse`, `headset`, `fans`, `motherboard`, `gpu`, `memory`, `strips`, `cooler`, `mousepad`, `monitor`, `speakers`.

```json
{
  "schema": 1, "id": "red-star", "name": "Red Star",
  "palette": ["#B00000", "#E00000", "#FFC400", "#E00000"], "effect": "wave", "speed": 0.3,
  "parts": {
    "keyboard": { "palette": ["#D00000"], "effect": "static" },
    "fans": { "palette": ["#FFC400", "#FFD54F", "#B00000"], "effect": "comet", "intensity": 0.4 },
    "gpu": { "palette": ["#D00000"], "effect": "heartbeat", "speed": 0.25 }
  }
}
```

A part using the `sensor` effect uses the theme's `sensor`, `sensorMin` and `sensorMax`.

## Layers: stacking effects

A theme can stack up to 8 layers, drawn bottom to top. Each layer may set `effect`, `palette`,
`speed`, `intensity` and `direction`; anything it leaves out comes from the theme. On top of that:

| Field | Rules |
|---|---|
| `opacity` | `0` to `1`. Default `1`. |
| `blend` | How the layer mixes with what is below: `normal` (covers it), `add` (adds light), `multiply` (darkens), `screen` (lightens softly) or `max` (brightest wins). Default `normal`. |
| `mask` | Which LEDs the layer touches, up to 64 entries. Default: all. Entries: `all`; a part name (`keyboard`, `fans`…); a device id from the device database (`razer-blackwidow-v4`); a key name (`w`, `f1`, `space`, `num-enter`…); or a key group: `@wasd`, `@arrows`, `@frow`, `@numbers`, `@numpad`, `@macros`, `@underglow`. |

The theme's `brightness` applies to the finished stack. A theme without `layers` is just its one
effect, as before.

```json
{
  "schema": 1, "id": "night-ops", "name": "Night Ops",
  "palette": ["#06131F", "#0E4D92", "#1FA2FF"], "effect": "aurora", "speed": 0.3,
  "layers": [
    { },
    { "effect": "ripple", "palette": ["#000000", "#FFFFFF"], "blend": "add", "opacity": 0.5 },
    { "effect": "static", "palette": ["#FF2D2D"], "mask": ["@wasd", "@arrows"] }
  ]
}
```

## Effects

Effects marked *canvas* draw at each LED's real position on a shared canvas, so they move across a
keyboard key by key and carry on from one device to the next (the app arranges your devices
automatically: keyboard at the bottom, mouse to its right, case parts above). `direction` steers the
canvas effects that move one way (0 = right, 90 = up, 180 = left, 270 = down); effects that turn or
fall around a centre ignore it. The others work along each strip or zone: LED 0 is the start (the
bottom of a fan or strip), so rising effects start there. Twinkle, rain, lightning, fireworks and
popcorn draw strips exactly as before and use the canvas on keyboards, fans and grids.

The group is the effect's gallery category. *Still* effects (no speed) are only redrawn when
something changes.

| Group | Id | What it does | `intensity` controls |
|---|---|---|---|
| Ambient | `static` | *Still.* Solid colour, or the palette spread across the LEDs. | – |
| Ambient | `breathing` | Fades in and out, one palette colour per breath. | – |
| Ambient | `cycle` | All LEDs blend through the palette together. | – |
| Ambient | `gradient` | *Canvas, still.* The palette as one smooth gradient across all your devices, at any angle. | – |
| Ambient | `zones` | *Canvas, still.* Splits your setup into bands, one palette colour each, from left to right or at any angle. | Edge blend |
| Ambient | `breathing-gradient` | *Canvas.* The palette gradient breathes in and out while drifting slowly across your devices. | Breath depth |
| Ambient | `flow` | *Canvas.* Smooth clouds of colour drift and curl across your devices, like ink in water. | Pattern scale |
| Ambient | `sparkle` | *Canvas.* A steady base colour with bright sparks glinting across it. First colour is the base, the rest are sparks. | Sparkle amount |
| Ambient | `candle` | Warm, irregular flicker like a candle or a fireplace glow. | Flicker strength |
| Ambient | `aurora` | *Canvas.* Soft curtains of colour drifting and folding, like the northern lights. | Curtain contrast |
| Ambient | `twinkle` | *Canvas.* Stars fade in and out at random, each in a palette colour. | How many stars |
| Ambient | `sunrise` | Slowly moves from night to day and back, light rising from the start of the strip. Palette: night → dawn → day. | Glow spread |
| Ambient | `lava` | Blobs drift, merge and split. First colour is the liquid, the rest are the blobs. | Number of blobs |
| Ambient | `plasma` | *Canvas.* Psychedelic, smoothly swirling colour field through the palette. | Pattern scale |
| Motion | `wave` | *Canvas.* The palette flows across every device in one direction. | – |
| Motion | `rainbow` | *Canvas.* The full spectrum flowing across every device. Ignores the palette. | Colour saturation |
| Motion | `rainbow-spiral` | *Canvas.* A rainbow spinning out from the centre of each device: rings at zero intensity, spiral arms as you raise it. Ignores the palette. | Spiral arms (0 = rings) |
| Motion | `sweep` | *Canvas.* The palette wheels around the middle of your setup like a radar beam. | Beam trail (0 = plain colour wheel) |
| Motion | `swirl` | *Canvas.* Curved arms of colour turn around the centre of each device. Made for fans. | Number of arms |
| Motion | `shockwave` | *Canvas.* Rings of light burst from the middle of your setup and roll outward across every device. | Ring thickness |
| Motion | `wipe` | *Canvas.* Each palette colour in turn sweeps across your devices, painting over the one before. | Edge softness |
| Motion | `starfield` | *Canvas.* Stars drift past at three depths; near ones move faster and shine brighter. | How many stars |
| Motion | `matrix` | *Canvas.* Streams of code fall down the key columns: bright heads, flickering trails. Palette runs from the tail to the head. | Stream density |
| Motion | `comet` | *Canvas.* Bright heads racing across your devices with long fading tails, one palette colour each. | Number of comets |
| Motion | `scanner` | *Canvas.* A bar of light sweeps back and forth across your devices, leaving a fading trail. | Trail length |
| Motion | `ripple` | *Canvas.* Rings of light spread out from random points, like drops on a pond. | How many drops |
| Motion | `bounce` | Balls drop, bounce and settle, then launch again. One palette colour each. | Number of balls |
| Nature | `fire` | *Canvas.* Flickering flames rising from the bottom of each device. Palette runs from embers to the hottest colour. | Flame height |
| Nature | `lightning` | *Canvas.* Dark storm clouds with sudden multi-flash strikes; on a keyboard a jagged bolt. First colour is the sky, last colour the bolt. | How often it strikes |
| Nature | `rain` | *Canvas.* Drops fall down the key columns (or along a strip) with fading trails and splash at the bottom. First colour is the background, the rest are drops. | Rain density |
| Nature | `ocean` | Layered waves rolling along the strip, with light catching the crests. Palette runs from deep water to foam. | Wave height |
| Nature | `meteors` | *Canvas.* Streaks of light shoot diagonally across your setup and burn out. First colour is the night sky. | Meteors at once |
| Nature | `pond` | *Canvas.* Raindrops land on calm water; their rings spread, cross and fade. First colour is the water. | How hard it rains |
| Nature | `fireflies` | *Canvas.* Soft lights wander slowly and blink on and off, like fireflies at dusk. | How many fireflies |
| Party | `disco` | A disco floor: tiles jump to a new colour on every beat and pulse with it. | Tile size |
| Party | `popcorn` | *Canvas.* Kernels pop from the bottom with a flash, fly up and fall back down. | How much is popping |
| Party | `fireworks` | *Canvas.* Rockets climb, burst into sparks that spread out, flicker and fade. | Rockets per minute |
| Party | `police` | The two halves double-flash in alternating colours. Uses the first two palette colours. | Flash sharpness |
| Party | `heartbeat` | Lub-dub: a strong pulse, a softer echo, a rest. Spreads out from the middle. | Pulse spread |
| Sensor | `sensor` | *Still.* Colour follows a sensor, e.g. CPU temperature. | – |
| Keyboard | `lock-keys` | *Canvas, still.* Lights Caps, Num and Scroll Lock while they are on (palette: Caps, Num, Scroll colours); everything else black. | – |

`lock-keys` is meant as a layer over another effect with `"blend": "max"` (or `add`/`screen`), so the
black around the lock keys leaves the layer below as it is:

```json
"layers": [ { }, { "effect": "lock-keys", "palette": ["#FFFFFF", "#FFC400", "#FF2D2D"], "blend": "max" } ]
```

The app only reads whether the three locks are on (four times a second); it never reads key presses.

## Installing

In the app: **Lighting → Import file…**, or paste an https link to a `.json` file and press
**Download**. Installed themes are stored in `%APPDATA%\ObsoHwAssistant\themes`.

## Browsing the catalog

**Lighting → Get more themes…** lists community themes from this repository's
[`catalog/`](../catalog). The app only contacts GitHub while that window is open, and nothing is
fetched in the background. Press **Preview** to see a theme animate, **Install** to save it. Every file
is checked against the SHA-256 in the catalog index before it is saved, then validated like any other
theme.

## Sharing a theme

The built-in themes are in [`themes/`](../themes). Community themes live in
[`catalog/themes/`](../catalog/themes) and are listed in [`catalog/index.json`](../catalog/index.json).
To submit one:

1. Write your theme as above. The file name must be `<id>.json`, the id must be new (not a built-in
   id, not already in the catalog), and `author`, `description` and `category` should be filled in.
2. Save it in `catalog/themes/`.
3. Run `python tools/update-catalog.py` (Python 3, standard library only). It rewrites
   `catalog/index.json` with each file's SHA-256 and size. Don't edit the index by hand.
4. Open a pull request. The test suite checks that every catalog file passes the same validator the
   app uses and that the index matches the files byte for byte; reviewers look at the theme itself.

A theme only appears in the app once its pull request is merged into `main`, because that is where the
app reads the catalog from. Please leave the line endings alone: the catalog is stored with LF endings
so the hashes are the same on every machine.
