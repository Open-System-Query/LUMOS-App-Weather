# LUMOS-App-Weather

Weather forecasts and saved cities application for [LUMOS](https://github.com/Open-System-Query/lumos).

[![License: GPL-3.0-only](https://img.shields.io/badge/License-GPL--3.0--only-blue.svg)](LICENSE)

<p>
  <img src="docs/media/preview.png" alt="LUMOS Weather" width="280" />
</p>

---

## Features

- Displays current conditions, hourly outlook, and 7-day forecast using Open-Meteo data.
- Supports city search, multiple saved locations, Celsius/Fahrenheit toggle, and offline forecast caching.
- Updates the Weather live tile on Start.

## Manifest

| Field | Value |
| --- | --- |
| **App ID** | `weather` |
| **Category** | Information |
| **Permissions** | `hardware.network` |
| **SDK Services** | `Display`, `Sensors`, `System` |

## Storage

- `/data/lumos/weather_cities.cfg`: saved locations
- `/data/lumos/weather_unit.cfg`: preferred temperature unit
- `/data/lumos/weather_cache/`: cached forecast responses

## Building

Built independently against `LUMOS.Sdk` and packaged as a `.lumos` app:

```sh
# Standalone check
dotnet build Source/LUMOS.App.Weather/LUMOS.App.Weather.csproj -c Release

# Package and install over USB
ldb pack . ./weather.lumos
ldb install ./weather.lumos
```

## License

GPL-3.0-only. See [LICENSE](LICENSE).
