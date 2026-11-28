using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using LUMOS.UI;
using LUMOS.Core;

using LUMOS.Sdk;
namespace LUMOS.App.Weather;

public sealed record WeatherCityEntry(
    String Name,
    String Region,
    Double Latitude,
    Double Longitude);

public sealed record WeatherHourItem(
    String TimeLabel,
    Double TempC,
    Int32 PrecipProbPct,
    Int32 WmoCode);

public sealed record WeatherDayItem(
    String DayLabel,
    Double MinC,
    Double MaxC,
    Int32 PrecipProbPct,
    Int32 WmoCode);

public sealed record WeatherForecastSnapshot(
    String CityName,
    Double TempC,
    Double ApparentC,
    Int32 HumidityPct,
    Double WindKmh,
    Int32 WindDirDeg,
    Double PressureHpa,
    Double UvIndex,
    Int32 CloudCoverPct,
    Int32 WmoCode,
    Boolean IsDay,
    String Sunrise,
    String Sunset,
    DateTime FetchedUtc,
    Boolean FromCache,
    List<WeatherHourItem> Hourly,
    List<WeatherDayItem> Daily);

/// <summary>
/// 100% Pure .NET 11 NativeAOT Weather application for LUMOS OS.
/// Fetches real live forecasts and global city geocoding from Open-Meteo (zero API key,
/// AOT-safe JsonDocument parsing), persists saved cities and offline forecast cache under
/// /data/lumos/, and presents Now / Hourly / 7-Day editorial pivots with monochrome LUMUI chrome.
/// </summary>
public sealed class LumosWeatherApp : IDisposable
{
    private const String CitiesStorePath = "/data/lumos/weather_cities.cfg";
    private const String CacheDir = "/data/lumos/weather_cache";
    private const String UnitStorePath = "/data/lumos/weather_unit.cfg";

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private readonly ILumosAppContext _rt;
    private readonly Object _stateLock = new();
    private readonly List<WeatherCityEntry> _cities = [];
    private readonly List<WeatherCityEntry> _searchResults = [];

    private enum WeatherTempUnit { Celsius = 0, Fahrenheit = 1, Kelvin = 2 }

    private Int32 _cityIdx;
    private Int32 _tab; // 0=Now, 1=Hourly, 2=7-Day
    private WeatherTempUnit _tempUnit = WeatherTempUnit.Celsius;
    private Boolean _citiesSheetOpen;
    private Boolean _searchKeyboardOpen;
    private String _searchQuery = String.Empty;
    private Boolean _overflowOpen;
    private Int32 _scrollPx;
    private Int32 _contentH;
    private Int32 _viewH;

    private WeatherForecastSnapshot? _forecast;
    private Boolean _isLoading;
    private Boolean _isSearching;
    private String _errorText = String.Empty;
    private CancellationTokenSource? _fetchCts;
    private volatile Boolean _dirty;

    public Boolean NeedsPeriodicTick => _isLoading || _isSearching || _dirty;

    public Boolean ConsumeDirty()
    {
        if (!_dirty) return false;
        _dirty = false;
        return true;
    }

    public LumosWeatherApp(ILumosAppContext rt)
    {
        _rt = rt;
        LoadPreferences();
        LoadCities();
        LoadCachedForecastForActiveCity();
        TriggerForecastFetch();
    }

    public Boolean OnHardwareBack()
    {
        if (_overflowOpen)
        {
            _overflowOpen = false;
            return true;
        }

        if (_citiesSheetOpen)
        {
            if (_searchKeyboardOpen)
            {
                _searchKeyboardOpen = false;
                return true;
            }

            _citiesSheetOpen = false;
            return true;
        }

        if (_tab != 0)
        {
            _tab = 0;
            _scrollPx = 0;
            return true;
        }

        return false;
    }

    public void Scroll(Int32 deltaY)
    {
        if (_citiesSheetOpen) return;
        if (_tab is 1 or 2)
        {
            Int32 viewH = _viewH > 0 ? _viewH : Math.Max(_rt.Display.Canvas.Sc(140), _rt.Display.Canvas.Height - _rt.Display.NavBarHeight - LumuiChrome.AppBarHeight(_rt.Display.Canvas) - LumuiChrome.StatusBarHeight(_rt.Display.Canvas));
            Int32 maxScroll = Math.Max(0, _contentH - viewH);
            _scrollPx = Math.Clamp(_scrollPx + deltaY, 0, maxScroll);
        }
    }

    public Boolean HandleAction(LiteAction action, Int32 param, String? strParam)
    {
        switch (action)
        {
            case LiteAction.AppBarToggleOverflow:
                _overflowOpen = !_overflowOpen;
                return true;

            case LiteAction.WeatherTab:
                _overflowOpen = false;
                _tab = Math.Clamp(param, 0, 2);
                _scrollPx = 0;
                return true;

            case LiteAction.WeatherRefresh:
                _overflowOpen = false;
                TriggerForecastFetch();
                return true;

            case LiteAction.WeatherToggleUnit:
                _overflowOpen = false;
                _tempUnit = (WeatherTempUnit)(((Int32)_tempUnit + 1) % 3);
                SavePreferences();
                return true;

            case LiteAction.WeatherOpenCities:
                _overflowOpen = false;
                _citiesSheetOpen = true;
                _searchKeyboardOpen = false;
                return true;

            case LiteAction.WeatherCloseCities:
                _citiesSheetOpen = false;
                _searchKeyboardOpen = false;
                return true;

            case LiteAction.WeatherSelectCity:
                _overflowOpen = false;
                if (param >= 0 && param < _cities.Count)
                {
                    _cityIdx = param;
                    _citiesSheetOpen = false;
                    _searchKeyboardOpen = false;
                    _scrollPx = 0;
                    LoadCachedForecastForActiveCity();
                    TriggerForecastFetch();
                }

                return true;

            case LiteAction.WeatherRemoveCity:
                _overflowOpen = false;
                if (_cities.Count > 1 && param >= 0 && param < _cities.Count)
                {
                    _cities.RemoveAt(param);
                    _cityIdx = Math.Clamp(_cityIdx, 0, _cities.Count - 1);
                    SaveCities();
                    LoadCachedForecastForActiveCity();
                    TriggerForecastFetch();
                }

                return true;

            case LiteAction.WeatherFocusSearch:
                _searchKeyboardOpen = true;
                return true;

            case LiteAction.WeatherSubmitSearch:
                _searchKeyboardOpen = false;
                TriggerCitySearch(_searchQuery);
                return true;

            case LiteAction.WeatherPickSearchResult:
                if (param >= 0 && param < _searchResults.Count)
                {
                    WeatherCityEntry picked = _searchResults[param];
                    Int32 existing = _cities.FindIndex(c => c.Name.Equals(picked.Name, StringComparison.OrdinalIgnoreCase) && c.Region.Equals(picked.Region, StringComparison.OrdinalIgnoreCase));
                    if (existing >= 0)
                    {
                        _cityIdx = existing;
                    }
                    else
                    {
                        _cities.Add(picked);
                        _cityIdx = _cities.Count - 1;
                        SaveCities();
                    }

                    _searchResults.Clear();
                    _searchQuery = String.Empty;
                    _searchKeyboardOpen = false;
                    _citiesSheetOpen = false;
                    LoadCachedForecastForActiveCity();
                    TriggerForecastFetch();
                }

                return true;

            case LiteAction.KeyChar:
                if (_citiesSheetOpen && _searchKeyboardOpen && !String.IsNullOrEmpty(strParam) && _searchQuery.Length < 40)
                {
                    _searchQuery += strParam;
                }

                return true;

            case LiteAction.KeyBackspace:
                if (_citiesSheetOpen && _searchKeyboardOpen && _searchQuery.Length > 0)
                {
                    _searchQuery = _searchQuery[..^1];
                }

                return true;

            case LiteAction.KeyEnter:
                if (_citiesSheetOpen)
                {
                    _searchKeyboardOpen = false;
                    TriggerCitySearch(_searchQuery);
                }

                return true;

            default:
                return false;
        }
    }

    private WeatherCityEntry ActiveCity => _cities.Count > 0
        ? _cities[Math.Clamp(_cityIdx, 0, _cities.Count - 1)]
        : new WeatherCityEntry("Amsterdam", "Netherlands", 52.3676, 4.9041);

    private void TriggerForecastFetch()
    {
        if (!_rt.System.Permissions.IsGranted("weather", LumosPermission.HardwareNetwork))
        {
            lock (_stateLock)
            {
                _isLoading = false;
                _errorText = "Network permission disabled";
            }

            return;
        }

        WeatherCityEntry city = ActiveCity;
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        CancellationTokenSource cts = new();
        _fetchCts = cts;

        lock (_stateLock)
        {
            _isLoading = true;
            _errorText = String.Empty;
        }

        _dirty = true;
        _ = Task.Run(async () =>
        {
            try
            {
                String latStr = city.Latitude.ToString("F4", CultureInfo.InvariantCulture);
                String lonStr = city.Longitude.ToString("F4", CultureInfo.InvariantCulture);
                String url = $"https://api.open-meteo.com/v1/forecast?latitude={latStr}&longitude={lonStr}" +
                             "&current=temperature_2m,relative_humidity_2m,apparent_temperature,is_day,weather_code,cloud_cover,surface_pressure,wind_speed_10m,wind_direction_10m" +
                             "&hourly=temperature_2m,precipitation_probability,weather_code" +
                             "&daily=weather_code,temperature_2m_max,temperature_2m_min,sunrise,sunset,uv_index_max,precipitation_probability_max" +
                             "&forecast_days=7&timezone=auto";

                using HttpResponseMessage resp = await SharedHttp.GetAsync(url, cts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                String json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested) return;

                WeatherForecastSnapshot? parsed = ParseOpenMeteoJson(city.Name, json, fromCache: false);
                if (parsed is not null)
                {
                    SaveCityCache(city, json);
                    lock (_stateLock)
                    {
                        _forecast = parsed;
                        _isLoading = false;
                        _errorText = String.Empty;
                    }
                }
                else
                {
                    lock (_stateLock)
                    {
                        _isLoading = false;
                        _errorText = "Could not parse weather response";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                lock (_stateLock)
                {
                    _isLoading = false;
                    _errorText = _forecast is not null ? "Offline · showing saved forecast" : "Connect to Wi-Fi to load live weather";
                }
            }

            _dirty = true;
        });
    }

    private void TriggerCitySearch(String query)
    {
        String q = query.Trim();
        if (q.Length < 2)
        {
            lock (_stateLock) { _searchResults.Clear(); }
            return;
        }

        if (!_rt.System.Permissions.IsGranted("weather", LumosPermission.HardwareNetwork))
        {
            return;
        }

        lock (_stateLock)
        {
            _isSearching = true;
            _searchResults.Clear();
        }

        _dirty = true;
        _ = Task.Run(async () =>
        {
            List<WeatherCityEntry> found = [];
            try
            {
                String url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(q)}&count=6&language=en&format=json";
                using HttpResponseMessage resp = await SharedHttp.GetAsync(url).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                String json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("results", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in arr.EnumerateArray())
                    {
                        String name = item.TryGetProperty("name", out JsonElement ne) ? (ne.GetString() ?? String.Empty) : String.Empty;
                        String country = item.TryGetProperty("country", out JsonElement ce) ? (ce.GetString() ?? String.Empty) : String.Empty;
                        String admin = item.TryGetProperty("admin1", out JsonElement ae) ? (ae.GetString() ?? String.Empty) : String.Empty;
                        Double lat = item.TryGetProperty("latitude", out JsonElement la) ? la.GetDouble() : 0.0;
                        Double lon = item.TryGetProperty("longitude", out JsonElement lo) ? lo.GetDouble() : 0.0;
                        if (String.IsNullOrWhiteSpace(name)) continue;
                        String region = !String.IsNullOrWhiteSpace(admin) && !String.IsNullOrWhiteSpace(country)
                            ? $"{admin}, {country}"
                            : (!String.IsNullOrWhiteSpace(country) ? country : admin);
                        found.Add(new WeatherCityEntry(name, region, lat, lon));
                    }
                }
            }
            catch
            {
                // Leave results empty when offline.
            }

            lock (_stateLock)
            {
                _searchResults.Clear();
                _searchResults.AddRange(found);
                _isSearching = false;
            }

            _dirty = true;
        });
    }

    public void Render(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH)
    {
        fb.FillRect(0, 0, fb.Width, fb.Height, th.Bg);
        Int32 pad = LumuiChrome.PagePad(fb);
        Int32 fw = fb.Width - (pad * 2);

        if (!_rt.System.Permissions.IsGranted("weather", LumosPermission.HardwareNetwork))
        {
            Int32 py = LumuiChrome.DrawPageHeader(fb, hits, th, barH, "WEATHER", "Weather");
            fb.FillRect(pad, py + fb.Sc(8), fw, fb.Sc(132), th.Surface);
            fb.FillRect(pad, py + fb.Sc(8), fb.Sc(4), fb.Sc(132), th.Danger);
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(40), "Network access disabled", fb.Sc(18), 2, th.Ink, fw - fb.Sc(32));
            fb.DrawText(pad + fb.Sc(16), py + fb.Sc(68), "Enable network permission in Settings → Permissions.", fb.Sc(12), 0, th.Ink2, fw - fb.Sc(32));
            LumuiChrome.DrawIconLabelButton(fb, hits, pad + fb.Sc(16), py + fb.Sc(86), fb.Sc(182), fb.Sc(38), th.Accent, 0, FramebufferCanvas.Hex(0xFFFFFF), LumuiDesignTokens.Glyphs.Shield, 3, "Open permissions", LiteAction.PermJumpSettings);
            return;
        }

        if (_citiesSheetOpen)
        {
            RenderCitiesSheet(fb, hits, th, barH, navH, pad, fw);
            return;
        }

        WeatherCityEntry city = ActiveCity;
        WeatherForecastSnapshot? snap;
        Boolean loading;
        String err;
        lock (_stateLock)
        {
            snap = _forecast;
            loading = _isLoading;
            err = _errorText;
        }

        Int32 appBarH = LumuiChrome.AppBarHeight(fb);
        Int32 contentBottom = fb.Height - navH - appBarH;
        Boolean scrollablePivot = snap is not null && (_tab is 1 or 2);

        Int32 startY = scrollablePivot ? (barH - _scrollPx) : barH;
        if (scrollablePivot)
        {
            fb.SetClip(0, barH, fb.Width, contentBottom);
        }

        Int32 y = LumuiChrome.DrawPageHeader(fb, hits, th, startY, String.IsNullOrEmpty(city.Region) ? "WEATHER" : city.Region, city.Name, clipTopMinY: scrollablePivot ? barH : -1);
        y = LumuiChrome.DrawPivotHeader(fb, hits, th, y, ["Now", "Hourly", "7-Day"], _tab, LiteAction.WeatherTab, clipTopMinY: scrollablePivot ? barH : -1, clipBotMaxY: contentBottom);

        if (snap is null)
        {
            Int32 cy = y + ((contentBottom - y) / 2) - fb.Sc(24);
            Int32 cx = fb.Width / 2;
            fb.DrawGlyphCentered(cx, cy - fb.Sc(22), LumuiDesignTokens.Glyphs.CloudSun, fb.Sc(32), 3, th.Ink2);
            String headline = loading ? LumuiLocale.T($"Loading {city.Name}...") : LumuiLocale.T("Weather unavailable");
            Int32 hw = fb.MeasureText(headline, fb.Sc(18), 2);
            fb.DrawText(cx - (hw / 2), cy + fb.Sc(18), headline, fb.Sc(18), 2, th.Ink, fw);
            String sub = !String.IsNullOrEmpty(err) ? LumuiLocale.T(err) : LumuiLocale.T("Updating forecast...");
            Int32 sw = fb.MeasureText(sub, fb.Sc(12), 0);
            fb.DrawText(Math.Max(pad, cx - (sw / 2)), cy + fb.Sc(44), sub, fb.Sc(12), 0, th.Ink2, fw);
        }
        else if (_tab == 0)
        {
            RenderNowPivot(fb, th, pad, fw, y, contentBottom, city, snap, loading, err);
        }
        else if (_tab == 1)
        {
            Int32 endY = RenderHourlyPivot(fb, th, pad, fw, y, barH, contentBottom, snap);
            _contentH = Math.Max(0, (endY - startY) + fb.Sc(10));
            _viewH = Math.Max(1, contentBottom - barH);
            LumuiChrome.DrawScrollbar(fb, th, barH, contentBottom, _contentH, _scrollPx);
            fb.ResetClip();
        }
        else
        {
            Int32 endY = RenderDailyPivot(fb, th, pad, fw, y, barH, contentBottom, snap);
            _contentH = Math.Max(0, (endY - startY) + fb.Sc(10));
            _viewH = Math.Max(1, contentBottom - barH);
            LumuiChrome.DrawScrollbar(fb, th, barH, contentBottom, _contentH, _scrollPx);
            fb.ResetClip();
        }

        String unitShort = _tempUnit switch
        {
            WeatherTempUnit.Fahrenheit => "°F",
            WeatherTempUnit.Kelvin => "K",
            _ => "°C"
        };
        String nextUnitLabel = _tempUnit switch
        {
            WeatherTempUnit.Celsius => "Switch to Fahrenheit (°F)",
            WeatherTempUnit.Fahrenheit => "Switch to Kelvin (K)",
            _ => "Switch to Celsius (°C)"
        };
        LumuiAppBarSpec spec = new(
            Actions:
            [
                new LumuiAppBarActionSpec("refresh", LumuiDesignTokens.Glyphs.Refresh, "Refresh"),
                new LumuiAppBarActionSpec("cities", LumuiDesignTokens.Glyphs.LocationDot, "Cities"),
                new LumuiAppBarActionSpec("unit", LumuiDesignTokens.Glyphs.TemperatureHalf, unitShort)
            ],
            MenuItems:
            [
                new LumuiAppBarMenuItemSpec("add_city", "Add or manage cities", LumuiDesignTokens.Glyphs.Plus),
                new LumuiAppBarMenuItemSpec("switch_unit", nextUnitLabel, LumuiDesignTokens.Glyphs.TemperatureHalf),
                new LumuiAppBarMenuItemSpec("reload", "Refresh forecast now", LumuiDesignTokens.Glyphs.Refresh)
            ]);

        LumuiChrome.DrawAppBarFromSpec(
            fb, hits, th, navH, spec, _overflowOpen,
            id => id switch
            {
                "refresh" or "reload" => (LiteAction.WeatherRefresh, 0, null),
                "cities" or "add_city" => (LiteAction.WeatherOpenCities, 0, null),
                "unit" or "switch_unit" => (LiteAction.WeatherToggleUnit, 0, null),
                _ => (LiteAction.None, 0, null)
            });
    }

    private void RenderNowPivot(FramebufferCanvas fb, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 bottomY, WeatherCityEntry city, WeatherForecastSnapshot snap, Boolean loading, String err)
    {
        Int32 y = topY + fb.Sc(4);

        // Hero temperature & condition panel (displays active city without a dedicated page header)
        Int32 heroH = fb.Sc(172);
        fb.FillRect(pad, y, fw, heroH, th.Surface);
        fb.FillRect(pad, y, fb.Sc(3), heroH, th.Accent);

        String cityLine = String.IsNullOrEmpty(city.Region) ? city.Name : $"{city.Name} · {city.Region}";
        fb.DrawText(pad + fb.Sc(18), y + fb.Sc(24), cityLine, fb.Sc(13), 1, th.InkAccent, fw - fb.Sc(100));

        String tempText = FormatTempWithUnit(snap.TempC);
        fb.DrawText(pad + fb.Sc(18), y + fb.Sc(96), tempText, fb.Sc(_tempUnit == WeatherTempUnit.Kelvin ? 56 : 68), 2, th.Ink, fw - fb.Sc(100));

        Int32 glyph = WmoToGlyph(snap.WmoCode, snap.IsDay);
        fb.DrawGlyphCentered(pad + fw - fb.Sc(54), y + fb.Sc(74), glyph, fb.Sc(42), 3, th.InkAccent);

        String cond = WmoToDescription(snap.WmoCode);
        fb.DrawText(pad + fb.Sc(18), y + fb.Sc(130), cond, fb.Sc(17), 1, th.Ink, fw - fb.Sc(36));

        String hiLo = snap.Daily.Count > 0
            ? $"{LumuiLocale.T("Feels like")} {FormatTempWithUnit(snap.ApparentC)}  ·  {LumuiLocale.T("High")} {FormatTempWithUnit(snap.Daily[0].MaxC)}  ·  {LumuiLocale.T("Low")} {FormatTempWithUnit(snap.Daily[0].MinC)}"
            : $"{LumuiLocale.T("Feels like")} {FormatTempWithUnit(snap.ApparentC)}";
        fb.DrawText(pad + fb.Sc(18), y + fb.Sc(154), hiLo, fb.Sc(12.5f), 0, th.Ink2, fw - fb.Sc(36));

        y += heroH + fb.Sc(12);

        // 2x3 Atmospheric Metrics Grid
        Int32 gap = fb.Sc(8);
        Int32 colW = (fw - gap) / 2;
        Int32 cellH = fb.Sc(66);

        DrawMetricCell(fb, th, pad, y, colW, cellH, LumuiLocale.T("HUMIDITY"), $"{snap.HumidityPct}%", LumuiDesignTokens.Glyphs.Droplet);
        DrawMetricCell(fb, th, pad + colW + gap, y, colW, cellH, LumuiLocale.T("WIND"), $"{snap.WindKmh:F0} km/h {_rt.Sensors.DegreesToCardinal(snap.WindDirDeg)}", LumuiDesignTokens.Glyphs.Wind);
        y += cellH + gap;

        DrawMetricCell(fb, th, pad, y, colW, cellH, LumuiLocale.T("PRESSURE"), $"{snap.PressureHpa:F0} hPa", LumuiDesignTokens.Glyphs.Sliders);
        DrawMetricCell(fb, th, pad + colW + gap, y, colW, cellH, LumuiLocale.T("UV INDEX"), $"{snap.UvIndex:F1}", LumuiDesignTokens.Glyphs.Sun);
        y += cellH + gap;

        DrawMetricCell(fb, th, pad, y, colW, cellH, LumuiLocale.T("CLOUD COVER"), $"{snap.CloudCoverPct}%", LumuiDesignTokens.Glyphs.Cloud);
        DrawMetricCell(fb, th, pad + colW + gap, y, colW, cellH, LumuiLocale.T("SUNRISE · SUNSET"), $"{snap.Sunrise} · {snap.Sunset}", LumuiDesignTokens.Glyphs.Clock);
        y += cellH + fb.Sc(14);

        if (y + fb.Sc(24) < bottomY)
        {
            String footer = loading
                ? LumuiLocale.T("Updating forecast...")
                : (!String.IsNullOrEmpty(err)
                    ? LumuiLocale.T(err)
                    : (snap.FromCache
                        ? $"{LumuiLocale.T("Cached forecast")} · {snap.FetchedUtc.ToLocalTime():HH:mm}"
                        : LumuiLocale.T($"Updated {snap.FetchedUtc.ToLocalTime():HH:mm}")));
            fb.DrawText(pad, y + fb.Sc(12), footer, fb.Sc(11), 0, th.Ink2, fw);
        }
    }

    private Int32 RenderHourlyPivot(FramebufferCanvas fb, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 clipTop, Int32 bottomY, WeatherForecastSnapshot snap)
    {
        Int32 rowH = fb.Sc(48);
        Int32 gap = fb.Sc(4);
        Int32 drawY = topY + fb.Sc(4);

        for (Int32 i = 0; i < snap.Hourly.Count; i++)
        {
            Int32 ry = drawY + (i * (rowH + gap));
            if (ry + rowH < clipTop || ry >= bottomY) continue;

            WeatherHourItem hr = snap.Hourly[i];
            fb.FillRect(pad, ry, fw, rowH, th.Surface);
            fb.DrawText(pad + fb.Sc(14), ry + fb.Sc(30), hr.TimeLabel, fb.Sc(14), 1, th.Ink, fb.Sc(64));
            fb.DrawGlyphCentered(pad + fb.Sc(92), ry + (rowH / 2), WmoToGlyph(hr.WmoCode, isDay: true), fb.Sc(17), 3, th.InkAccent);
            fb.DrawText(pad + fb.Sc(120), ry + fb.Sc(30), WmoToDescription(hr.WmoCode), fb.Sc(12.5f), 0, th.Ink2, fw - fb.Sc(220));

            if (hr.PrecipProbPct > 0)
            {
                String pop = $"{hr.PrecipProbPct}%";
                Int32 pw = fb.MeasureText(pop, fb.Sc(11.5f), 0);
                fb.DrawText(pad + fw - fb.Sc(72) - pw, ry + fb.Sc(30), pop, fb.Sc(11.5f), 0, th.InkAccent, pw + 8);
            }

            String tStr = FormatTempWithUnit(hr.TempC);
            Int32 tw = fb.MeasureText(tStr, fb.Sc(15.5f), 1);
            fb.DrawText(pad + fw - fb.Sc(14) - tw, ry + fb.Sc(30), tStr, fb.Sc(15.5f), 1, th.Ink, tw + 8);
        }

        return drawY + (snap.Hourly.Count * (rowH + gap));
    }

    private Int32 RenderDailyPivot(FramebufferCanvas fb, LiteTheme th, Int32 pad, Int32 fw, Int32 topY, Int32 clipTop, Int32 bottomY, WeatherForecastSnapshot snap)
    {
        if (snap.Daily.Count == 0) return topY;

        Double weekMin = snap.Daily[0].MinC;
        Double weekMax = snap.Daily[0].MaxC;
        for (Int32 i = 1; i < snap.Daily.Count; i++)
        {
            if (snap.Daily[i].MinC < weekMin) weekMin = snap.Daily[i].MinC;
            if (snap.Daily[i].MaxC > weekMax) weekMax = snap.Daily[i].MaxC;
        }

        Double span = Math.Max(1.0, weekMax - weekMin);
        Int32 rowH = fb.Sc(58);
        Int32 gap = fb.Sc(6);
        Int32 drawY = topY + fb.Sc(4);

        for (Int32 i = 0; i < snap.Daily.Count; i++)
        {
            Int32 ry = drawY + (i * (rowH + gap));
            if (ry + rowH < clipTop || ry >= bottomY) continue;

            WeatherDayItem d = snap.Daily[i];
            fb.FillRect(pad, ry, fw, rowH, th.Surface);
            fb.DrawText(pad + fb.Sc(14), ry + fb.Sc(26), d.DayLabel, fb.Sc(14.5f), 1, th.Ink, fb.Sc(155));
            fb.DrawText(pad + fb.Sc(14), ry + fb.Sc(46), d.PrecipProbPct > 0 ? $"{WmoToDescription(d.WmoCode)} · {d.PrecipProbPct}%" : WmoToDescription(d.WmoCode), fb.Sc(11), 0, th.Ink2, fw - fb.Sc(170));

            fb.DrawGlyphCentered(pad + fw - fb.Sc(138), ry + (rowH / 2), WmoToGlyph(d.WmoCode, isDay: true), fb.Sc(17), 3, th.InkAccent);

            String loStr = FormatTempWithUnit(d.MinC);
            String hiStr = FormatTempWithUnit(d.MaxC);
            Int32 barW = fb.Sc(_tempUnit == WeatherTempUnit.Kelvin ? 40 : 50);
            Int32 hiGuard = fb.Sc(_tempUnit == WeatherTempUnit.Kelvin ? 52 : 42);
            Int32 barX = pad + fw - hiGuard - barW;
            Int32 barY = ry + (rowH / 2) - fb.Sc(2);

            Int32 lw = fb.MeasureText(loStr, fb.Sc(12), 0);
            fb.DrawText(barX - lw - fb.Sc(6), ry + fb.Sc(34), loStr, fb.Sc(12), 0, th.Ink2, lw + 6);

            fb.FillRect(barX, barY, barW, fb.Sc(4), th.Hairline);
            Int32 x0 = (Int32)Math.Round(((d.MinC - weekMin) / span) * barW);
            Int32 x1 = (Int32)Math.Round(((d.MaxC - weekMin) / span) * barW);
            fb.FillRect(barX + x0, barY, Math.Max(fb.Sc(4), x1 - x0), fb.Sc(4), th.Accent);

            fb.DrawText(barX + barW + fb.Sc(6), ry + fb.Sc(34), hiStr, fb.Sc(12.5f), 1, th.Ink, hiGuard - fb.Sc(6));
        }

        return drawY + (snap.Daily.Count * (rowH + gap));
    }

    private void RenderCitiesSheet(FramebufferCanvas fb, List<HitBox> hits, LiteTheme th, Int32 barH, Int32 navH, Int32 pad, Int32 fw)
    {
        Int32 y = LumuiChrome.DrawPageHeader(
            fb, hits, th, barH,
            "WEATHER",
            "Cities",
            navAction: LiteAction.WeatherCloseCities,
            navGlyph: LumuiDesignTokens.Glyphs.Close);

        // Search bar (opens WP keyboard ONLY on tap)
        Int32 searchH = fb.Sc(46);
        fb.FillRect(pad, y, fw - fb.Sc(54), searchH, th.Surface);
        fb.StrokeRect(pad, y, fw - fb.Sc(54), searchH, fb.Sc(_searchKeyboardOpen ? 1.6f : 1.0f), _searchKeyboardOpen ? th.Accent : th.Hairline);
        String shown = String.IsNullOrEmpty(_searchQuery)
            ? (_searchKeyboardOpen ? "|" : "Search city to add...")
            : (_searchKeyboardOpen ? $"{_searchQuery}|" : _searchQuery);
        fb.DrawText(pad + fb.Sc(12), y + fb.Sc(29), shown, fb.Sc(14), 0, String.IsNullOrEmpty(_searchQuery) && !_searchKeyboardOpen ? th.Ink2 : th.Ink, fw - fb.Sc(78));
        LiteUiPrimitives.AddHit(fb, hits, pad, y, fw - fb.Sc(54), searchH, LiteAction.WeatherFocusSearch);

        LiteUiPrimitives.DrawIconButton(fb, hits, pad + fw - fb.Sc(46), y, fb.Sc(46), searchH, th.Surface2, th.Hairline, th.Ink, LumuiDesignTokens.Glyphs.Search, fb.Sc(15), 3, LiteAction.WeatherSubmitSearch);
        y += searchH + fb.Sc(14);

        Int32 kbH = _searchKeyboardOpen ? LiteUiPrimitives.KeyboardHeight(fb, showSuggestions: false) : 0;
        Int32 bottomY = fb.Height - navH - (_searchKeyboardOpen ? kbH : LumuiChrome.AppBarHeight(fb));

        List<WeatherCityEntry> resultsCopy;
        Boolean searching;
        lock (_stateLock)
        {
            resultsCopy = [.. _searchResults];
            searching = _isSearching;
        }

        if (searching)
        {
            fb.DrawText(pad, y + fb.Sc(18), "Searching cities...", fb.Sc(13), 0, th.Ink2, fw);
            y += fb.Sc(34);
        }
        else if (resultsCopy.Count > 0)
        {
            fb.DrawText(pad, y + fb.Sc(12), LumuiText.Eyebrow("SEARCH RESULTS"), fb.Sc(9.5f), 1, th.InkAccent, fw);
            y += fb.Sc(22);
            for (Int32 i = 0; i < resultsCopy.Count && y + fb.Sc(52) < bottomY; i++)
            {
                WeatherCityEntry r = resultsCopy[i];
                fb.FillRect(pad, y, fw, fb.Sc(50), th.Surface2);
                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(23), r.Name, fb.Sc(14.5f), 1, th.Ink, fw - fb.Sc(54));
                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(41), r.Region, fb.Sc(11), 0, th.Ink2, fw - fb.Sc(54));
                fb.DrawGlyphCentered(pad + fw - fb.Sc(22), y + fb.Sc(25), LumuiDesignTokens.Glyphs.Plus, fb.Sc(14), 3, th.InkAccent);
                LiteUiPrimitives.AddHit(fb, hits, pad, y, fw, fb.Sc(50), LiteAction.WeatherPickSearchResult, i);
                y += fb.Sc(56);
            }
        }

        if (y + fb.Sc(24) < bottomY)
        {
            fb.DrawText(pad, y + fb.Sc(12), LumuiText.Eyebrow("SAVED CITIES"), fb.Sc(9.5f), 1, th.Ink2, fw);
            y += fb.Sc(22);
            for (Int32 i = 0; i < _cities.Count && y + fb.Sc(54) < bottomY; i++)
            {
                WeatherCityEntry c = _cities[i];
                Boolean active = i == _cityIdx;
                fb.FillRect(pad, y, fw, fb.Sc(52), active ? th.Surface2 : th.Surface);
                if (active) fb.FillRect(pad, y, fb.Sc(3), fb.Sc(52), th.Accent);

                Int32 rowClickW = _cities.Count > 1 ? fw - fb.Sc(48) : fw;
                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(24), c.Name, fb.Sc(15), active ? 1 : 0, th.Ink, rowClickW - fb.Sc(20));
                fb.DrawText(pad + fb.Sc(14), y + fb.Sc(42), c.Region, fb.Sc(11), 0, th.Ink2, rowClickW - fb.Sc(20));
                LiteUiPrimitives.AddHit(fb, hits, pad, y, rowClickW, fb.Sc(52), LiteAction.WeatherSelectCity, i);

                if (_cities.Count > 1)
                {
                    fb.DrawGlyphCentered(pad + fw - fb.Sc(24), y + fb.Sc(26), LumuiDesignTokens.Glyphs.Trash, fb.Sc(14), 3, th.Ink2);
                    LiteUiPrimitives.AddHit(fb, hits, pad + fw - fb.Sc(46), y, fb.Sc(46), fb.Sc(52), LiteAction.WeatherRemoveCity, i);
                }

                y += fb.Sc(58);
            }
        }

        if (_searchKeyboardOpen)
        {
            LiteUiPrimitives.DrawWp75Keyboard(fb, hits, th, fb.Height - navH - kbH, _rt.Display.KeyboardLayer, LiteUiPrimitives.LangNames[_rt.Display.LanguageIndex], suggestions: null, kbState: _rt.Display.KeyboardInteraction);
        }
        else
        {
            LumuiAppBarSpec spec = new(
                Actions:
                [
                    new LumuiAppBarActionSpec("close", LumuiDesignTokens.Glyphs.Check, "Done")
                ]);
            LumuiChrome.DrawAppBarFromSpec(fb, hits, th, navH, spec, overflowOpen: false, id => id == "close" ? (LiteAction.WeatherCloseCities, 0, null) : (LiteAction.None, 0, null));
        }
    }

    private static void DrawMetricCell(FramebufferCanvas fb, LiteTheme th, Int32 x, Int32 y, Int32 w, Int32 h, String label, String value, Int32 glyph)
    {
        fb.FillRect(x, y, w, h, th.Surface);
        fb.DrawGlyphCentered(x + fb.Sc(22), y + (h / 2), glyph, fb.Sc(15), 3, th.Ink2);
        fb.DrawText(x + fb.Sc(42), y + fb.Sc(22), LumuiText.Eyebrow(label), fb.Sc(9.0f), 1, th.Ink2, w - fb.Sc(50));
        fb.DrawText(x + fb.Sc(42), y + fb.Sc(46), value, fb.Sc(14.5f), 1, th.Ink, w - fb.Sc(50));
    }

    private String FormatTempWithUnit(Double tempC)
    {
        return _tempUnit switch
        {
            WeatherTempUnit.Fahrenheit => $"{Math.Round((tempC * 9.0 / 5.0) + 32.0).ToString("0", CultureInfo.InvariantCulture)}°",
            WeatherTempUnit.Kelvin => $"{Math.Round(tempC + 273.15).ToString("0", CultureInfo.InvariantCulture)} K",
            _ => $"{Math.Round(tempC).ToString("0", CultureInfo.InvariantCulture)}°"
        };
    }

    private static WeatherForecastSnapshot? ParseOpenMeteoJson(String cityName, String json, Boolean fromCache)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("current", out JsonElement cur)) return null;

            Double temp = cur.TryGetProperty("temperature_2m", out JsonElement e1) ? e1.GetDouble() : 0.0;
            Double app = cur.TryGetProperty("apparent_temperature", out JsonElement e2) ? e2.GetDouble() : temp;
            Int32 hum = cur.TryGetProperty("relative_humidity_2m", out JsonElement e3) ? (Int32)Math.Round(e3.GetDouble()) : 0;
            Double wind = cur.TryGetProperty("wind_speed_10m", out JsonElement e4) ? e4.GetDouble() : 0.0;
            Int32 wdir = cur.TryGetProperty("wind_direction_10m", out JsonElement e5) ? (Int32)Math.Round(e5.GetDouble()) : 0;
            Double pres = cur.TryGetProperty("surface_pressure", out JsonElement e6) ? e6.GetDouble() : 1013.0;
            Int32 cloud = cur.TryGetProperty("cloud_cover", out JsonElement e7) ? (Int32)Math.Round(e7.GetDouble()) : 0;
            Int32 wmo = cur.TryGetProperty("weather_code", out JsonElement e8) ? e8.GetInt32() : 0;
            Boolean isDay = !cur.TryGetProperty("is_day", out JsonElement e9) || e9.GetInt32() != 0;

            List<WeatherHourItem> hourly = [];
            if (root.TryGetProperty("hourly", out JsonElement hr) &&
                hr.TryGetProperty("time", out JsonElement hTimes) &&
                hr.TryGetProperty("temperature_2m", out JsonElement hTemps))
            {
                Boolean hasPop = hr.TryGetProperty("precipitation_probability", out JsonElement hPops);
                Boolean hasCode = hr.TryGetProperty("weather_code", out JsonElement hCodes);
                Int32 count = Math.Min(24, Math.Min(hTimes.GetArrayLength(), hTemps.GetArrayLength()));
                for (Int32 i = 0; i < count; i++)
                {
                    String tRaw = hTimes[i].GetString() ?? String.Empty;
                    Int32 tPos = tRaw.IndexOf('T');
                    String tLbl = tPos >= 0 && tPos + 6 <= tRaw.Length ? tRaw.Substring(tPos + 1, 5) : tRaw;
                    Double ht = hTemps[i].ValueKind == JsonValueKind.Number ? hTemps[i].GetDouble() : 0.0;
                    Int32 hp = hasPop && i < hPops.GetArrayLength() && hPops[i].ValueKind == JsonValueKind.Number ? hPops[i].GetInt32() : 0;
                    Int32 hc = hasCode && i < hCodes.GetArrayLength() && hCodes[i].ValueKind == JsonValueKind.Number ? hCodes[i].GetInt32() : 0;
                    hourly.Add(new WeatherHourItem(tLbl, ht, hp, hc));
                }
            }

            List<WeatherDayItem> daily = [];
            Double uv = 0.0;
            String sunrise = "—";
            String sunset = "—";
            if (root.TryGetProperty("daily", out JsonElement dl) &&
                dl.TryGetProperty("time", out JsonElement dTimes) &&
                dl.TryGetProperty("temperature_2m_max", out JsonElement dMaxs) &&
                dl.TryGetProperty("temperature_2m_min", out JsonElement dMins))
            {
                Boolean hasCode = dl.TryGetProperty("weather_code", out JsonElement dCodes);
                Boolean hasPop = dl.TryGetProperty("precipitation_probability_max", out JsonElement dPops);
                if (dl.TryGetProperty("uv_index_max", out JsonElement uvs) && uvs.GetArrayLength() > 0 && uvs[0].ValueKind == JsonValueKind.Number)
                {
                    uv = uvs[0].GetDouble();
                }

                if (dl.TryGetProperty("sunrise", out JsonElement srs) && srs.GetArrayLength() > 0)
                {
                    String sr = srs[0].GetString() ?? String.Empty;
                    Int32 tp = sr.IndexOf('T');
                    if (tp >= 0 && tp + 6 <= sr.Length) sunrise = sr.Substring(tp + 1, 5);
                }

                if (dl.TryGetProperty("sunset", out JsonElement sss) && sss.GetArrayLength() > 0)
                {
                    String ss = sss[0].GetString() ?? String.Empty;
                    Int32 tp = ss.IndexOf('T');
                    if (tp >= 0 && tp + 6 <= ss.Length) sunset = ss.Substring(tp + 1, 5);
                }

                Int32 count = Math.Min(7, Math.Min(dTimes.GetArrayLength(), Math.Min(dMaxs.GetArrayLength(), dMins.GetArrayLength())));
                for (Int32 i = 0; i < count; i++)
                {
                    String dRaw = dTimes[i].GetString() ?? String.Empty;
                    String dayLbl = i == 0
                        ? "Today"
                        : (DateTime.TryParseExact(dRaw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt)
                            ? dt.ToString("ddd, MMM d", CultureInfo.InvariantCulture)
                            : dRaw);
                    Double dMin = dMins[i].ValueKind == JsonValueKind.Number ? dMins[i].GetDouble() : 0.0;
                    Double dMax = dMaxs[i].ValueKind == JsonValueKind.Number ? dMaxs[i].GetDouble() : 0.0;
                    Int32 dPop = hasPop && i < dPops.GetArrayLength() && dPops[i].ValueKind == JsonValueKind.Number ? dPops[i].GetInt32() : 0;
                    Int32 dCode = hasCode && i < dCodes.GetArrayLength() && dCodes[i].ValueKind == JsonValueKind.Number ? dCodes[i].GetInt32() : 0;
                    daily.Add(new WeatherDayItem(dayLbl, dMin, dMax, dPop, dCode));
                }
            }

            return new WeatherForecastSnapshot(
                CityName: cityName,
                TempC: temp,
                ApparentC: app,
                HumidityPct: hum,
                WindKmh: wind,
                WindDirDeg: wdir,
                PressureHpa: pres,
                UvIndex: uv,
                CloudCoverPct: cloud,
                WmoCode: wmo,
                IsDay: isDay,
                Sunrise: sunrise,
                Sunset: sunset,
                FetchedUtc: DateTime.UtcNow,
                FromCache: fromCache,
                Hourly: hourly,
                Daily: daily);
        }
        catch
        {
            return null;
        }
    }

    private static Int32 WmoToGlyph(Int32 code, Boolean isDay) => code switch
    {
        0 => isDay ? LumuiDesignTokens.Glyphs.Sun : LumuiDesignTokens.Glyphs.Moon,
        1 or 2 => LumuiDesignTokens.Glyphs.CloudSun,
        3 => LumuiDesignTokens.Glyphs.Cloud,
        45 or 48 => LumuiDesignTokens.Glyphs.Smog,
        51 or 53 or 55 or 56 or 57 or 61 or 63 or 80 or 81 => LumuiDesignTokens.Glyphs.CloudRain,
        65 or 66 or 67 or 82 => LumuiDesignTokens.Glyphs.CloudShowersHeavy,
        71 or 73 or 75 or 77 or 85 or 86 => LumuiDesignTokens.Glyphs.Snowflake,
        95 or 96 or 99 => LumuiDesignTokens.Glyphs.CloudBolt,
        _ => LumuiDesignTokens.Glyphs.Cloud
    };

    private static String WmoToDescription(Int32 code) => code switch
    {
        0 => "Clear sky",
        1 => "Mainly clear",
        2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        51 or 53 or 55 => "Drizzle",
        56 or 57 => "Freezing drizzle",
        61 => "Light rain",
        63 => "Moderate rain",
        65 => "Heavy rain",
        66 or 67 => "Freezing rain",
        71 or 73 or 75 or 77 => "Snow",
        80 or 81 or 82 => "Rain showers",
        85 or 86 => "Snow showers",
        95 => "Thunderstorm",
        96 or 99 => "Thunderstorm with hail",
        _ => "Cloudy"
    };

    private void LoadCities()
    {
        _cities.Clear();
        try
        {
            if (File.Exists(CitiesStorePath))
            {
                String[] lines = File.ReadAllLines(CitiesStorePath, Encoding.UTF8);
                for (Int32 i = 0; i < lines.Length; i++)
                {
                    String[] p = lines[i].Split('|');
                    if (p.Length < 4) continue;
                    if (Double.TryParse(p[2], NumberStyles.Float, CultureInfo.InvariantCulture, out Double lat) &&
                        Double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out Double lon))
                    {
                        _cities.Add(new WeatherCityEntry(p[0].Trim(), p[1].Trim(), lat, lon));
                    }
                }
            }
        }
        catch { }

        if (_cities.Count == 0)
        {
            _cities.Add(new WeatherCityEntry("Amsterdam", "Netherlands", 52.3676, 4.9041));
            _cities.Add(new WeatherCityEntry("London", "United Kingdom", 51.5072, -0.1276));
            _cities.Add(new WeatherCityEntry("New York", "United States", 40.7128, -74.0060));
        }

        _cityIdx = Math.Clamp(_cityIdx, 0, _cities.Count - 1);
    }

    private void SaveCities()
    {
        try
        {
            Directory.CreateDirectory("/data/lumos");
            StringBuilder sb = new();
            for (Int32 i = 0; i < _cities.Count; i++)
            {
                WeatherCityEntry c = _cities[i];
                sb.Append(c.Name.Replace('|', ' ')).Append('|')
                  .Append(c.Region.Replace('|', ' ')).Append('|')
                  .Append(c.Latitude.ToString("F4", CultureInfo.InvariantCulture)).Append('|')
                  .Append(c.Longitude.ToString("F4", CultureInfo.InvariantCulture)).Append('\n');
            }

            File.WriteAllText(CitiesStorePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch { }
    }

    private void LoadPreferences()
    {
        try
        {
            if (File.Exists(UnitStorePath))
            {
                String raw = File.ReadAllText(UnitStorePath).Trim();
                _tempUnit = raw.Equals("F", StringComparison.OrdinalIgnoreCase)
                    ? WeatherTempUnit.Fahrenheit
                    : (raw.Equals("K", StringComparison.OrdinalIgnoreCase) ? WeatherTempUnit.Kelvin : WeatherTempUnit.Celsius);
            }
        }
        catch { }
    }

    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory("/data/lumos");
            String code = _tempUnit switch
            {
                WeatherTempUnit.Fahrenheit => "F\n",
                WeatherTempUnit.Kelvin => "K\n",
                _ => "C\n"
            };
            File.WriteAllText(UnitStorePath, code, new UTF8Encoding(false));
        }
        catch { }
    }

    private void LoadCachedForecastForActiveCity()
    {
        WeatherCityEntry city = ActiveCity;
        String path = CachePathForCity(city);
        try
        {
            if (File.Exists(path))
            {
                String json = File.ReadAllText(path, Encoding.UTF8);
                WeatherForecastSnapshot? parsed = ParseOpenMeteoJson(city.Name, json, fromCache: true);
                if (parsed is not null)
                {
                    DateTime ts = File.GetLastWriteTimeUtc(path);
                    lock (_stateLock)
                    {
                        _forecast = parsed with { FetchedUtc = ts };
                    }

                    return;
                }
            }
        }
        catch { }

        lock (_stateLock) { _forecast = null; }
    }

    private static void SaveCityCache(WeatherCityEntry city, String json)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            File.WriteAllText(CachePathForCity(city), json, new UTF8Encoding(false));
        }
        catch { }
    }

    private static String CachePathForCity(WeatherCityEntry city)
    {
        String key = $"{city.Latitude:F2}_{city.Longitude:F2}".Replace('-', 'm').Replace('.', '_');
        return Path.Combine(CacheDir, $"om_{key}.json");
    }

    private static HttpClient CreateHttpClient()
    {
        SocketsHttpHandler handler = LumosNetHttp.CreateHandler(TimeSpan.FromSeconds(8));
        HttpClient hc = new(handler) { Timeout = TimeSpan.FromSeconds(12) };
        hc.DefaultRequestHeaders.UserAgent.ParseAdd("LUMOS-OS/1.0 (+https://lumosopensource.com)");
        return hc;
    }

    public void Dispose()
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _fetchCts = null;
    }
}
