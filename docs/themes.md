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
| `sensor` | for `sensor` | `cpu.temp`, `cpu.load`, `cpu.power`, `gpu.temp`, `gpu.load` or `fan.max`. |
| `sensorMin` / `sensorMax` | for `sensor` | Reading shown as the first / last palette colour. Defaults `35` / `85`. |

Files over 64 KB are rejected. Unknown fields are ignored.

## Effects

| Id | What it does |
|---|---|
| `static` | One colour, or the palette spread across the LEDs. |
| `breathing` | Fades in and out, one palette colour per breath. |
| `cycle` | All LEDs blend through the palette together. |
| `wave` | The palette flows along the LEDs. |
| `sensor` | Colour follows a sensor: first colour = `sensorMin`, last = `sensorMax`. Needs the Monitors feature on. |

## Installing

In the app: **Lighting → Import file…**, or paste an https link to a `.json` file and press
**Download**. Installed themes are stored in `%APPDATA%\ObsoHwAssistant\themes`.

## Sharing

The built-in themes are in [`themes/`](../themes). Every file there is checked by the test suite, so a
theme proposed for inclusion has to pass the same validator the app uses.
