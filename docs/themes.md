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
| `category` | no | Gallery group: `signature`, `nature`, `ambient`, `party`, `neon`, `seasonal` or `sensor`. |
| `sensor` | for `sensor` | `cpu.temp`, `cpu.load`, `cpu.power`, `gpu.temp`, `gpu.load` or `fan.max`. |
| `parts` | no | Different looks for different devices; see below. |
| `sensorMin` / `sensorMax` | for `sensor` | Reading shown as the first / last palette colour. Defaults `35` / `85`. |

Files over 64 KB are rejected. Unknown fields are ignored, so a theme written for a newer version still
loads in an older one.

## Parts: not every device has to match

A theme can give each kind of device its own look. Each part may set `palette`, `effect`, `speed`,
`brightness` and `intensity`; anything it leaves out comes from the theme. Devices without a part use
the theme itself.

Parts: `keyboard`, `mouse`, `headset`, `fans`, `motherboard`, `gpu`, `memory`, `strips`.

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

## Effects

Effects work on any strip or zone. LED 0 is the start (the bottom of a fan or strip), so rising
effects like fire start there.

| Group | Id | What it does | `intensity` controls |
|---|---|---|---|
| Classics | `static` | Solid colour, or the palette spread across the LEDs. | – |
| Classics | `breathing` | Fades in and out, one palette colour per breath. | – |
| Classics | `cycle` | All LEDs blend through the palette together. | – |
| Classics | `wave` | The palette flows along the LEDs. | – |
| Classics | `rainbow` | The full spectrum flowing along the LEDs. Ignores the palette. | Colour saturation |
| Nature | `fire` | Flickering flames rising from the start of the strip. Palette runs from embers to the hottest colour. | Flame height |
| Nature | `candle` | Warm, irregular flicker like a candle or a fireplace glow. | Flicker strength |
| Nature | `lightning` | Dark storm clouds with sudden multi-flash strikes. First colour is the sky, last colour the bolt. | How often it strikes |
| Nature | `rain` | Drops fall along the strip with fading trails. First colour is the background, the rest are drops. | Rain density |
| Nature | `ocean` | Layered waves rolling along the strip, with light catching the crests. Palette runs from deep water to foam. | Wave height |
| Nature | `aurora` | Soft curtains of colour drifting and folding, like the northern lights. | Curtain contrast |
| Nature | `twinkle` | Stars fade in and out at random, each in a palette colour. | How many stars |
| Nature | `sunrise` | Slowly moves from night to day and back, light rising from the start of the strip. Palette: night → dawn → day. | Glow spread |
| Nature | `lava` | Blobs drift, merge and split. First colour is the liquid, the rest are the blobs. | Number of blobs |
| Motion | `comet` | Bright heads racing along the strip with long fading tails, one palette colour each. | Number of comets |
| Motion | `scanner` | A light sweeps back and forth leaving a fading trail. | Trail length |
| Motion | `ripple` | Rings of light spread out from random points, like drops on a pond. | How many drops |
| Motion | `plasma` | Psychedelic, smoothly swirling colour field through the palette. | Pattern scale |
| Motion | `bounce` | Balls drop, bounce and settle, then launch again. One palette colour each. | Number of balls |
| Party | `disco` | A disco floor: tiles jump to a new colour on every beat and pulse with it. | Tile size |
| Party | `popcorn` | Kernels pop from the bottom with a flash, fly up and fall back down. | How much is popping |
| Party | `fireworks` | Rockets climb, burst into sparks that spread out, flicker and fade. | Rockets per minute |
| Party | `police` | The two halves double-flash in alternating colours. Uses the first two palette colours. | Flash sharpness |
| Party | `heartbeat` | Lub-dub: a strong pulse, a softer echo, a rest. Spreads out from the middle. | Pulse spread |
| Sensor | `sensor` | Colour follows a sensor, e.g. CPU temperature. | – |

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
